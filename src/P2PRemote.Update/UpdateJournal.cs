using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Update;

/// <summary>自替换换位 journal：写前记录目标/备份/新文件路径与阶段，进程崩溃后由启动对账恢复备份。</summary>
public sealed class UpdateJournal
{
    [JsonPropertyName("job_id")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "prepared";

    [JsonPropertyName("target_exe")]
    public string TargetExe { get; set; } = string.Empty;

    [JsonPropertyName("old_exe")]
    public string OldExe { get; set; } = string.Empty;

    [JsonPropertyName("new_exe")]
    public string NewExe { get; set; } = string.Empty;

    [JsonPropertyName("from_version")]
    public string FromVersion { get; set; } = string.Empty;

    [JsonPropertyName("to_version")]
    public string ToVersion { get; set; } = string.Empty;

    [JsonPropertyName("expected_sha256")]
    public string ExpectedSha256 { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("updated_unix_ms")]
    public long UpdatedUnixMs { get; set; }
}

public sealed class UpdateRecoveryResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("action")]
    public string Action { get; set; } = "none";

    [JsonPropertyName("target_exe")]
    public string TargetExe { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("recovered_at_unix_ms")]
    public long RecoveredAtUnixMs { get; set; }
}

/// <summary>自替换 journal 读写与启动对账：目标缺失/半完成时优先还原 .old 备份，绝不留下“更新后程序消失”。</summary>
public static class UpdateRecovery
{
    public const string PhasePrepared = "prepared";
    public const string PhaseBackupCreated = "backup_created";
    public const string PhaseSwapped = "swapped";
    public const string PhaseConfirmed = "confirmed";
    public const string PhaseRollbackFailed = "rollback_failed";

    public static string JournalPathFor(string targetExe) => Path.GetFullPath(targetExe) + ".update-journal.json";
    public static string EvidencePathFor(string targetExe) => Path.GetFullPath(targetExe) + ".update-recovery.json";
    public static string OldPathFor(string targetExe) => Path.GetFullPath(targetExe) + ".old";
    public static string NewPathFor(string targetExe) => Path.GetFullPath(targetExe) + ".new";

    public static void Write(string targetExe, UpdateJournal journal)
    {
        journal.UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string path = JournalPathFor(targetExe);
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(journal, new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static UpdateJournal? TryRead(string targetExe)
    {
        try
        {
            string path = JournalPathFor(targetExe);
            if (!File.Exists(path))
            {
                return null;
            }
            return JsonSerializer.Deserialize<UpdateJournal>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public static void Delete(string targetExe)
    {
        try
        {
            string path = JournalPathFor(targetExe);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 启动对账（在 UI/Host 启动前调用）：
    /// 目标 exe 缺失且存在 .old → 还原备份；目标存在且存在 .old → 保留备份等待健康确认（不删除旧版）；
    /// 半完成 .new 清理；异常/回滚失败写入持久化证据。
    /// </summary>
    public static UpdateRecoveryResult ReconcileOnStartup(string targetExe, Action<string>? log = null)
    {
        string target = Path.GetFullPath(targetExe);
        string oldPath = OldPathFor(target);
        string newPath = NewPathFor(target);
        UpdateJournal? journal = TryRead(target);
        if (journal is null && !File.Exists(oldPath) && !File.Exists(newPath))
        {
            return new UpdateRecoveryResult { Ok = true, Action = "none", TargetExe = target };
        }
        bool targetExists = File.Exists(target);
        bool oldExists = File.Exists(oldPath);
        bool newExists = File.Exists(newPath);
        UpdateRecoveryResult result = new()
        {
            TargetExe = target,
            RecoveredAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        try
        {
            if (!targetExists && oldExists)
            {
                // 换位中断（或缺目标）：先还原本地备份，保证程序不会消失。
                File.Move(oldPath, target, overwrite: true);
                TryDelete(newPath);
                // 备份已成功还原到目标，journal 完成使命（回滚失败证据另写入 .update-recovery.json）。
                Delete(target);
                result.Ok = true;
                result.Action = "restored_backup";
                result.Message = $"检测到目标 exe 缺失，已从备份还原：{oldPath} -> {target}";
                log?.Invoke($"[update][recovery] {result.Message}");
            }
            else if (!targetExists && newExists)
            {
                if (journal is not null && UpdateClient.IsSha256Hex(journal.ExpectedSha256))
                {
                    string actualSha = UpdateClient.ComputeFileSha256(newPath);
                    if (!string.Equals(actualSha, journal.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"待安装新版本 SHA-256 不匹配（期望 {journal.ExpectedSha256}，实际 {actualSha}），拒绝提升");
                    }
                }
                File.Move(newPath, target, overwrite: true);
                TryDelete(oldPath);
                Delete(target);
                result.Ok = true;
                result.Action = "promoted_new";
                result.Message = "检测到目标 exe 缺失且无备份，已恢复待安装的新版本文件";
                log?.Invoke($"[update][recovery] {result.Message}");
            }
            else if (targetExists && oldExists)
            {
                string phase = journal?.Phase ?? "unknown";
                if (string.Equals(phase, PhaseRollbackFailed, StringComparison.OrdinalIgnoreCase))
                {
                    // 回滚失败必须保留旧版备份与证据，禁止自动删除；不启动已知坏版本由辅助进程保证。
                    result.Ok = true;
                    result.Action = "needs_attention";
                    result.Message = $"上次回滚失败，旧版本备份保留在 {oldPath}；请人工确认当前版本后再清理";
                    log?.Invoke($"[update][recovery] {result.Message}");
                }
                else
                {
                    result.Ok = true;
                    result.Action = "kept_backup_pending_health";
                    result.Message = $"发现未确认的换位 journal（phase={phase}），保留旧版备份 {oldPath} 等待本次启动健康确认";
                    log?.Invoke($"[update][recovery] {result.Message}");
                }
            }
            else
            {
                // target 存在且无 .old：清理残余 .new 与陈旧 journal。
                TryDelete(newPath);
                Delete(target);
                result.Ok = true;
                result.Action = "cleaned_stale";
                result.Message = "已清理残留的 .new 与陈旧换位 journal";
                log?.Invoke($"[update][recovery] {result.Message}");
            }
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Action = "failed";
            result.Message = $"启动对账失败：{ex.GetType().Name}: {ex.Message}";
            log?.Invoke($"[update][recovery] {result.Message}");
        }
        try
        {
            if (!string.Equals(result.Action, "none", StringComparison.Ordinal))
            {
                WriteEvidence(target, result);
            }
        }
        catch
        {
        }
        return result;
    }

    /// <summary>新版本应用/宿主真正就绪后调用：确认换位成功，清理 .old 备份与 journal。</summary>
    public static void ConfirmHealthy(string targetExe)
    {
        string target = Path.GetFullPath(targetExe);
        UpdateJournal? journal = TryRead(target);
        if (journal is null)
        {
            return;
        }
        if (string.Equals(journal.Phase, PhaseRollbackFailed, StringComparison.OrdinalIgnoreCase))
        {
            // 回滚失败证据与旧版备份不可被健康启动覆盖删除。
            return;
        }
        try
        {
            if (File.Exists(target))
            {
                TryDelete(OldPathFor(target));
                TryDelete(NewPathFor(target));
                Delete(target);
            }
        }
        catch
        {
        }
    }

    private static void WriteEvidence(string target, UpdateRecoveryResult result)
    {
        try
        {
            string path = EvidencePathFor(target);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
