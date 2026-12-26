using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using P2PRemote.Crypto;

namespace P2PRemote.Session.Security;

public sealed record AuditChainHead(long Seq, string Hash, long FirstSeq = 1);

public sealed class AuditChainBrokenException : InvalidOperationException
{
    public string Code { get; }

    public AuditChainBrokenException(string code, string message) : base(message)
    {
        Code = code;
    }
}

public sealed class AuditVerificationResult
{
    public bool Ok { get; init; }
    public int FilesChecked { get; init; }
    public int EntriesChecked { get; init; }
    public long FirstSeq { get; init; }
    public long LastSeq { get; init; }
    public string? LastHash { get; init; }
    public string? CheckpointSeq { get; init; }
    public string? CheckpointHash { get; init; }
    public string? Error { get; init; }
    public List<string> Errors { get; init; } = new();
}

/// <summary>
/// 审计哈希链（Host/Controller 共用）：
/// - 每条记录 seq（从 firstSeq 递增）、prevHash、alg="HMAC-SHA256"、hash=HMAC(key, prevHash+"\n"+规范化JSON(去hash))；
/// - 密钥文件 audit-hmac-{ns}.key（Windows DPAPI CurrentUser；非 Windows 0600 原始测试密钥）；已有审计文件/检查点但缺密钥时 fail-closed，不静默换钥；
/// - 链头检查点 audit-chain-{ns}.json：{firstSeq, seq, hash, hmac}，HMAC 覆盖 firstSeq/seq/hash；
/// - 写入/校验通过 audit-chain-{ns}.lock 跨进程互斥，ReadHead+Append+Checkpoint 原子化；
/// - P0-04：检查点缺失/损坏/与文件不一致时 fail-closed（绝不从文件尾静默重锚）；空目录/删光/仅 export/缺 checkpoint/截尾/前缀删除均 FAIL；
/// - P1-04：append 后崩溃（文件尾比检查点多 1 条且哈希衔接）可恢复；verify 读取使用 FileShare.ReadWrite|Delete。
/// </summary>
public static class AuditChain
{
    public const string Algorithm = "HMAC-SHA256";
    public const string GenesisPrevHash = "0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly JsonSerializerOptions CheckpointJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IKeyProtector DefaultProtector => OperatingSystem.IsWindows() ? new DpapiProtector() : new PassThroughProtector();

    public static string KeyPath(string directory, string ns) => Path.Combine(directory, $"audit-hmac-{ns}.key");
    public static string CheckpointPath(string directory, string ns) => Path.Combine(directory, $"audit-chain-{ns}.json");
    public static string LockPath(string directory, string ns) => Path.Combine(directory, $"audit-chain-{ns}.lock");

