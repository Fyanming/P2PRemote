using System.IO;
using P2PRemote.App.Host;
using P2PRemote.Media.Windows.Desktop;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

/// <summary>
/// Session 0 LocalSystem 服务组合根：跨会话 Host 锁（冲突时 standby 不抢占）、host.json 加载/热更新、
/// HostAgent 网络栈（注入 IpcDesktopMediaProvider，不在服务内抓屏）、SessionMonitor、HelperSupervisor、
/// ServiceControlPipe、SendSAS；无 WPF、无桌面捕获、不打印/传输密钥。
/// </summary>
internal sealed class ServiceHostRuntime : IAsyncDisposable
{
    private readonly AutostartArguments _args;
    private readonly ServiceLog _log;
    private readonly string _exePath;
    private readonly string _version;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _statusGate = new();
    private CrossSessionHostLock? _hostLock;
    private HostConfigStore? _store;
    private HostConfig? _config;
    private HostAgent? _agent;
    private SessionMonitor? _monitor;
    private HelperSupervisor? _supervisor;
    private ServiceControlPipe? _controlPipe;
    private Task? _runTask;
    private string _serviceState = "STARTING";
    private string? _lastError;
    private DateTime _lastConfigWriteUtc = DateTime.MinValue;
    private volatile bool _configReloadRequested;
    private int _stopping;
    private int _disposed;
    private readonly object _stopGate = new();
    private Task? _stopTask;

