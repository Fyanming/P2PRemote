using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using P2PRemote.Update;

namespace P2PRemote.App.Services;

public enum UpdateCheckTrigger
{
    Startup,
    Periodic,
    Manual,
}

public sealed record UpdateServiceResult(bool Handled, bool Ok, bool Cancelled = false, string? Error = null);

public sealed class UpdateCoordinatorOptions
{
    public required string DataDirectory { get; init; }
    public required string CurrentVersion { get; init; }
    /// <summary>更新信任配置（清单基址、SPKI 指纹、Ed25519 公钥），默认使用 P2PRemote.Update 内置值；测试可注入。</summary>
    public UpdateTrustConfig TrustConfig { get; init; } = UpdateTrustConfig.Default;
    public string Channel { get; init; } = "stable";
    public string Platform { get; init; } = UpdatePlatform.Current();
    public bool AutoCheck { get; init; } = true;
    public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromHours(6);
    public bool AutoDownload { get; init; } = true;
    public bool AutoInstallForced { get; init; } = true;
    /// <summary>非强制更新下载校验通过后是否自动安装（GUI 默认 false 留给更新页「立即更新/稍后」，无头被控端可设 true）。</summary>
    public bool AutoInstallOptional { get; init; }
    public string ExecutablePath { get; init; } = Environment.ProcessPath ?? string.Empty;
    public IReadOnlyList<string> RestartArguments { get; init; } = Array.Empty<string>();
    public HttpMessageHandler? HttpMessageHandler { get; init; }
    /// <summary>测试注入：安装目录可用空间（字节）；默认读取 DriveInfo。</summary>
    public Func<string, long>? FreeSpaceProvider { get; init; }
    /// <summary>测试注入：替代复制 exe/启动辅助进程；返回是否成功提交替换任务。</summary>
    public Func<UpdateJob, CancellationToken, Task<bool>>? HelperLauncher { get; init; }

    /// <summary>GUI 模式：下载移交辅助进程（退出后弹进度条窗口执行下载+校验+替换），App 点击更新后立即退出。</summary>
    public bool DelegateDownloadToHelper { get; init; }
    /// <summary>服务模式：若开机自启服务已安装，先经 UAC Broker 原子更新服务二进制并健康检查/回滚。</summary>
    public Func<string, string, string, CancellationToken, Task<UpdateServiceResult>>? ServiceUpdater { get; init; }
    public Action<string>? Log { get; init; }
    public Action? ExitForInstall { get; set; }
}

/// <summary>
/// 更新协调器（内嵌在 App，GUI 与 host --headless 共用）：
/// 启动/定时/手动检查 → 下载并按 SHA-256 校验 → 安装前暂停钩子（远控会话 session.pause / 被控端 session.updating+bye）
/// → 复制当前 exe 为辅助进程执行单文件自替换与健康回滚 → 通知应用退出重启。
/// </summary>
public sealed class UpdateCoordinator : IAsyncDisposable
{
    private sealed class HookRegistration
    {
        public required Func<CancellationToken, Task> Prepare { get; init; }
        public Func<CancellationToken, Task>? Resume { get; init; }
        public Func<bool>? IsActive { get; init; }
        public Func<string, int, CancellationToken, Task>? ReportProgress { get; init; }
        public Func<CancellationToken, Task>? Applying { get; init; }
        public Func<CancellationToken, Task>? Finalize { get; init; }
        /// <summary>下载校验通过、切换前才写入重连交接（resume.bin），TTL 从切换时刻起算。</summary>
        public Func<CancellationToken, Task>? PersistResume { get; init; }
    }

    private sealed class InstallEarlyAbortException : Exception
    {
        public InstallEarlyAbortException(string message) : base(message) { }
    }

    private sealed class HookHandle : IDisposable
    {
        private readonly UpdateCoordinator _owner;
        private readonly HookRegistration _hook;
        private int _disposed;