    /// <summary>跨进程互斥（按目录+命名空间）。超时抛 AuditChainBrokenException("LOCK_TIMEOUT")。</summary>
    public static IDisposable AcquireLock(string directory, string ns, int timeoutMs = 5000)
    {
        Directory.CreateDirectory(directory);
        string path = LockPath(directory, ns);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(100, timeoutMs));
        Exception? last = null;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                last = ex;
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new AuditChainBrokenException("LOCK_TIMEOUT", $"无法获取审计链锁（{timeoutMs}ms）: {ex.Message}");
                }
                Thread.Sleep(25);
            }
        }
    }

    private static bool HasAuditFiles(string directory, string? filePattern)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }
        string pattern = string.IsNullOrEmpty(filePattern) ? "*.jsonl" : filePattern!;
        return Directory.EnumerateFiles(directory, pattern).Any(f => !IsExportFile(f));
    }

    public static byte[] LoadOrCreateKey(string directory, string ns, IKeyProtector? protector = null)
    {
        protector ??= DefaultProtector;
        string path = KeyPath(directory, ns);
        Directory.CreateDirectory(directory);
        if (File.Exists(path))
        {
            byte[] protectedBytes = File.ReadAllBytes(path);
            byte[] key = protector.Unprotect(protectedBytes);
            if (key.Length != 32)
            {
                throw new InvalidDataException($"审计链密钥长度非法: {key.Length}");
            }
            return key;
        }
        // P2-05/P0-04：已有检查点或审计文件但密钥缺失时 fail-closed，绝不新建密钥静默破坏旧链
        if (File.Exists(CheckpointPath(directory, ns)) || HasAuditFiles(directory, null))
        {
            throw new AuditChainBrokenException("KEY_MISSING", $"缺少审计链密钥但存在既有审计数据/检查点，拒绝新建密钥（fail-closed）: {path}");
        }
        byte[] raw = RandomNumberGenerator.GetBytes(32);
        byte[] blob = protector.Protect(raw);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(tmp, blob);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }
        }
        File.Move(tmp, path, overwrite: false);
        return raw;
    }

    public static byte[] LoadKey(string directory, string ns, IKeyProtector? protector = null)
    {
        protector ??= DefaultProtector;
        string path = KeyPath(directory, ns);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"缺少审计链密钥文件: {path}");
        }
        byte[] key = protector.Unprotect(File.ReadAllBytes(path));
        if (key.Length != 32)
        {
            throw new InvalidDataException($"审计链密钥长度非法: {key.Length}");
        }
        return key;
    }

    public static string CanonicalizeWithoutHash(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteCanonicalElement(doc.RootElement, writer, topLevel: true);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteCanonicalElement(JsonElement element, Utf8JsonWriter writer, bool topLevel = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in element.EnumerateObject()
                    .Where(p => !(topLevel && string.Equals(p.Name, "hash", StringComparison.Ordinal)))
                    .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(prop.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteCanonicalElement(item, writer);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
        }
    }

    public static string ComputeHash(byte[] key, string prevHash, string unsignedJson)
    {
        string canonical = CanonicalizeWithoutHash(unsignedJson);
        byte[] input = Encoding.UTF8.GetBytes(prevHash + "\n" + canonical);
        return Convert.ToHexString(HMACSHA256.HashData(key, input)).ToLowerInvariant();
    }

    public static string ComputeCheckpointHmac(byte[] key, long seq, string hash) =>
        ComputeCheckpointHmac(key, 1, seq, hash);

    public static string ComputeCheckpointHmac(byte[] key, long firstSeq, long seq, string hash)
    {
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"audit-chain-head|{firstSeq}|{seq}|{hash}"))).ToLowerInvariant();
    }

    public static string SignJson(byte[] key, string unsignedJson)
    {
        JsonObject? obj = JsonNode.Parse(unsignedJson)?.AsObject();
        if (obj is null)
        {
            throw new InvalidDataException("审计条目不是 JSON 对象");
        }
        obj["alg"] = Algorithm;
        obj.Remove("hash");
        string body = obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        });
        string prevHash = obj["prevHash"]?.GetValue<string>() ?? string.Empty;
        string hash = ComputeHash(key, prevHash, body);
        obj["hash"] = hash;
        return obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        });
    }

    private sealed record TailInfo(bool Exists, long Seq, string PrevHash, string Hash, bool Valid);

    private static TailInfo ReadTailInfo(string directory, string filePattern, byte[] key)
    {
        if (!Directory.Exists(directory))
        {
            return new TailInfo(false, 0, string.Empty, string.Empty, false);
        }
        string? file;
        try
        {
            file = Directory.EnumerateFiles(directory, filePattern)
                .Where(f => !IsExportFile(f))
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ThenByDescending(f => f, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch
        {
            return new TailInfo(false, 0, string.Empty, string.Empty, false);
        }
        if (file is null)
        {
            return new TailInfo(false, 0, string.Empty, string.Empty, false);
        }
        string? last = ReadLastNonEmptyLine(file);
        if (last is null)
        {
            return new TailInfo(false, 0, string.Empty, string.Empty, false);
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(last);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("seq", out JsonElement s) || !s.TryGetInt64(out long seq) || seq <= 0 ||
                !root.TryGetProperty("prevHash", out JsonElement p) || p.GetString() is not { Length: 64 } prev ||
                !root.TryGetProperty("hash", out JsonElement h) || h.GetString() is not { Length: 64 } hash ||
                !root.TryGetProperty("alg", out JsonElement a) || a.GetString() != Algorithm)
            {
                return new TailInfo(true, 0, string.Empty, string.Empty, false);
            }
            bool valid = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(ComputeHash(key, prev, last)),
                Encoding.ASCII.GetBytes(hash));
            return new TailInfo(true, seq, prev, hash, valid);
        }
        catch
        {
            return new TailInfo(true, 0, string.Empty, string.Empty, false);
        }
    }

    private sealed record CheckpointInfo(long FirstSeq, long Seq, string Hash);

    private static CheckpointInfo? TryReadCheckpoint(string directory, string ns, byte[] key)
    {
        string cp = CheckpointPath(directory, ns);
        if (!File.Exists(cp))
        {
            return null;
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cp, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        long firstSeq = root.TryGetProperty("firstSeq", out JsonElement fs) && fs.TryGetInt64(out long fsv) ? fsv : 1;
        long seq = root.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long sv) ? sv : -1;
        string hash = root.TryGetProperty("hash", out JsonElement h) ? h.GetString() ?? string.Empty : string.Empty;
        string hmac = root.TryGetProperty("hmac", out JsonElement hm) ? hm.GetString() ?? string.Empty : string.Empty;
        if (seq < 0 || firstSeq < 1 || firstSeq > seq + 1 || hash.Length != 64)
        {
            throw new AuditChainBrokenException("CHECKPOINT_INVALID", $"检查点字段非法（firstSeq={firstSeq} seq={seq}）");
        }
        string expected = ComputeCheckpointHmac(key, firstSeq, seq, hash);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(hmac)))
        {
            throw new AuditChainBrokenException("CHECKPOINT_INVALID", "检查点 HMAC 校验失败（检查点被篡改或密钥不匹配）");
        }
        return new CheckpointInfo(firstSeq, seq, hash);
    }

    /// <summary>
    /// 写入端读取链头（必须在持有链锁下调用）：
    /// 检查点存在则必须有效且与文件尾一致（允许 append 后崩溃尾多 1 条并自动接续）；检查点缺失且存在审计文件 → 失败，绝不重锚。
    /// </summary>
    public static AuditChainHead ReadHeadForWrite(string directory, string ns, byte[] key, string filePattern)
    {
        string cpPath = CheckpointPath(directory, ns);
        CheckpointInfo? cp = null;
        if (File.Exists(cpPath))
        {
            try
            {
                cp = TryReadCheckpoint(directory, ns, key);
            }
            catch (AuditChainBrokenException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new AuditChainBrokenException("CHECKPOINT_INVALID", $"检查点解析失败: {ex.Message}");
            }
        }
        bool hasFiles = HasAuditFiles(directory, filePattern);
        if (cp is null)
        {
            if (hasFiles)
            {
                throw new AuditChainBrokenException("CHECKPOINT_MISSING", "检查点缺失但存在审计文件，拒绝从文件尾重锚（fail-closed）");
            }
            return new AuditChainHead(0, GenesisPrevHash, 1);
        }
        TailInfo tail = ReadTailInfo(directory, filePattern, key);
        if (cp.Seq == 0)
        {
            return new AuditChainHead(0, GenesisPrevHash, cp.FirstSeq);
        }
        if (!tail.Exists)
        {
            throw new AuditChainBrokenException("AUDIT_FILES_MISSING", $"检查点记录 seq={cp.Seq} 但审计文件缺失/为空（可能被删除或截断）");
        }
        if (tail.Seq < cp.Seq)
        {
            throw new AuditChainBrokenException("TAIL_TRUNCATED", $"审计文件尾 seq={tail.Seq} 小于检查点 seq={cp.Seq}（尾部被截断）");
        }
        if (tail.Seq == cp.Seq)
        {
            if (!string.Equals(tail.Hash, cp.Hash, StringComparison.Ordinal))
            {
                throw new AuditChainBrokenException("TAIL_MISMATCH", "审计文件尾哈希与检查点不一致");
            }
            return new AuditChainHead(cp.Seq, cp.Hash, cp.FirstSeq);
        }
        if (tail.Seq == cp.Seq + 1 && tail.Valid && string.Equals(tail.PrevHash, cp.Hash, StringComparison.Ordinal))
        {
            // 崩溃恢复：append 成功但 SaveCheckpoint 未完成，且尾行 HMAC 有效并衔接检查点
            return new AuditChainHead(tail.Seq, tail.Hash, cp.FirstSeq);
        }
        throw new AuditChainBrokenException("CHAIN_FORK_OR_GAP", $"审计文件尾 seq={tail.Seq} 与检查点 seq={cp.Seq} 不衔接或尾行 HMAC 无效（fail-closed）");
    }

    /// <summary>兼容旧调用：不返回 firstSeq（内部按严格校验）。</summary>
    public static AuditChainHead ReadHead(string directory, string ns, byte[] key, string filePattern) =>
        ReadHeadForWrite(directory, ns, key, filePattern);

    public static bool SaveCheckpoint(string directory, string ns, byte[] key, long seq, string hash) =>
        SaveCheckpoint(directory, ns, key, 1, seq, hash);

    public static bool SaveCheckpoint(string directory, string ns, byte[] key, long firstSeq, long seq, string hash)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string cp = CheckpointPath(directory, ns);
            string hmac = ComputeCheckpointHmac(key, firstSeq, seq, hash);
            string json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["alg"] = Algorithm,
                ["firstSeq"] = firstSeq,
                ["seq"] = seq,
                ["hash"] = hash,
                ["hmac"] = hmac,
                ["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            }, CheckpointJsonOptions);
            string tmp = cp + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, cp, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 90 天清理后更新检查点 firstSeq（必须在持有链锁下调用）：记录合法前缀边界，使删除前缀可被 verify 检测。
    /// </summary>
    public static void UpdateCheckpointAfterPruneLocked(string directory, string ns, byte[] key, string filePattern)
    {
        try
        {
            if (!File.Exists(CheckpointPath(directory, ns)))
            {
                return;
            }
            CheckpointInfo? cp = TryReadCheckpoint(directory, ns, key);
            if (cp is null)
            {
                return;
            }
            long? minSeq = null;
            if (Directory.Exists(directory))
            {
                foreach (string file in Directory.EnumerateFiles(directory, filePattern).Where(f => !IsExportFile(f)))
                {
                    foreach (string line in ReadLinesShared(file))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(line);
                            if (doc.RootElement.TryGetProperty("seq", out JsonElement se) && se.TryGetInt64(out long seq) && seq > 0)
                            {
                                if (minSeq is null || seq < minSeq)
                                {
                                    minSeq = seq;
                                }
                            }
                        }
                        catch
                        {
                        }
                        break;
                    }
                }
            }
            long newFirst = minSeq ?? cp.Seq + 1;
            if (newFirst != cp.FirstSeq || !File.Exists(CheckpointPath(directory, ns)))
            {
                SaveCheckpoint(directory, ns, key, newFirst, cp.Seq, cp.Hash);
            }
        }
        catch
        {
            // 清理边界更新失败留待 verify 报错（不静默重锚）
        }
    }

    public static bool IsExportFile(string path)
    {
        string name = Path.GetFileName(path);
        return name.Contains("-export-", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ReadLastNonEmptyLine(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0)
            {
                return null;
            }
            int max = (int)Math.Min(fs.Length, 256 * 1024);
            fs.Seek(-max, SeekOrigin.End);
            byte[] buf = new byte[max];
            int read = 0;
            while (read < max)
            {
                int n = fs.Read(buf, read, max - read);
                if (n <= 0)
                {
                    break;
                }
                read += n;
            }
            string text = Encoding.UTF8.GetString(buf, 0, read);
            string[] lines = text.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                return line;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>共享模式逐行读取（P1-04：不阻塞并发写入/读取）。</summary>
    public static IEnumerable<string> ReadLinesShared(string file)
    {
        FileStream? stream = null;
        StreamReader? reader = null;
        try
        {
            stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                string? line;
                try
                {
                    line = reader.ReadLine();
                }
                catch (IOException)
                {
                    yield break;
                }
                if (line is null)
                {
                    yield break;
                }
                yield return line;
            }
        }
        finally
        {
            reader?.Dispose();
            stream?.Dispose();
        }
    }

    /// <summary>
    /// 校验目录内指定命名空间的审计链（P0-04 严格 fail-closed）：
    /// 空目录/无条目、缺密钥、缺/坏 checkpoint、仅 export、截尾、前缀删除（firstSeq 不匹配）、HMAC/seq/prevHash 断裂全部 FAIL。
    /// </summary>
    public static AuditVerificationResult VerifyDirectory(string directory, string filePattern, string ns, IKeyProtector? protector = null)
    {
        var errors = new List<string>();
        IDisposable? chainLock = null;
        try
        {
            if (!Directory.Exists(directory))
            {
                return new AuditVerificationResult { Ok = false, Error = "DIRECTORY_NOT_FOUND", Errors = [directory] };
            }
            try
            {
                chainLock = AcquireLock(directory, ns);
            }
            catch (AuditChainBrokenException ex)
            {
                return new AuditVerificationResult { Ok = false, Error = ex.Code, Errors = [ex.Message] };
            }
            byte[] key;
            try
            {
                key = LoadKey(directory, ns, protector);
            }
            catch (Exception ex)
            {
                return new AuditVerificationResult
                {
                    Ok = false,
                    Error = "KEY_MISSING_OR_INVALID",
                    Errors = [ex.Message],
                };
            }
            List<string> files = Directory.EnumerateFiles(directory, filePattern)
                .Where(f => !IsExportFile(f))
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
                .ToList();
            var entries = new List<(long Seq, string PrevHash, string Hash, string Json, string File, int Line)>();
            int filesChecked = 0;
            foreach (string file in files)
            {
                filesChecked++;
                int lineNo = 0;
                long? prevInFile = null;
                try
                {
                    foreach (string line in ReadLinesShared(file))
                    {
                        lineNo++;
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(line);
                            JsonElement root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object)
                            {
                                errors.Add($"{Path.GetFileName(file)}:{lineNo} 非 JSON 对象");
                                continue;
                            }
                            if (!root.TryGetProperty("seq", out JsonElement seqEl) || !seqEl.TryGetInt64(out long seq) ||
                                !root.TryGetProperty("prevHash", out JsonElement prevEl) || prevEl.GetString() is not { Length: 64 } prev ||
                                !root.TryGetProperty("hash", out JsonElement hashEl) || hashEl.GetString() is not { Length: 64 } hash ||
                                !root.TryGetProperty("alg", out JsonElement algEl) || algEl.GetString() != Algorithm)
                            {
                                errors.Add($"{Path.GetFileName(file)}:{lineNo} 旧格式或缺失哈希链字段（seq/prevHash/hash/alg）");
                                continue;
                            }
                            if (prevInFile is { } p && seq <= p)
                            {
                                errors.Add($"{Path.GetFileName(file)}:{lineNo} 文件内 seq 未递增（{p} -> {seq}）");
                            }
                            prevInFile = seq;
                            entries.Add((seq, prev, hash, line, Path.GetFileName(file), lineNo));
                        }
                        catch (JsonException ex)
                        {
                            errors.Add($"{Path.GetFileName(file)}:{lineNo} JSON 解析失败: {ex.Message}");
                        }
                    }
                }
                catch (IOException ex)
                {
                    errors.Add($"{Path.GetFileName(file)} 读取失败: {ex.Message}");
                }
            }
            if (errors.Count > 0)
            {
                return new AuditVerificationResult
                {
                    Ok = false,
                    FilesChecked = filesChecked,
                    EntriesChecked = entries.Count,
                    Error = "LEGACY_OR_MALFORMED",
                    Errors = errors.Take(20).ToList(),
                };
            }
            string cpPath = CheckpointPath(directory, ns);
            if (entries.Count == 0)
            {
                bool cpExists = File.Exists(cpPath);
                return new AuditVerificationResult
                {
                    Ok = false,
                    FilesChecked = filesChecked,
                    EntriesChecked = 0,
                    Error = cpExists ? "NO_ENTRIES_BUT_CHECKPOINT" : "EMPTY_OR_MISSING",
                    Errors = [cpExists ? "审计目录无有效日志条目但检查点存在（日志被删除或仅剩 export）" : "审计目录为空或缺少有效日志（fail-closed）"],
                };
            }
            CheckpointInfo? cp;
            try
            {
                if (!File.Exists(cpPath))
                {
                    return new AuditVerificationResult
                    {
                        Ok = false,
                        FilesChecked = filesChecked,
                        EntriesChecked = entries.Count,
                        Error = "CHECKPOINT_MISSING",
                        Errors = ["缺少链头检查点文件（可能被删除或旧日志）"],
                    };
                }
                cp = TryReadCheckpoint(directory, ns, key);
            }
            catch (Exception ex)
            {
                return new AuditVerificationResult
                {
                    Ok = false,
                    FilesChecked = filesChecked,
                    EntriesChecked = entries.Count,
                    Error = ex is AuditChainBrokenException ab ? ab.Code : "CHECKPOINT_INVALID",
                    Errors = [ex.Message],
                };
            }
            entries.Sort((a, b) => a.Seq != b.Seq ? a.Seq.CompareTo(b.Seq) : string.CompareOrdinal(a.File, b.File));
            long firstSeq = entries[0].Seq;
            if (cp is not null && firstSeq != cp.FirstSeq)
            {
                errors.Add($"首条 seq={firstSeq} 与检查点 firstSeq={cp.FirstSeq} 不一致（前缀被删除/截断，且无合法清理记录）");
            }
            string expectedPrev = firstSeq == 1 ? GenesisPrevHash : entries[0].PrevHash;
            if (firstSeq == 1 && entries[0].PrevHash != GenesisPrevHash)
            {
                errors.Add($"首条记录 seq=1 但 prevHash 非创世哈希（{entries[0].File}:{entries[0].Line}）");
            }
            long lastSeq = firstSeq - 1;
            string lastHash = expectedPrev;
            foreach (var e in entries)
            {
                if (e.Seq != lastSeq + 1)
                {
                    errors.Add($"seq 不连续/重复：期望 {lastSeq + 1} 实际 {e.Seq}（{e.File}:{e.Line}）");
                }
                if (e.PrevHash != lastHash)
                {
                    errors.Add($"prevHash 断裂：seq={e.Seq}（{e.File}:{e.Line}）");
                }
                string expectedHash;
                try
                {
                    expectedHash = ComputeHash(key, e.PrevHash, e.Json);
                }
                catch (Exception ex)
                {
                    errors.Add($"seq={e.Seq} 规范化失败: {ex.Message}");
                    expectedHash = string.Empty;
                }
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHash), Encoding.ASCII.GetBytes(e.Hash)))
                {
                    errors.Add($"HMAC 校验失败（内容被篡改）：seq={e.Seq}（{e.File}:{e.Line}）");
                }
                lastSeq = e.Seq;
                lastHash = e.Hash;
            }
            if (cp is not null)
            {
                if (cp.Seq == lastSeq)
                {
                    if (!string.Equals(cp.Hash, lastHash, StringComparison.Ordinal))
                    {
                        errors.Add($"检查点与链尾不一致（尾部可能被截断）：checkpoint seq={cp.Seq} 实际 seq={lastSeq}");
                    }
                }
                else if (cp.Seq == lastSeq - 1 && entries.FirstOrDefault(x => x.Seq == cp.Seq).Hash == cp.Hash && entries[^1].PrevHash == cp.Hash)
                {
                    // 崩溃窗口：最后一条已落盘但检查点尚未更新；验证通过（下次写入会修复检查点）
                }
                else
                {
                    errors.Add($"检查点与链尾不一致（尾部可能被截断）：checkpoint seq={cp.Seq} 实际 seq={lastSeq}");
                }
            }
            return new AuditVerificationResult
            {
                Ok = errors.Count == 0,
                FilesChecked = filesChecked,
                EntriesChecked = entries.Count,
                FirstSeq = firstSeq,
                LastSeq = lastSeq,
                LastHash = lastHash,
                CheckpointSeq = cp?.Seq.ToString(),
                CheckpointHash = cp?.Hash,
                Error = errors.Count == 0 ? null : errors[0],
                Errors = errors.Take(20).ToList(),
            };
        }
        finally
        {
            chainLock?.Dispose();
        }
    }
}
