using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using P2PRemote.Crypto;

namespace P2PRemote.Session.Security;

public sealed record AuditChainHead(long Seq, string Hash);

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
/// 审计哈希链（Host/Controller 共用）：HMAC-SHA256(审计密钥, prevHash + "\n" + 规范化 JSON（去掉 hash 字段）)。
/// - 密钥文件 audit-hmac-{namespace}.key：Windows DPAPI CurrentUser 保护；非 Windows 为 0600 原始密钥（仅测试/开发）。
/// - 链头检查点 audit-chain-{namespace}.json：{seq, hash, hmac}，HMAC 防止攻击者无密钥改写检查点后截断尾部。
/// - 每条记录字段：seq（从 1 递增）、prevHash（前一条 hash，首条为 64 个 0）、alg="HMAC-SHA256"、hash。
/// - 校验：逐条校验收敛 HMAC、seq 连续、prevHash 连续、文件内顺序递增、检查点匹配；任一项失败即 Tampered/Legacy。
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

    /// <summary>规范化 JSON：递归按属性名排序（UTF-8 序），并移除顶层 hash 字段；用于写入与校验一致的 HMAC 输入。</summary>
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

    public static string ComputeCheckpointHmac(byte[] key, long seq, string hash)
    {
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"audit-chain-head|{seq}|{hash}"))).ToLowerInvariant();
    }

    /// <summary>为无 hash 的 JSON 条目追加 hash/alg 字段并返回最终行（JSON 对象单行）。</summary>
    public static string SignJson(byte[] key, string unsignedJson)
    {
        using JsonDocument doc = JsonDocument.Parse(unsignedJson);
        string prevHash = doc.RootElement.TryGetProperty("prevHash", out JsonElement ph) ? ph.GetString() ?? string.Empty : string.Empty;
        string hash = ComputeHash(key, prevHash, unsignedJson);
        JsonObject? obj = JsonNode.Parse(unsignedJson)?.AsObject();
        if (obj is null)
        {
            throw new InvalidDataException("审计条目不是 JSON 对象");
        }
        obj["alg"] = Algorithm;
        obj["hash"] = hash;
        return obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        });
    }

    /// <summary>读取链头：优先读取经 HMAC 校验的检查点；无效/缺失时扫描最新审计文件最后一行；均无则返回 0/Genesis。</summary>
    public static AuditChainHead ReadHead(string directory, string ns, byte[] key, string filePattern)
    {
        string cp = CheckpointPath(directory, ns);
        if (File.Exists(cp))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cp, Encoding.UTF8));
                JsonElement root = doc.RootElement;
                long seq = root.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long sv) ? sv : -1;
                string hash = root.TryGetProperty("hash", out JsonElement h) ? h.GetString() ?? string.Empty : string.Empty;
                string hmac = root.TryGetProperty("hmac", out JsonElement hm) ? hm.GetString() ?? string.Empty : string.Empty;
                if (seq >= 0 && hash.Length == 64)
                {
                    string expected = ComputeCheckpointHmac(key, seq, hash);
                    if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(hmac)))
                    {
                        return new AuditChainHead(seq, hash);
                    }
                }
            }
            catch
            {
            }
        }
        // 回退：读取最近修改的审计文件最后一行
        try
        {
            if (Directory.Exists(directory))
            {
                var files = Directory.EnumerateFiles(directory, filePattern)
                    .Where(f => !IsExportFile(f))
                    .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                    .ToList();
                foreach (string file in files)
                {
                    string? last = ReadLastNonEmptyLine(file);
                    if (last is null)
                    {
                        continue;
                    }
                    using JsonDocument doc = JsonDocument.Parse(last);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long seq) && seq > 0 &&
                        root.TryGetProperty("hash", out JsonElement h) && h.GetString() is { Length: 64 } hash)
                    {
                        return new AuditChainHead(seq, hash);
                    }
                }
            }
        }
        catch
        {
        }
        return new AuditChainHead(0, GenesisPrevHash);
    }

    public static void SaveCheckpoint(string directory, string ns, byte[] key, long seq, string hash)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string cp = CheckpointPath(directory, ns);
            string hmac = ComputeCheckpointHmac(key, seq, hash);
            string json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["alg"] = Algorithm,
                ["seq"] = seq,
                ["hash"] = hash,
                ["hmac"] = hmac,
                ["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            }, CheckpointJsonOptions);
            string tmp = cp + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, cp, overwrite: true);
        }
        catch
        {
            // 检查点写失败不阻断审计追加（下次校验会报检查点缺失/不匹配）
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
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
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
                // 若从文件中间截断，首行可能不完整；取最后一个完整非空行即可
                return line;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// 校验目录内指定命名空间的审计链：
    /// 旧格式（缺少 seq/prevHash/hash/alg）→ Legacy/不通过；HMAC 不匹配 → 篡改；seq 缺口/重复或 prevHash 断裂 → 删除/重排；
    /// 检查点缺失或与链尾不匹配 → 尾部截断/检查点篡改；支持 90 天清理后的前缀截断（首条 seq>1 时允许，但记录 FirstSeq）。
    /// </summary>
    public static AuditVerificationResult VerifyDirectory(string directory, string filePattern, string ns, IKeyProtector? protector = null)
    {
        var errors = new List<string>();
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
        if (!Directory.Exists(directory))
        {
            return new AuditVerificationResult { Ok = false, Error = "DIRECTORY_NOT_FOUND", Errors = [directory] };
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
                foreach (string line in File.ReadLines(file, Encoding.UTF8))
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
        if (entries.Count == 0)
        {
            return new AuditVerificationResult { Ok = true, FilesChecked = filesChecked, EntriesChecked = 0, Error = null };
        }
        entries.Sort((a, b) => a.Seq != b.Seq ? a.Seq.CompareTo(b.Seq) : string.CompareOrdinal(a.File, b.File));
        long firstSeq = entries[0].Seq;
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
        // 检查点
        string? cpSeq = null;
        string? cpH = null;
        string cpPath = CheckpointPath(directory, ns);
        if (!File.Exists(cpPath))
        {
            errors.Add("缺少链头检查点文件（可能被删除或旧日志）");
        }
        else
        {
            try
            {
                using JsonDocument cpDoc = JsonDocument.Parse(File.ReadAllText(cpPath, Encoding.UTF8));
                JsonElement cp = cpDoc.RootElement;
                long seq = cp.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long sv) ? sv : -1;
                string hash = cp.TryGetProperty("hash", out JsonElement h) ? h.GetString() ?? string.Empty : string.Empty;
                string hmac = cp.TryGetProperty("hmac", out JsonElement hm) ? hm.GetString() ?? string.Empty : string.Empty;
                cpSeq = seq.ToString();
                cpH = hash;
                if (seq != lastSeq || hash != lastHash)
                {
                    errors.Add($"检查点与链尾不一致（尾部可能被截断）：checkpoint seq={seq} 实际 seq={lastSeq}");
                }
                string expectedCp = ComputeCheckpointHmac(key, seq, hash);
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedCp), Encoding.ASCII.GetBytes(hmac)))
                {
                    errors.Add("检查点 HMAC 校验失败（检查点被篡改或密钥不匹配）");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"检查点解析失败: {ex.Message}");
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
            CheckpointSeq = cpSeq,
            CheckpointHash = cpH,
            Error = errors.Count == 0 ? null : errors[0],
            Errors = errors.Take(20).ToList(),
        };
    }
}
