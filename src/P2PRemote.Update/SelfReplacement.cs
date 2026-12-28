using System.Diagnostics;
using System.Text.Json;

namespace P2PRemote.Update;

public interface ILaunchedProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken ct = default);
    void Kill();
}

public interface IProcessControl
{
    bool IsProcessAlive(int pid);
    ILaunchedProcess Start(string fileName, IReadOnlyList<string> args, string? workingDirectory);
}

public sealed class SystemProcessControl : IProcessControl
{
    public bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public ILaunchedProcess Start(string fileName, IReadOnlyList<string> args, string? workingDirectory)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? (Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory)
                : workingDirectory,
        };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        Process? process = Process.Start(info);
        if (process is null)
        {
            throw new InvalidOperationException($"无法启动进程：{fileName}");
        }
        return new SystemLaunchedProcess(process);
    }

    private sealed class SystemLaunchedProcess : ILaunchedProcess
    {
        private readonly Process _process;

        public SystemLaunchedProcess(Process process)
        {
            _process = process;
        }

        public int Id => _process.Id;

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch
                {
                    return true;
                }
            }
        }

        public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return HasExited;
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            try
            {
                _process.Dispose();
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// 单文件 exe 自替换引擎（由复制出来的辅助进程执行，不联网、不启动 WPF、不显示控制台、不自动提权）：
/// 校验新包 SHA-256 → 等待父进程退出 → 获取安装目录跨进程更新锁 → 写换位 journal → 备份/换位
/// → 启动新 exe 做真正就绪健康确认（WPF/Host 启动完成信号）→ 失败自动回滚并重启旧版本；
/// 回滚失败保留备份与证据并上报，禁止重启已知坏版本。
/// </summary>
public static class SelfReplaceEngine
{
    public static async Task<UpdateInstallResult> RunAsync(
        UpdateJob job,
        IProcessControl? processControl = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        IProcessControl control = processControl ?? new SystemProcessControl();
        Action<string> logger = msg =>
        {
            log?.Invoke(msg);
            if (!string.IsNullOrWhiteSpace(job.LogFile))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(job.LogFile)!);
                    File.AppendAllText(job.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
                }
                catch
                {
                }
            }
        };
        string resultFile = string.IsNullOrWhiteSpace(job.ResultFile)
            ? Path.Combine(Path.GetDirectoryName(job.TargetExe) ?? Path.GetTempPath(), "updates", "result.json")
            : job.ResultFile;
        UpdateInstallResult WriteResult(bool ok, string? error, bool rolledBack, bool rollbackFailed = false, string? rollbackError = null, string? backupPath = null)
        {
            var result = new UpdateInstallResult
            {
                Ok = ok,
                FromVersion = job.FromVersion,
                ToVersion = job.ToVersion,
                Error = error,
                RolledBack = rolledBack,
                RollbackFailed = rollbackFailed,
                RollbackError = rollbackError,
                BackupPath = backupPath,
                UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            WriteResultFile(resultFile, result);
            return result;
        }

        string target = Path.GetFullPath(job.TargetExe);
        string staged = Path.GetFullPath(job.StagedExe);
        string newPath = UpdateRecovery.NewPathFor(target);
        string oldPath = UpdateRecovery.OldPathFor(target);
        string jobId = string.IsNullOrWhiteSpace(job.JobId) ? Guid.NewGuid().ToString("N") : job.JobId;
        bool backupCreated = false;
        bool swapped = false;
        bool rolledBack = false;
        bool parentExited = job.ParentPid <= 0;
        bool rollbackFailed = false;
        string? rollbackError = null;
        ILaunchedProcess? launched = null;
        UpdateInstallLock? installLock = null;
        try
        {
            logger($"辅助替换进程启动：{job.FromVersion} -> {job.ToVersion} target={target}");
            if (!File.Exists(staged))
            {
                throw new FileNotFoundException("待安装更新包不存在", staged);
            }
            if (!UpdateClient.IsSha256Hex(job.ExpectedSha256))
            {
                throw new UpdateVerificationException("任务文件缺少合法 SHA-256");
            }
            string actual = UpdateClient.ComputeFileSha256(staged);
            if (!string.Equals(actual, job.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateVerificationException($"更新包 SHA-256 校验失败（期望 {job.ExpectedSha256}，实际 {actual}）");
            }
            if (!parentExited)
            {
                await WaitForParentExitAsync(control, job.ParentPid, Math.Max(1000, job.WaitParentExitMs), ct).ConfigureAwait(false);
                parentExited = true;
            }
            // 跨进程更新锁：父进程退出后获取，保护换位、启动与回滚，避免与其它实例竞争。
            installLock = UpdateInstallLock.Acquire(target, TimeSpan.FromMilliseconds(Math.Max(1000, job.WaitParentExitMs)));
            if (!File.Exists(target))
            {
                throw new FileNotFoundException("当前可执行文件不存在，无法替换", target);
            }
            TryDelete(newPath);
            CopyFileWithRetry(staged, newPath);
            string copiedSha = UpdateClient.ComputeFileSha256(newPath);
            if (!string.Equals(copiedSha, job.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateVerificationException("复制到安装目录后的更新包 SHA-256 不一致");
            }

            var journal = new UpdateJournal
            {
                JobId = jobId,
                Phase = UpdateRecovery.PhasePrepared,
                TargetExe = target,
                OldExe = oldPath,
                NewExe = newPath,
                FromVersion = job.FromVersion,
                ToVersion = job.ToVersion,
                ExpectedSha256 = job.ExpectedSha256,
            };
            UpdateRecovery.Write(target, journal);

            // 先复制备份（不先移走目标），再原子覆盖目标，任何时刻目标路径都保留一个可启动 exe。
            CopyFileWithRetry(target, oldPath);
            backupCreated = true;
            journal.Phase = UpdateRecovery.PhaseBackupCreated;
            UpdateRecovery.Write(target, journal);
            try
            {
                RenameWithRetry(newPath, target, overwrite: true);
            }
            catch
            {
                if (File.Exists(target))
                {
                    // 原子覆盖失败时目标仍是旧版本，无需还原备份；仅清理 journal。
                    backupCreated = false;
                    UpdateRecovery.Delete(target);
                }
                else if (TryRestore(oldPath, target, logger, out string? restoreError))
                {
                    backupCreated = false;
                    rolledBack = true;
                    UpdateRecovery.Delete(target);
                }
                else
                {
                    rollbackFailed = true;
                    rollbackError = restoreError;
                    journal.Phase = UpdateRecovery.PhaseRollbackFailed;
                    journal.Error = $"换位失败且还原备份失败：{restoreError}";
                    UpdateRecovery.Write(target, journal);
                }
                throw;
            }
            swapped = true;
            backupCreated = false;
            journal.Phase = UpdateRecovery.PhaseSwapped;
            UpdateRecovery.Write(target, journal);
            logger("已换位新版本，启动健康确认（等待 WPF/Host 启动完成信号）…");

            string healthFile = string.IsNullOrWhiteSpace(job.HealthFile) ? target + ".health" : job.HealthFile;
            TryDelete(healthFile);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(healthFile)!);
            }
            catch
            {
            }
            List<string> launchArgs = new((job.RestartArgs ?? new List<string>()));
            launchArgs.Add("--update-health-file");
            launchArgs.Add(healthFile);
            launchArgs.Add("--update-health-token");
            launchArgs.Add(job.HealthToken);
            launched = control.Start(target, launchArgs, job.RestartWorkingDir);
            bool healthy = await WaitForHealthAsync(launched, healthFile, job.HealthToken, Math.Max(500, job.HealthTimeoutMs), ct).ConfigureAwait(false);
            if (!healthy)
            {
                throw new UpdateVerificationException("新版本启动健康确认失败（超时或进程提前退出）");
            }
            journal.Phase = UpdateRecovery.PhaseConfirmed;
            UpdateRecovery.Write(target, journal);
            TryDelete(oldPath);
            UpdateRecovery.Delete(target);
            swapped = false;
            launched.Dispose();
            launched = null;
            logger("新版本健康确认通过，更新完成");
            AcquireHealthFileCleanup(job);
            return WriteResult(true, null, false);
        }
        catch (Exception ex)
        {
            logger($"更新失败，准备回滚：{ex.GetType().Name}: {ex.Message}");
            if (launched is not null)
            {
                try
                {
                    if (!launched.HasExited)
                    {
                        launched.Kill();
                        await launched.WaitForExitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                launched.Dispose();
                launched = null;
            }
            if (rollbackFailed)
            {
                // 之前换位失败时已确认还原失败：保留证据，不再尝试。
            }
            else if (swapped)
            {
                try
                {
                    if (File.Exists(oldPath))
                    {
                        RenameWithRetry(oldPath, target, overwrite: true);
                        rolledBack = true;
                        swapped = false;
                        logger("已回滚到旧版本 exe");
                    }
                    else
                    {
                        rollbackFailed = true;
                        rollbackError = "旧版本备份 .old 不存在，无法回滚";
                    }
                }
                catch (Exception rollbackEx)
                {
                    rollbackFailed = true;
                    rollbackError = rollbackEx.Message;
                    logger($"回滚失败（旧版本保留在 {oldPath}）：{rollbackEx.Message}");
                }
            }
            else if (backupCreated)
            {
                rolledBack = TryRestore(oldPath, target, logger, out string? restoreError);
                backupCreated = !rolledBack;
                if (!rolledBack)
                {
                    rollbackFailed = true;
                    rollbackError = restoreError;
                }
            }
            if (rollbackFailed)
            {
                var journal = UpdateRecovery.TryRead(target) ?? new UpdateJournal
                {
                    JobId = jobId,
                    TargetExe = target,
                    OldExe = oldPath,
                    NewExe = newPath,
                    FromVersion = job.FromVersion,
                    ToVersion = job.ToVersion,
                    ExpectedSha256 = job.ExpectedSha256,
                };
                journal.Phase = UpdateRecovery.PhaseRollbackFailed;
                journal.Error = $"回滚失败：{rollbackError ?? ex.Message}";
                try
                {
                    UpdateRecovery.Write(target, journal);
                }
                catch (Exception journalEx)
                {
                    logger($"写入回滚失败 journal 失败：{journalEx.Message}");
                }
                TryDelete(newPath);
                AcquireHealthFileCleanup(job);
                string message = $"{ex.Message}；回滚失败：{rollbackError ?? "未知原因"}，旧版本备份保留在 {oldPath}，已禁止重启已知坏版本";
                logger(message);
                return WriteResult(false, message, false, rollbackFailed: true, rollbackError: rollbackError ?? ex.Message, backupPath: oldPath);
            }
            if (rolledBack || !swapped)
            {
                UpdateRecovery.Delete(target);
            }
            TryDelete(newPath);
            UpdateInstallResult result = WriteResult(false, ex.Message, rolledBack);
            AcquireHealthFileCleanup(job);
            // 仅在旧版本仍在目标路径且回滚成功/未换位时重新拉起；父进程仍存活时不重复拉起。
            try
            {
                if (parentExited && File.Exists(target))
                {
                    using ILaunchedProcess restored = control.Start(target, job.RestartArgs ?? new List<string>(), job.RestartWorkingDir);
                    logger($"已重新启动旧版本 exe（pid={restored.Id}）");
                }
            }
            catch (Exception restartEx)
            {
                logger($"重新启动旧版本失败：{restartEx.Message}");
            }
            return result;
        }
        finally
        {
            try
            {
                installLock?.Dispose();
            }
            catch
            {
            }
        }
    }

    private static async Task WaitForParentExitAsync(IProcessControl control, int parentPid, int timeoutMs, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (control.IsProcessAlive(parentPid))
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                throw new TimeoutException($"等待父进程 {parentPid} 退出超时");
            }
            ct.ThrowIfCancellationRequested();
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForHealthAsync(
        ILaunchedProcess process,
        string healthFile,
        string token,
        int timeoutMs,
        CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (IsHealthy(healthFile, token))
            {
                return true;
            }
            if (process.HasExited)
            {
                return IsHealthy(healthFile, token);
            }
            ct.ThrowIfCancellationRequested();
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
        return IsHealthy(healthFile, token);
    }

    private static bool IsHealthy(string healthFile, string token)
    {
        try
        {
            if (!File.Exists(healthFile))
            {
                return false;
            }
            string content = File.ReadAllText(healthFile).Trim();
            return string.IsNullOrEmpty(token) || content.Contains(token, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void AcquireHealthFileCleanup(UpdateJob job)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(job.HealthFile) && File.Exists(job.HealthFile))
            {
                File.Delete(job.HealthFile);
            }
        }
        catch
        {
        }
    }

    private static bool TryRestore(string oldPath, string target, Action<string> log, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(oldPath))
            {
                error = "旧版本备份不存在";
                return false;
            }
            // 直接原子覆盖目标，避免“先删除目标”造成程序消失窗口。
            RenameWithRetry(oldPath, target, overwrite: true);
            log("已恢复旧版本 exe");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            log($"恢复旧版本 exe 失败（旧文件保留在 {oldPath}）：{ex.Message}");
            return false;
        }
    }

    private static void CopyFileWithRetry(string source, string destination)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                File.Copy(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(200);
            }
        }
        throw new IOException($"复制更新包失败：{last?.Message}", last);
    }

    private static void RenameWithRetry(string source, string destination, bool overwrite)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(250);
            }
        }
        throw new IOException($"重命名 {source} -> {destination} 失败：{last?.Message}", last);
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

    public static void WriteResultFile(string path, UpdateInstallResult result)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }
}
