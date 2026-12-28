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

public sealed class UpdateCoordinatorOptions
{
    public required string DataDirectory { get; init; }
    public required string CurrentVersion { get; init; }
    public Uri ManifestBaseUri { get; init; } = new("https://8.163.29.60:10443/");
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
    /// <summary>测试注入：替代复制 exe/启动辅助进程；返回是否成功提交替换任务。</summary>
    public Func<UpdateJob, CancellationToken, Task<bool>>? HelperLauncher { get; init; }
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
    private readonly HttpClient? _ownedHttp;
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

    public UpdateCoordinator(UpdateCoordinatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _paths = new UpdatePaths(options.DataDirectory);
        _installId = _paths.LoadOrCreateInstallId(out _);
        if (options.HttpMessageHandler is not null)
        {
            _ownedHttp = new HttpClient(options.HttpMessageHandler) { Timeout = TimeSpan.FromSeconds(30) };
        }
        _client = new UpdateClient(options.ManifestBaseUri, _ownedHttp);
        UpdateInstallResult? lastResult = _paths.TryReadInstallResult();
        if (lastResult is not null)
        {
            LastInstallResult = lastResult;
            _paths.DeleteInstallResult();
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
    public bool IsBusy => _phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Installing;
    public bool HasAvailableUpdate => _manifest is { UpdateAvailable: true };
    public UpdateInstallResult? LastInstallResult { get; }
    public string InstallBannerText => _installBanner;
    public Uri ManifestBaseUri => _options.ManifestBaseUri;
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

    /// <summary>注册安装前钩子：Prepare 在替换 exe 前调用（暂停远控会话/通知对端），Resume 在安装未能启动时恢复会话。</summary>
    public IDisposable RegisterInstallHook(Func<CancellationToken, Task> prepare, Func<CancellationToken, Task>? resume = null)
    {
        var hook = new HookRegistration { Prepare = prepare, Resume = resume };
        lock (_hookGate)
        {
            _hooks.Add(hook);
        }
        return new HookHandle(this, hook);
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
            if (_disposed != 0 || _phase is UpdatePhase.Installing or UpdatePhase.Downloading or UpdatePhase.Verifying)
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
            if (_options.AutoDownload)
            {
                bool downloaded = await DownloadCoreAsync(manifest, ct).ConfigureAwait(false);
                if (downloaded && ShouldAutoInstall(manifest))
                {
                    shouldAutoInstall = true;
                }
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
            Log("[update] 强制更新已下载并通过校验，自动进入安装流程");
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
            });
        }
    }