        public HookHandle(UpdateCoordinator owner, HookRegistration hook)
        {
            _owner = owner;
            _hook = hook;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.RemoveHook(_hook);
            }
        }
    }

    private readonly UpdateCoordinatorOptions _options;
    private readonly UpdatePaths _paths;
    private readonly UpdateClient _client;
    private readonly string _installId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _hookGate = new();
    private readonly List<HookRegistration> _hooks = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private Task? _loopTask;
    private int _started;
    private int _disposed;
    private UpdatePhase _phase = UpdatePhase.Idle;
    private UpdateManifest? _manifest;
    private string _errorText = string.Empty;
    private double _downloadProgress;
    private DateTimeOffset? _lastCheckedAt;
    private string _installBanner = string.Empty;
    private List<HookRegistration>? _preparedHooks;
    private string? _preparedManifestVersion;
    private bool _autoInstallPending;
    private UpdateInstallLock? _installLock;

    public UpdateCoordinator(UpdateCoordinatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _paths = new UpdatePaths(options.DataDirectory);
        _installId = _paths.LoadOrCreateInstallId(out _);
        _client = new UpdateClient(options.TrustConfig, options.HttpMessageHandler);
        UpdateInstallResult? lastResult = _paths.TryReadInstallResult();
        if (lastResult is not null)
        {
            LastInstallResult = lastResult;
            _paths.DeleteInstallResult();
        }
        else
        {
            // 新版 helper 将结果写到安装目录 updates/result.json（受限路径），新进程优先读取并清理。
            try
            {
                string exe = ResolveExecutablePath();
                if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                {
                    string installDir = Path.GetDirectoryName(Path.GetFullPath(exe)) ?? string.Empty;
                    if (!string.IsNullOrEmpty(installDir))
                    {
                        var installPaths = new UpdatePaths(installDir);
                        UpdateInstallResult? installResult = installPaths.TryReadInstallResult();
                        if (installResult is not null)
                        {
                            LastInstallResult = installResult;
                            installPaths.DeleteInstallResult();
                            lastResult = installResult;
                        }
                    }
                }
            }
            catch
            {
            }
        }
        if (lastResult is not null)
        {
            if (!lastResult.Ok)
            {
                _phase = UpdatePhase.Failed;
                _errorText = $"上次更新到 v{lastResult.ToVersion} 失败：{lastResult.Error}（{(lastResult.RolledBack ? "已回滚到当前版本" : "未替换当前版本")}，可重试）";
                Log($"[update] 读取到上次更新失败结果: {_errorText}");
            }
            else
            {
                Log($"[update] 上次已成功更新到 v{lastResult.ToVersion}");
            }
        }
    }

    public string CurrentVersion => _options.CurrentVersion;
    public string Channel => _options.Channel;
    public string InstallId => _installId;
    public string DataDirectory => _options.DataDirectory;
    public UpdatePaths Paths => _paths;
    public UpdatePhase Phase => _phase;
    public UpdateManifest? Manifest => _manifest;
    public string ErrorText => _errorText;
    public double DownloadProgress => _downloadProgress;
    public DateTimeOffset? LastCheckedAt => _lastCheckedAt;
    public bool IsForced => _manifest is { UpdateAvailable: true, Force: true };
    /// <summary>强制待更新：阻断发起新远控（被控端另由 HostAgent 拒绝新入站 errorCode=host_updating）。</summary>
    public bool IsForcedUpdatePending => IsForced && _phase is UpdatePhase.Checking or UpdatePhase.Available
        or UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Ready or UpdatePhase.Failed or UpdatePhase.Installing;
    public bool IsBusy => _phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Installing;
    public bool HasAvailableUpdate => _manifest is { UpdateAvailable: true };
    public UpdateInstallResult? LastInstallResult { get; }
    public string InstallBannerText => _installBanner;
    public Uri ManifestBaseUri => _options.TrustConfig.ManifestBaseUri;
    public UpdateTrustConfig TrustConfig => _options.TrustConfig;
    private IReadOnlyList<HookRegistration> HooksSnapshot()
    {
        lock (_hookGate)
        {
            return _hooks.ToList();
        }
    }

    public event EventHandler? StateChanged;

    /// <summary>辅助进程提交成功后的退出回调（GUI 走统一 RequestExit；headless 取消运行循环）。</summary>
    public Action? ExitForInstall { get; set; }

    /// <summary>
    /// 注册安装钩子：
    /// Prepare 在下载前（强制/手动安装）暂停远控会话，Resume 在下载/安装失败时恢复；
    /// ReportProgress 在下载阶段每秒广播 session.updating(downloading, progress)；
    /// Applying 在切换 exe 前发送 applying；Finalize 在辅助进程已启动、退出前发送 bye(updating)。
    /// IsActive 用于判断当前是否存在需要先暂停的活跃远控会话。
    /// </summary>
    public IDisposable RegisterInstallHook(
        Func<CancellationToken, Task> prepare,
        Func<CancellationToken, Task>? resume = null,
        Func<bool>? isActive = null,
        Func<string, int, CancellationToken, Task>? reportProgress = null,
        Func<CancellationToken, Task>? applying = null,
        Func<CancellationToken, Task>? finalize = null,
        Func<CancellationToken, Task>? persistResume = null)
    {
        var hook = new HookRegistration
        {
            Prepare = prepare,
            Resume = resume,
            IsActive = isActive,
            ReportProgress = reportProgress,
            Applying = applying,
            Finalize = finalize,
            PersistResume = persistResume,
        };
        lock (_hookGate)
        {
            _hooks.Add(hook);
        }
        return new HookHandle(this, hook);
    }

    private bool HasActiveHooks()
    {
        foreach (HookRegistration hook in HooksSnapshot())
        {
            try
            {
                if (hook.IsActive?.Invoke() == true)
                {
                    return true;
                }
            }
            catch
            {
            }
        }
        return false;
    }

    private async Task<List<HookRegistration>> PrepareHooksAsync(CancellationToken ct)
    {
        var prepared = new List<HookRegistration>();
        foreach (HookRegistration hook in HooksSnapshot())
        {
            try
            {
                await hook.Prepare(ct).ConfigureAwait(false);
                prepared.Add(hook);
            }
            catch (UpdateInstallAbortedException)
            {
                await ResumeHooksAsync(prepared).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                Log($"[update] 安装前钩子异常已忽略: {ex.Message}");
            }
        }
        return prepared;
    }

    private async Task ReportProgressHooksAsync(string version, double percent, CancellationToken ct)
    {
        int progress = (int)Math.Clamp(Math.Round(percent), 0, 100);
        foreach (HookRegistration hook in HooksSnapshot())
        {
            if (hook.ReportProgress is null)
            {
                continue;
            }
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await hook.ReportProgress(version, progress, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[update] 下载进度广播钩子异常已忽略: {ex.Message}");
            }
        }
    }

    private async Task InvokeApplyingHooksAsync(CancellationToken ct)
    {
        foreach (HookRegistration hook in HooksSnapshot())
        {
            if (hook.Applying is null)
            {
                continue;
            }
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await hook.Applying(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[update] applying 广播钩子异常已忽略: {ex.Message}");
            }
        }
    }

    private async Task InvokePersistResumeHooksAsync(CancellationToken ct)
    {
        foreach (HookRegistration hook in HooksSnapshot())
        {
            if (hook.PersistResume is null)
            {
                continue;
            }
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await hook.PersistResume(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[update] 重连交接保存钩子异常已忽略: {ex.Message}");
            }
        }
    }

    private bool EnsureInstallTargetReadyLocked(UpdateManifest manifest)
    {
        string target = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            SetState(UpdatePhase.Failed, error: "当前不是单文件 exe 部署（找不到可替换的可执行文件），无法自替换");
            return false;
        }
        try
        {
            UpdateInstallPrecheck.Check(
                Path.GetFullPath(target),
                manifest.SizeBytes,
                _options.FreeSpaceProvider,
                checkWritable: _options.ServiceUpdater is null);
            if (_installLock is null)
            {
                _installLock = UpdateInstallLock.Acquire(target);
            }
            return true;
        }
        catch (UpdateLockException ex)
        {
            SetState(UpdatePhase.Failed, error: $"{ex.Message}（请等待另一个实例完成更新后重试）");
            Log($"[update] 获取更新锁失败: {ex.Message}");
            return false;
        }
        catch (UpdatePrecheckException ex)
        {
            SetState(UpdatePhase.Failed, error: ex.Message);
            Log($"[update] 安装前预检失败 code={ex.Code}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            SetState(UpdatePhase.Failed, error: $"安装目录检查失败：{ex.Message}");
            Log($"[update] 安装目录检查异常: {ex.Message}");
            return false;
        }
    }

    private void ReleaseInstallLock()
    {
        try
        {
            _installLock?.Dispose();
        }
        catch
        {
        }
        _installLock = null;
    }

    private async Task InvokeFinalizeHooksAsync()
    {
        foreach (HookRegistration hook in HooksSnapshot())
        {
            if (hook.Finalize is null)
            {
                continue;
            }
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await hook.Finalize(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[update] finalize 告别钩子异常已忽略: {ex.Message}");
            }
        }
    }

    private void RemoveHook(HookRegistration hook)
    {
        lock (_hookGate)
        {
            _hooks.Remove(hook);
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || _disposed != 0)
        {
            return;
        }
        if (!_options.AutoCheck)
        {
            Log("[update] 已关闭自动检查更新（仅保留手动检查）");
            return;
        }
        _loopTask = Task.Run(() => RunLoopAsync(_lifetimeCts.Token));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_options.StartupDelay > TimeSpan.Zero)
            {
                await Task.Delay(_options.StartupDelay, ct).ConfigureAwait(false);
            }
            UpdateCheckTrigger trigger = UpdateCheckTrigger.Startup;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await CheckNowAsync(trigger, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log($"[update] 定时检查异常: {ex.Message}");
                }
                trigger = UpdateCheckTrigger.Periodic;
                await Task.Delay(_options.CheckInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task CheckNowAsync(UpdateCheckTrigger trigger, CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            return;
        }
        bool shouldAutoInstall = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed != 0 || _autoInstallPending
                || _phase is UpdatePhase.Installing or UpdatePhase.Downloading or UpdatePhase.Verifying)
            {
                return;
            }
            SetState(UpdatePhase.Checking, error: string.Empty);
            Log($"[update] 检查更新 trigger={trigger} version={_options.CurrentVersion} channel={_options.Channel} install_id={_installId}");
            UpdateManifest manifest;
            try
            {
                manifest = await _client.FetchManifestAsync(
                    _installId,
                    _options.Channel,
                    _options.Platform,
                    _options.CurrentVersion,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                SetState(UpdatePhase.Failed, error: "更新检查已取消");
                return;
            }
            catch (Exception ex)
            {
                SetState(UpdatePhase.Failed, error: FormatError(ex));
                Log($"[update] 检查失败: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            _manifest = manifest;
            _lastCheckedAt = DateTimeOffset.Now;
            if (!manifest.UpdateAvailable)
            {
                _downloadProgress = 0;
                SetState(UpdatePhase.UpToDate, error: string.Empty);
                Log($"[update] 已是最新版本 v{manifest.Version}（gray_miss={manifest.GrayMiss}）");
                return;
            }
            Log($"[update] 发现新版本 v{manifest.Version} force={manifest.Force} size={manifest.SizeBytes?.ToString() ?? "未知"}");
            _downloadProgress = 0;
            SetState(UpdatePhase.Available, error: string.Empty);
            if (!_options.AutoDownload)
            {
                return;
            }

            bool forcedAuto = manifest.Force && _options.AutoInstallForced;
            if (!forcedAuto && HasActiveHooks())
            {
                // 非强制更新且存在活跃远控会话：不后台抢占带宽、不自动暂停，仅在更新页提示可用；
                // 用户点击「立即更新」后走「先暂停 → 再下载校验 → 切换」。
                Log("[update] 存在活跃远控会话，非强制更新跳过自动下载（等待用户手动立即更新）");
                return;
            }

            List<HookRegistration>? prepared = null;
            if (forcedAuto)
            {
                if (!EnsureInstallTargetReadyLocked(manifest))
                {
                    return;
                }
                // 强制更新：先暂停远控会话，再下载校验；失败时恢复会话。
                try
                {
                    prepared = await PrepareHooksAsync(ct).ConfigureAwait(false);
                }
                catch (UpdateInstallAbortedException abort)
                {
                    Log($"[update] 强制更新暂停钩子放弃: {abort.Message}");
                    ReleaseInstallLock();
                    SetState(UpdatePhase.Available, error: string.Empty);
                    return;
                }
                _preparedHooks = prepared;
                _preparedManifestVersion = manifest.Version;
            }

            bool downloaded = await DownloadCoreAsync(manifest, ct).ConfigureAwait(false);
            if (!downloaded)
            {
                List<HookRegistration> hooksToResume = _preparedHooks ?? prepared ?? new List<HookRegistration>();
                _preparedHooks = null;
                _preparedManifestVersion = null;
                ReleaseInstallLock();
                if (hooksToResume.Count > 0)
                {
                    await ResumeHooksAsync(hooksToResume).ConfigureAwait(false);
                    if (_phase == UpdatePhase.Failed)
                    {
                        _errorText = string.IsNullOrEmpty(_errorText)
                            ? "更新失败（已恢复远控会话）"
                            : _errorText + "；已恢复远控会话";
                        NotifyStateChanged();
                    }
                }
                return;
            }
            if (ShouldAutoInstall(manifest))
            {
                shouldAutoInstall = true;
                _autoInstallPending = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            _gate.Release();
        }

        if (shouldAutoInstall && _disposed == 0)
        {
            Log("[update] 更新包已下载并通过校验，自动进入安装流程");
            _ = Task.Run(async () =>
            {
                try
                {
                    await InstallAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"[update] 自动安装异常: {ex.Message}");
                }
                finally
                {
                    _autoInstallPending = false;
                }
            });
        }
    }

    /// <summary>重新下载并校验当前清单（校验失败后可重试，不会替换当前版本）。</summary>
    public async Task<bool> DownloadAsync(CancellationToken ct = default)
    {
        bool shouldAutoInstall = false;
        List<HookRegistration>? preparedForResume = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_manifest is not { UpdateAvailable: true } manifest)
            {
                return false;
            }
            if (_phase is UpdatePhase.Installing or UpdatePhase.Downloading or UpdatePhase.Verifying)
            {
                return false;
            }
            if (_preparedHooks is null || !string.Equals(_preparedManifestVersion, manifest.Version, StringComparison.OrdinalIgnoreCase))
            {
                bool pauseFirst = manifest.Force && _options.AutoInstallForced;
                if (pauseFirst)
                {
                    if (!EnsureInstallTargetReadyLocked(manifest))
                    {
                        return false;
                    }
                    try
                    {
                        _preparedHooks = await PrepareHooksAsync(ct).ConfigureAwait(false);
                        _preparedManifestVersion = manifest.Version;
                    }
                    catch (UpdateInstallAbortedException abort)
                    {
                        Log($"[update] 下载前暂停钩子放弃: {abort.Message}");
                        ReleaseInstallLock();
                        return false;
                    }
                }
            }
            bool ok = await DownloadCoreAsync(manifest, ct).ConfigureAwait(false);
            if (!ok)
            {
                preparedForResume = _preparedHooks;
                _preparedHooks = null;
                _preparedManifestVersion = null;
                ReleaseInstallLock();
            }
            else if (ShouldAutoInstall(manifest))
            {
                shouldAutoInstall = true;
                _autoInstallPending = true;
            }
        }
        finally
        {
            _gate.Release();
        }
        if (preparedForResume is not null && preparedForResume.Count > 0)
        {
            await ResumeHooksAsync(preparedForResume).ConfigureAwait(false);
        }
        if (shouldAutoInstall)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await InstallAsync().ConfigureAwait(false);
                }
                finally
                {
                    _autoInstallPending = false;
                }
            });
        }
        return true;
    }

    private static bool IsTargetDirectoryWritable(string targetExe)
    {
        try
        {
            string? dir = Path.GetDirectoryName(targetExe);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return false;
            }
            string probe = Path.Combine(dir, $".p2p-update-probe-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldAutoInstall(UpdateManifest manifest) =>
        manifest.Force ? _options.AutoInstallForced : _options.AutoInstallOptional;

    private async Task<bool> DownloadCoreAsync(UpdateManifest manifest, CancellationToken ct)
    {
        string destination = _paths.StagedExePath(manifest.Version);
        _downloadProgress = 0;
        SetState(UpdatePhase.Downloading, error: string.Empty);
        long lastBroadcastTicks = 0;
        async Task OnProgressAsync(double percent, CancellationToken token)
        {
            _downloadProgress = Math.Clamp(percent, 0, 100);
            NotifyStateChanged();
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref lastBroadcastTicks);
            // 下载阶段每秒广播一次 session.updating(downloading, progress)；首帧 0% 与结束 100% 立即广播。
            if (last == 0 || now - last >= 1000 || percent >= 99.9)
            {
                if (Interlocked.CompareExchange(ref lastBroadcastTicks, now, last) == last)
                {
                    await ReportProgressHooksAsync(manifest.Version, _downloadProgress, token).ConfigureAwait(false);
                }
            }
        }
        try
        {
            await _client.DownloadAsync(manifest, destination, OnProgressAsync, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(destination + ".part");
            SetState(UpdatePhase.Failed, error: "更新下载已取消");
            return false;
        }
        catch (UpdateVerificationException ex)
        {
            TryDelete(destination);
            TryDelete(destination + ".part");
            _downloadProgress = 0;
            SetState(UpdatePhase.Failed, error: $"更新包校验失败：{ex.Message}（已丢弃，未替换当前版本，可重试）");
            Log($"[update] 校验失败: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            TryDelete(destination + ".part");
            _downloadProgress = 0;
            SetState(UpdatePhase.Failed, error: $"下载更新失败：{ex.Message}（可重试）");
            Log($"[update] 下载失败: {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        _downloadProgress = 100;
        SetState(UpdatePhase.Verifying, error: string.Empty);
        try
        {
            string actual = UpdateClient.ComputeFileSha256(destination);
            if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(destination);
                _downloadProgress = 0;
                SetState(UpdatePhase.Failed, error: "更新包 SHA-256 校验失败（已丢弃，未替换当前版本，可重试）");
                Log($"[update] 落盘文件 SHA-256 不一致: {actual}");
                return false;
            }
        }
        catch (Exception ex)
        {
            TryDelete(destination);
            _downloadProgress = 0;
            SetState(UpdatePhase.Failed, error: $"更新包校验异常：{ex.Message}（可重试）");
            return false;
        }
        SetState(UpdatePhase.Ready, error: string.Empty);
        Log($"[update] 更新包下载并校验通过: {destination}");
        return true;
    }

    /// <summary>
    /// 执行安装：先暂停远控会话（强制/手动）→ 必要时下载校验（每秒广播 downloading 进度）→
    /// 切换前广播 applying → 写入任务文件并启动辅助替换进程 → 启动成功后发送 bye(updating) 并退出。
    /// 应用随后通过 ExitForInstall 回调退出；新版本启动后写健康标记，辅助进程确认或回滚。
    /// </summary>
    public async Task<bool> InstallAsync(CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            return false;
        }
        List<HookRegistration>? prepared = null;
        List<HookRegistration>? preparedForResume = null;
        bool launched = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_phase == UpdatePhase.Installing)
            {
                return false;
            }
            if (_manifest is not { UpdateAvailable: true } manifest)
            {
                SetState(UpdatePhase.Failed, error: "没有可安装的更新，请先检查更新");
                return false;
            }
            _autoInstallPending = false;
            string staged = _paths.StagedExePath(manifest.Version);
            if (_preparedHooks is not null
                && !string.Equals(_preparedManifestVersion, manifest.Version, StringComparison.OrdinalIgnoreCase))
            {
                List<HookRegistration> stale = _preparedHooks;
                _preparedHooks = null;
                _preparedManifestVersion = null;
                await ResumeHooksAsync(stale).ConfigureAwait(false);
            }
            // 安装目录可写/磁盘空间预检 + 跨进程更新锁必须在暂停会话前完成，失败不暂停。
            if (!EnsureInstallTargetReadyLocked(manifest))
            {
                return false;
            }
            string target = ResolveExecutablePath();
            prepared = _preparedHooks;
            bool needDownload = _phase != UpdatePhase.Ready || !File.Exists(staged);
            if (prepared is null)
            {
                try
                {
                    prepared = await PrepareHooksAsync(ct).ConfigureAwait(false);
                    _preparedHooks = prepared;
                    _preparedManifestVersion = manifest.Version;
                }
                catch (UpdateInstallAbortedException abort)
                {
                    Log($"[update] 安装被钩子放弃（保持远控会话）: {abort.Message}");
                    _preparedHooks = null;
                    _preparedManifestVersion = null;
                    ReleaseInstallLock();
                    SetState(File.Exists(staged) ? UpdatePhase.Ready : UpdatePhase.Available, error: string.Empty);
                    return false;
                }
            }
            bool delegateDownload = needDownload && _options.DelegateDownloadToHelper;
            if (delegateDownload)
            {
                // 下载移交辅助进程（UI 进度条）：App 端只保留预检与 manifest 信息，staged 文件由 helper 下载产出。
                Log($"[update] 下载移交辅助进程 UI：v{manifest.Version}（App 即将退出，进度窗口接管）");
            }
            else if (needDownload)
            {
                bool downloaded = await DownloadCoreAsync(manifest, ct).ConfigureAwait(false);
                if (!downloaded)
                {
                    preparedForResume = prepared;
                    _preparedHooks = null;
                    _preparedManifestVersion = null;
                    ReleaseInstallLock();
                    return false;
                }
            }
            if (!File.Exists(staged) && !delegateDownload)
            {
                SetState(UpdatePhase.Failed, error: "更新包不存在，请重试下载");
                preparedForResume = prepared;
                _preparedHooks = null;
                _preparedManifestVersion = null;
                ReleaseInstallLock();
                return false;
            }

            // 服务联动：GUI 运行于受保护目录时禁止静默失败；服务已安装时先更新服务版本（含健康检查与回滚）。
            bool targetWritable = IsTargetDirectoryWritable(target);
            bool serviceHandled = false;
            if (_options.ServiceUpdater is not null)
            {
                UpdateServiceResult serviceResult;
                try
                {
                    serviceResult = await _options.ServiceUpdater(staged, manifest.Version, manifest.Sha256, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    serviceResult = new UpdateServiceResult(true, false, false, ex.Message);
                }
                if (serviceResult.Handled)
                {
                    if (serviceResult.Cancelled)
                    {
                        throw new InstallEarlyAbortException("服务版本更新已取消（UAC 未授权），未替换当前版本");
                    }
                    if (!serviceResult.Ok)
                    {
                        throw new InstallEarlyAbortException($"服务版本更新失败：{serviceResult.Error}");
                    }
                    serviceHandled = true;
                    Log($"[update] 开机自启服务已更新到 v{manifest.Version}");
                }
            }
            if (!targetWritable)
            {
                if (serviceHandled)
                {
                    throw new InstallEarlyAbortException($"服务已更新到 v{manifest.Version}，但当前客户端位于受保护目录，无法自替换；请以管理员安装新版本或从新版本目录重启客户端");
                }
                throw new InstallEarlyAbortException("当前客户端位于受保护目录，无法自更新；请以管理员运行客户端或使用发布脚本更新");
            }

            // 下载校验通过、切换前才写入重连交接（resume.bin），TTL 从切换时刻起算。
            await InvokePersistResumeHooksAsync(ct).ConfigureAwait(false);

            string jobId = Guid.NewGuid().ToString("N");
            string installDir = Path.GetDirectoryName(target) ?? Environment.CurrentDirectory;
            string stagedInInstallDir = UpdateJobSecurity.StagedCopyPathFor(target, jobId);
            bool stagedReady = File.Exists(staged);
            if (stagedReady)
            {
                CopyFileWithRetry(staged, stagedInInstallDir);
                string stagedCopySha = UpdateClient.ComputeFileSha256(stagedInInstallDir);
                if (!string.Equals(stagedCopySha, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(stagedInInstallDir);
                    throw new UpdateVerificationException("复制待安装文件到安装目录后 SHA-256 不一致");
                }
            }
            else if (!delegateDownload)
            {
                throw new UpdateVerificationException("更新包缺失且未开启下载移交，无法安装");
            }
            SetState(UpdatePhase.Installing, error: string.Empty);
            _installBanner = $"正在更新到 v{manifest.Version}…";
            NotifyStateChanged();
            // 切换 exe 前广播 session.updating(applying)
            await InvokeApplyingHooksAsync(ct).ConfigureAwait(false);

            string healthFile = UpdateJobSecurity.HealthFilePathFor(target, jobId);
            string jobFile = UpdateJobSecurity.JobFilePathFor(target, jobId);
            string helperToken = UpdateJobSecurity.NewToken();
            List<string> restartArgs = UpdateHealth.StripHealthArguments(_options.RestartArguments)
                .Where(a => a is not "--update-helper" and not "--update-token" and not "--minimized" and not "--updated")
                .ToList();
            restartArgs.Add("--updated");
            var job = new UpdateJob
            {
                JobId = jobId,
                TargetExe = target,
                StagedExe = stagedInInstallDir,
                ExpectedSha256 = manifest.Sha256,
                FromVersion = _options.CurrentVersion,
                ToVersion = manifest.Version,
                ParentPid = Environment.ProcessId,
                WaitParentExitMs = 30000,
                RestartArgs = restartArgs,
                HelperTokenSha256 = UpdateJobSecurity.ComputeTokenHash(helperToken),
                HealthToken = jobId,
                HealthFile = healthFile,
                HealthTimeoutMs = 45000,
                RestartWorkingDir = installDir,
                ResultFile = UpdateJobSecurity.UpdatesResultPathFor(target),
                LogFile = UpdateJobSecurity.UpdatesLogPathFor(target),
                UiMode = delegateDownload,
                DownloadUrl = delegateDownload ? manifest.Url : null,
                TrustBaseUri = delegateDownload ? _options.TrustConfig.ManifestBaseUri.ToString() : null,
                DownloadSizeBytes = delegateDownload ? manifest.SizeBytes : null,
            };
            File.WriteAllText(jobFile, JsonSerializer.Serialize(job, new JsonSerializerOptions { WriteIndented = true }));

            bool ok;
            if (_options.HelperLauncher is not null)
            {
                ok = await _options.HelperLauncher(job, ct).ConfigureAwait(false);
            }
            else
            {
                ok = LaunchHelperProcess(jobFile, target, jobId, helperToken);
            }
            if (!ok)
            {
                TryDelete(jobFile);
                TryDelete(stagedInInstallDir);
                throw new InvalidOperationException("启动更新辅助进程失败");
            }
            launched = true;
            Log($"[update] 辅助替换进程已启动：{_options.CurrentVersion} -> {manifest.Version} job={jobFile}");
            // 辅助进程已提交：退出前发送 bye(updating) 告别并允许对端按计划内更新处理；
            // 更新锁保持到本进程退出/Dispose，辅助进程在父进程退出后接管，避免其它实例抢跑。
            await InvokeFinalizeHooksAsync().ConfigureAwait(false);
            _preparedHooks = null;
            _preparedManifestVersion = null;
            preparedForResume = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!launched)
            {
                SetState(UpdatePhase.Failed, error: "安装已取消");
                preparedForResume ??= prepared;
                _preparedHooks = null;
                _preparedManifestVersion = null;
            }
        }
        catch (InstallEarlyAbortException abort)
        {
            if (!launched)
            {
                SetState(UpdatePhase.Failed, error: abort.Message);
                preparedForResume ??= prepared;
                _preparedHooks = null;
                _preparedManifestVersion = null;
            }
            Log($"[update] 安装中止: {abort.Message}");
        }
        catch (Exception ex)
        {
            if (!launched)
            {
                SetState(UpdatePhase.Failed, error: $"启动更新失败：{ex.Message}");
                preparedForResume ??= prepared;
                _preparedHooks = null;
                _preparedManifestVersion = null;
            }
            Log($"[update] 安装失败: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (!launched)
            {
                ReleaseInstallLock();
            }
            _gate.Release();
        }

        if (!launched)
        {
            if (preparedForResume is not null && preparedForResume.Count > 0)
            {
                await ResumeHooksAsync(preparedForResume).ConfigureAwait(false);
            }
            return false;
        }
        try
        {
            (ExitForInstall ?? _options.ExitForInstall)?.Invoke();
        }
        catch (Exception ex)
        {
            Log($"[update] 触发退出回调异常: {ex.Message}");
        }
        return true;
    }

    private async Task ResumeHooksAsync(IEnumerable<HookRegistration> hooks)
    {
        foreach (HookRegistration hook in hooks.Reverse())
        {
            if (hook.Resume is null)
            {
                continue;
            }
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await hook.Resume(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[update] 恢复钩子异常已忽略: {ex.Message}");
            }
        }
    }

    private bool LaunchHelperProcess(string jobFile, string targetExe, string jobId, string helperToken)
    {
        try
        {
            string helperPath = Path.Combine(
                Path.GetDirectoryName(targetExe) ?? Environment.CurrentDirectory,
                Path.GetFileNameWithoutExtension(targetExe) + ".updater.exe");
            File.Copy(targetExe, helperPath, overwrite: true);
            var info = new ProcessStartInfo
            {
                FileName = helperPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(targetExe) ?? Environment.CurrentDirectory,
            };
            info.ArgumentList.Add("--update-helper");
            info.ArgumentList.Add(jobFile);
            info.ArgumentList.Add("--update-token");
            info.ArgumentList.Add(helperToken);
            using Process? process = Process.Start(info);
            if (process is null)
            {
                return false;
            }
            Log($"[update] 已复制辅助进程并启动 pid={process.Id} helper={helperPath}");
            return true;
        }
        catch (Exception ex)
        {
            Log($"[update] 启动辅助进程失败: {ex.Message}");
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
        throw new IOException($"复制待安装文件失败：{last?.Message}", last);
    }

    private string ResolveExecutablePath()
    {
        string configured = _options.ExecutablePath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }
        return Environment.ProcessPath ?? string.Empty;
    }

    private void SetState(UpdatePhase phase, string error)
    {
        _phase = phase;
        _errorText = error;
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
        }
    }

    private string FormatError(Exception ex)
    {
        return ex switch
        {
            UpdateServiceException service when service.StatusCode == System.Net.HttpStatusCode.TooManyRequests =>
                service.RetryAfter is { } retry ? $"{service.Message}（{Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds))} 秒后重试）" : service.Message,
            UpdateServiceException service => service.Message,
            UpdateSecurityException security => security.Message,
            OperationCanceledException => "更新检查超时",
            _ => $"检查更新失败：{ex.Message}",
        };
    }

    private void TryDelete(string path)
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

    private void Log(string message)
    {
        try
        {
            _options.Log?.Invoke(message);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _lifetimeCts.Cancel();
        }
        catch
        {
        }
        Task? loop = _loopTask;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        ReleaseInstallLock();
        _client.Dispose();
        _lifetimeCts.Dispose();
    }
}