    public ServiceHostRuntime(AutostartArguments args, ServiceLog log)
    {
        _args = args;
        _log = log;
        _exePath = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        _version = typeof(ServiceHostRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
    }

    public void Start()
    {
        _runTask = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
    }

    public void OnSessionChange(int eventType, int sessionId)
    {
        try
        {
            _monitor?.OnSessionChange(eventType, sessionId);
        }
        catch (Exception ex)
        {
            _log.Write($"[service] 会话事件处理异常: {ex.Message}");
        }
    }

    public Task StopAsync(TimeSpan timeout)
    {
        lock (_stopGate)
        {
            if (_stopTask is null)
            {
                _stopping = 1;
                _serviceState = "STOP_PENDING";
                _log.Write("[service] 收到停止请求，开始优雅清理");
                try
                {
                    _cts.Cancel();
                }
                catch
                {
                }
                _stopTask = StopCoreAsync(timeout);
            }
            return _stopTask;
        }
    }

    private async Task StopCoreAsync(TimeSpan timeout)
    {
        Task? task = _runTask;
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Write("[service] 清理超时，SCM/Job 兜底终止助手");
            }
            catch
            {
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _log.Write($"[service] 启动 P2PRemoteAutostart v{_version} pid={Environment.ProcessId} session={System.Diagnostics.Process.GetCurrentProcess().SessionId} config={_args.ConfigPath} instance={_args.InstanceHash}");
            try
            {
                ProgramDataSecurity.EnsureRoot(_args.OwnerSid);
            }
            catch (Exception ex)
            {
                _log.Write($"[service] ProgramData 目录 ACL 加固失败: {ex.Message}");
            }
            HelperProcessLauncher.EnableServicePrivileges(msg => _log.Write(msg));
            _store = new HostConfigStore(_args.ConfigPath);
            _config = _store.Load();
            _lastConfigWriteUtc = SafeLastWriteUtc(_store.FilePath);

            _controlPipe = new ServiceControlPipe(
                _args.InstanceHash!,
                _args.OwnerSid!,
                BuildStatusSnapshot,
                OnConfigChangeRequested,
                () => _agent?.DisconnectCurrentSession(),
                OnRestartHelperRequested,
                msg => _log.Write(msg),
                onPauseUpdate: async ct =>
                {
                    HostAgent? agent = _agent;
                    if (agent is null)
                    {
                        return false;
                    }
                    bool paused = await agent.PauseForUpdateAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    _log.Write($"[service][update] 暂停入站会话 handshake={(paused ? "ok" : "failed")}");
                    return paused;
                },
                onResumeUpdate: async ct =>
                {
                    HostAgent? agent = _agent;
                    if (agent is not null)
                    {
                        await agent.ResumeAfterUpdateCanceledAsync(ct).ConfigureAwait(false);
                    }
                },
                onUpdating: async (state, progress, version, ct) =>
                {
                    HostAgent? agent = _agent;
                    if (agent is not null)
                    {
                        TimeSpan? retry = string.Equals(state, "applying", StringComparison.OrdinalIgnoreCase)
                            ? TimeSpan.FromSeconds(4)
                            : null;
                        await agent.BroadcastUpdatingAsync(state, progress, version, retry, ct).ConfigureAwait(false);
                    }
                },
                onFinalizeUpdate: async ct =>
                {
                    HostAgent? agent = _agent;
                    if (agent is not null)
                    {
                        await agent.FinalizeForUpdateAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                    }
                });
            try
            {
                _controlPipe.Start();
            }
            catch (Exception ex)
            {
                _log.Write($"[service] 创建服务控制管道失败: {ex.Message}");
            }

            // 1) 跨会话 Host 锁：若被旧 GUI Host/旧任务进程占用，进入 standby 周期重试，绝不抢占/双监听。
            bool notifiedStandby = false;
            while (!ct.IsCancellationRequested)
            {
                var lockHandle = new CrossSessionHostLock(_store.FilePath, _args.OwnerSid);
                if (lockHandle.Acquired)
                {
                    _hostLock = lockHandle;
                    _log.Write("[service] 已获取跨会话 Host 锁");
                    break;
                }
                lockHandle.Dispose();
                if (!notifiedStandby)
                {
                    notifiedStandby = true;
                    _serviceState = "STANDBY";
                    _lastError = "检测到旧版后台进程/其他 Host 占用配置锁，服务待命重试（不抢占）";
                    _log.Write("[service] " + _lastError);
                }
                try
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _serviceState = "RUNNING";
            _lastError = null;

            // 2) 会话监控 + 助手监督（网络栈先于/并行于助手启动；无桌面时仅等待状态）
            _monitor = new SessionMonitor(msg => _log.Write(msg));
            _monitor.Start();
            _supervisor = new HelperSupervisor(
                _args.InstanceHash!,
                Environment.ProcessId,
                _exePath,
                _version,
                DisplayRestoreJournal.DefaultPath,
                msg => _log.Write(msg));
            _supervisor.Start(_monitor);

            // 3) HostAgent 网络核心（Punch/LAN/Relay/ARQ/准入/文件/端口映射），媒体经助手 IPC 提供
            _agent = new HostAgent(new HostAgentOptions
            {
                ConfigStore = _store,
                Config = _config,
                DesktopMedia = _supervisor,
                AppVersion = _version,
                ApprovalCallback = async (request, token) =>
                {
                    ServiceControlPipe? pipe = _controlPipe;
                    if (pipe is null || pipe.ConnectedClients == 0)
                    {
                        _log.Write("[service] Ask 策略无 owner GUI 可确认，显式拒绝（不静默接受）");
                        return false;
                    }
                    return await pipe.RequestApprovalAsync(request, token).ConfigureAwait(false);
                },
                ClipboardApprovalCallback = offer =>
                {
                    ServiceControlPipe? pipe = _controlPipe;
                    if (pipe is null || pipe.ConnectedClients == 0)
                    {
                        _log.Write("[service] 剪贴板 Ask 确认无 owner GUI，已拒绝");
                        return Task.FromResult(false);
                    }
                    return pipe.RequestClipboardApprovalAsync(offer, CancellationToken.None);
                },
                Log = msg => _log.Write(msg),
                StatusChanged = OnHostStatusChanged,
            });
            _serviceState = "RUNNING";
            Task agentTask = _agent.RunAsync(ct);
            Task configWatchTask = ConfigWatchLoopAsync(ct);

            try
            {
                await Task.WhenAll(agentTask, configWatchTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _log.Write($"[service] 运行异常: {ex.GetType().Name}: {ex.Message}");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _log.Write($"[service] 启动/运行失败: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            await CleanupAsync().ConfigureAwait(false);
        }
    }

    private async Task ConfigWatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (_store is null || _agent is null)
            {
                continue;
            }
            DateTime writeUtc = SafeLastWriteUtc(_store.FilePath);
            if (writeUtc != _lastConfigWriteUtc || _configReloadRequested)
            {
                _configReloadRequested = false;
                _lastConfigWriteUtc = writeUtc;
                try
                {
                    HostConfig reloaded = _store.Load();
                    _config = reloaded;
                    _agent.ReloadConfig(reloaded);
                    _log.Write($"[service] 已热更新 host.json（policy={HostPolicyNames.ToWire(reloaded.AccessPolicyValue)} deviceBound={!string.IsNullOrEmpty(reloaded.DeviceId)}）");
                }
                catch (Exception ex)
                {
                    _log.Write($"[service] 热更新配置失败: {ex.Message}");
                }
            }
        }
    }

    private static DateTime SafeLastWriteUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private void OnConfigChangeRequested()
    {
        // 不取消生命周期；仅置标志由 ConfigWatchLoop 下一拍重载。
        _configReloadRequested = true;
    }

    private void OnRestartHelperRequested()
    {
        HelperSupervisor? supervisor = _supervisor;
        if (supervisor is null)
        {
            return;
        }
        _log.Write("[service] 收到 restart_helper 请求");
        _ = Task.Run(async () =>
        {
            try
            {
                await supervisor.RequestRestartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Write($"[service] 重启助手失败: {ex.Message}");
            }
        });
    }

    private void OnHostStatusChanged(HostRuntimeInfo status)
    {
        // 仅记录状态变化摘要，不含连接密码/密钥。
        _log.Write($"[service][host] listening={status.Listening} busy={status.Busy} sessions={status.SessionsServed} policy={HostPolicyNames.ToWire(status.Policy)} lastError={status.LastError ?? "无"}");
    }

    private ServiceStatusSnapshot BuildStatusSnapshot()
    {
        HostRuntimeInfo? host = _agent?.Status;
        HostDesktopState? desktop = _supervisor?.CurrentState;
        lock (_statusGate)
        {
            return new ServiceStatusSnapshot
            {
                ServiceState = _serviceState,
                Version = _version,
                HostListening = host?.Listening ?? false,
                HostPolicy = host is null ? string.Empty : HostPolicyNames.ToWire(host.Policy),
                HostBusy = host?.Busy ?? false,
                SessionsServed = host?.SessionsServed ?? 0,
                HostLastError = host?.LastError,
                HelperState = desktop is null ? (_serviceState == "STANDBY" ? "standby" : "unknown") : desktop.WireState,
                HelperReason = desktop?.Reason,
                DesktopKind = desktop?.DesktopKind ?? "none",
                DesktopName = desktop?.DesktopName,
                SecureDesktop = desktop?.SecureDesktop ?? false,
                CaptureSource = desktop?.CaptureSource ?? "none",
                HelperGeneration = _supervisor?.CurrentGeneration ?? 0,
                HelperPid = _supervisor?.CurrentHelperPid ?? 0,
                HelperSession = _supervisor?.CurrentHelperSession ?? 0,
                HelperConnected = _supervisor?.HasConnection ?? false,
                InputAvailable = desktop?.InputAvailable ?? false,
                ClipboardAvailable = desktop?.ClipboardAvailable ?? false,
                ConsecutiveFailures = _supervisor?.ConsecutiveFailures ?? 0,
                LastError = _lastError ?? host?.LastError ?? _supervisor?.LastErrorText,
            };
        }
    }

    private async Task CleanupAsync()
    {
        _serviceState = "STOPPING";
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        HostAgent? agent = _agent;
        _agent = null;
        if (agent is not null)
        {
            try
            {
                agent.DisconnectCurrentSession();
                await agent.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        HelperSupervisor? supervisor = _supervisor;
        _supervisor = null;
        if (supervisor is not null)
        {
            try
            {
                await supervisor.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        SessionMonitor? monitor = _monitor;
        _monitor = null;
        monitor?.Dispose();
        ServiceControlPipe? pipe = _controlPipe;
        _controlPipe = null;
        if (pipe is not null)
        {
            try
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        CrossSessionHostLock? hostLock = _hostLock;
        _hostLock = null;
        hostLock?.Dispose();
        _log.Write("[service] 已停止（会话/助手/端点已释放，Host 锁已释放）");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await StopAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        _cts.Dispose();
    }
}