    /// <summary>重新下载并校验当前清单（校验失败后可重试，不会替换当前版本）。</summary>
    public async Task<bool> DownloadAsync(CancellationToken ct = default)
    {
        bool shouldAutoInstall = false;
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
            bool ok = await DownloadCoreAsync(manifest, ct).ConfigureAwait(false);
            shouldAutoInstall = ok && ShouldAutoInstall(manifest);
            if (!ok)
            {
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
        if (shouldAutoInstall)
        {
            _ = Task.Run(() => InstallAsync());
        }
        return true;
    }

    private bool ShouldAutoInstall(UpdateManifest manifest) =>
        manifest.Force ? _options.AutoInstallForced : _options.AutoInstallOptional;

    private async Task<bool> DownloadCoreAsync(UpdateManifest manifest, CancellationToken ct)
    {
        string destination = _paths.StagedExePath(manifest.Version);
        _downloadProgress = 0;
        SetState(UpdatePhase.Downloading, error: string.Empty);
        var progress = new Progress<double>(percent =>
        {
            _downloadProgress = Math.Clamp(percent, 0, 100);
            NotifyStateChanged();
        });
        try
        {
            await _client.DownloadAsync(manifest, destination, progress, ct).ConfigureAwait(false);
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
    /// 执行安装：必要时先下载校验 → 调用安装前钩子暂停远控/通知对端 → 写入任务文件并启动辅助替换进程。
    /// 应用随后通过 ExitForInstall 回调退出；新版本启动后写健康标记，辅助进程确认或回滚。
    /// </summary>
    public async Task<bool> InstallAsync(CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            return false;
        }
        List<HookRegistration>? prepared = null;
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
            if (_phase != UpdatePhase.Ready)
            {
                if (!await DownloadCoreAsync(manifest, ct).ConfigureAwait(false))
                {
                    return false;
                }
            }
            string target = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            {
                SetState(UpdatePhase.Failed, error: "当前不是单文件 exe 部署（找不到可替换的可执行文件），无法自替换");
                return false;
            }
            string staged = _paths.StagedExePath(manifest.Version);
            if (!File.Exists(staged))
            {
                SetState(UpdatePhase.Failed, error: "更新包不存在，请重试下载");
                return false;
            }

            SetState(UpdatePhase.Installing, error: string.Empty);
            _installBanner = $"正在更新到 v{manifest.Version}…";
            NotifyStateChanged();

            prepared = new List<HookRegistration>();
            foreach (HookRegistration hook in HooksSnapshot())
            {
                try
                {
                    await hook.Prepare(ct).ConfigureAwait(false);
                    prepared.Add(hook);
                }
                catch (UpdateInstallAbortedException abort)
                {
                    Log($"[update] 安装被钩子放弃（保持远控会话）: {abort.Message}");
                    await ResumeHooksAsync(prepared).ConfigureAwait(false);
                    prepared = null;
                    string stagedExistsPath = _paths.StagedExePath(manifest.Version);
                    SetState(File.Exists(stagedExistsPath) ? UpdatePhase.Ready : UpdatePhase.Available, error: string.Empty);
                    return false;
                }
                catch (Exception ex)
                {
                    Log($"[update] 安装前钩子异常已忽略: {ex.Message}");
                }
            }

            string jobId = Guid.NewGuid().ToString("N");
            string healthFile = Path.Combine(_paths.UpdatesDirectory, $"health-{jobId}.txt");
            string jobFile = _paths.JobFilePath(jobId);
            List<string> restartArgs = UpdateHealth.StripHealthArguments(_options.RestartArguments)
                .Where(a => a != "--update-helper")
                .ToList();
            var job = new UpdateJob
            {
                TargetExe = target,
                StagedExe = staged,
                ExpectedSha256 = manifest.Sha256,
                FromVersion = _options.CurrentVersion,
                ToVersion = manifest.Version,
                ParentPid = Environment.ProcessId,
                WaitParentExitMs = 30000,
                RestartArgs = restartArgs,
                RestartWorkingDir = Path.GetDirectoryName(target) ?? Environment.CurrentDirectory,
                HealthToken = jobId,
                HealthFile = healthFile,
                HealthTimeoutMs = 45000,
                ResultFile = _paths.ResultFile,
                LogFile = _paths.LogFile,
            };
            Directory.CreateDirectory(_paths.JobsDirectory);
            File.WriteAllText(jobFile, JsonSerializer.Serialize(job, new JsonSerializerOptions { WriteIndented = true }));

            bool ok;
            if (_options.HelperLauncher is not null)
            {
                ok = await _options.HelperLauncher(job, ct).ConfigureAwait(false);
            }
            else
            {
                ok = LaunchHelperProcess(jobFile, target, jobId);
            }
            if (!ok)
            {
                throw new InvalidOperationException("启动更新辅助进程失败");
            }
            launched = true;
            Log($"[update] 辅助替换进程已启动：{_options.CurrentVersion} -> {manifest.Version} job={jobFile}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!launched)
            {
                SetState(UpdatePhase.Failed, error: "安装已取消");
            }
        }
        catch (Exception ex)
        {
            SetState(UpdatePhase.Failed, error: $"启动更新失败：{ex.Message}");
            Log($"[update] 安装失败: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }

        if (!launched)
        {
            if (prepared is not null)
            {
                await ResumeHooksAsync(prepared).ConfigureAwait(false);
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

    private bool LaunchHelperProcess(string jobFile, string targetExe, string jobId)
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
        _client.Dispose();
        _ownedHttp?.Dispose();
        _lifetimeCts.Dispose();
    }
}
