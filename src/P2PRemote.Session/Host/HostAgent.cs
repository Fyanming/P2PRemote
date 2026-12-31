using System.Net;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Display;
using P2PRemote.Session.FileTransfer;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Session.PortMapping;
using P2PRemote.Session.Presence;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Shell;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

public sealed class HostAgentOptions
{
    public required HostConfigStore ConfigStore { get; init; }
    public HostConfig Config { get; init; } = new();
    public ServerEndpoints? Endpoints { get; init; }
    public IHostMediaFactory? Media { get; init; }
    /// <summary>服务模式：桌面媒体由助手 IPC 提供；设置后不再使用本地 Media 抓屏/编码。</summary>
    public IHostDesktopMediaProvider? DesktopMedia { get; init; }
    public Func<HostApprovalRequest, CancellationToken, Task<bool>>? ApprovalCallback { get; init; }
    public Func<ClipboardOffer, Task<bool>>? ClipboardApprovalCallback { get; init; }
    /// <summary>远程命令行（信道 4）Ask 策略本机确认回调；null 视为拒绝（不静默放行）。</summary>
    public Func<Task<bool>>? ShellApprovalCallback { get; init; }
    public IInputInjector? InputInjector { get; init; }
    public Action<string>? Log { get; init; }
    public TimeSpan ApprovalTimeout { get; init; } = HostAgent.DefaultApprovalTimeout;
    public TimeSpan AcceptRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>等待打洞 incoming 的超时；常驻 Host 使用长等待以保持同一 UDP socket / LAN 监听不中断。</summary>
    public TimeSpan PunchWaitTimeout { get; init; } = TimeSpan.FromDays(1);
    public LanTrustStore? LanTrustStore { get; init; }
    public LanPeerCache? LanPeerCache { get; init; }
    public string? LanIdentityPath { get; init; }
    public Action<HostRuntimeInfo>? StatusChanged { get; init; }
    /// <summary>被控端程序版本（写入 hello/bye 可选字段）。</summary>
    public string? AppVersion { get; init; }
}

/// <summary>
/// 被控端 Host 核心：设备凭证注册/心跳（Punch）、LAN 发现监听与中继/直连会话接受、
/// 准入策略（Off/Ask/Allow，不静默后台）、会话模块整合与本机状态快照。
/// </summary>
public sealed class HostAgent : IAsyncDisposable
{
    /// <summary>Ask 策略本机确认预算（10 秒），与 ARQ 握手 5 秒、首帧 15 秒相互独立。</summary>
    public static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromSeconds(10);

    private readonly HostAgentOptions _options;
    private readonly ServerEndpoints _endpoints;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly LanTrustStore _trust;
    private readonly LanPeerCache _cache;
    private HostConfig _config;
    private string? _ownerUsername;
    private string? _ownerDeviceId;
    private bool _listening;
    private HostSessionInfo? _currentSession;
    private CancellationTokenSource? _listenerCts;
    private CancellationTokenSource? _currentSessionCts;
    private HostSessionRunner? _currentRunner;
    private HostSessionRunResult? _lastSession;
    private string? _lastError;
    private string? _lastPath;
    private int _sessionsServed;
    private bool _clipboardAvailable;
    private bool _inputAvailable;
    private int _started;
    private int _disposed;
    private bool _updating;
    private bool _forcedUpdatePending;
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LocalDeviceEndpoint? _endpoint;
    private PresenceBeacon? _presenceBeacon;
    private string _endpointKey = string.Empty;

    public HostAgent(HostAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _config = options.Config.Clone();
        _endpoints = options.Endpoints ?? _config.BuildEndpoints();
        _log = options.Log;
        _trust = options.LanTrustStore ?? LanTrustStore.Shared;
        _cache = options.LanPeerCache ?? LanPeerCache.Shared;
        _inputAvailable = options.InputInjector?.IsAvailable == true;
    }

    public HostRuntimeInfo Status
    {
        get
        {
            lock (_gate)
            {
                return BuildStatusLocked();
            }
        }
    }

    /// <summary>强制待更新/更新中：拒绝新入站连接（errorCode=host_updating）。</summary>
    public bool IsUpdating
    {
        get
        {
            lock (_gate)
            {
                return _updating || _forcedUpdatePending;
            }
        }
    }

    /// <summary>强制待更新（协调器检测到强制更新未完成）：持续拒绝新入站，直到更新完成或重启。</summary>
    public void SetForcedUpdatePending(bool pending)
    {
        lock (_gate)
        {
            _forcedUpdatePending = pending;
        }
    }

    /// <summary>Host 监听真正就绪信号（用于新版本健康确认，不使用固定延时）。</summary>
    public Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        if (Status.Listening)
        {
            return Task.CompletedTask;
        }
        return _readyTcs.Task.WaitAsync(ct);
    }

    public HostConfig CurrentConfig
    {
        get
        {
            lock (_gate)
            {
                return _config.Clone();
            }
        }
    }

    /// <summary>更新配置（策略/文件根/剪贴板等）；设备身份变更或切到 Off 会中断当前监听/会话。</summary>
    public void ReloadConfig(HostConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        HostConfig old;
        bool identityChanged;
        bool lanChanged;
        bool turnedOff;
        lock (_gate)
        {
            old = _config;
            identityChanged = old.DeviceId != config.DeviceId || old.DeviceSecret != config.DeviceSecret;
            lanChanged = old.LanMode != config.LanMode
                || old.LanAdmissionPolicy != config.LanAdmissionPolicy
                || old.LanBindAddress != config.LanBindAddress
                || old.LanPort != config.LanPort
                || old.LanIncludeLoopbackInterfaces != config.LanIncludeLoopbackInterfaces
                || !(old.LanExtraDiscovery ?? new List<string>()).SequenceEqual(config.LanExtraDiscovery ?? new List<string>());
            turnedOff = config.AccessPolicyValue == HostAccessPolicy.Off;
            _config = config.Clone();
            if (identityChanged)
            {
                _ownerUsername = null;
                _ownerDeviceId = null;
            }
        }
        if (identityChanged || turnedOff)
        {
            CancelListener();
            DisconnectCurrentSession();
        }
        else if (lanChanged)
        {
            // 服务模式热更新：LAN 开关/准入/端口/地址变化时重启监听并重建端点（无需重启进程）。
            _log?.Invoke($"[host] LAN 配置变化（mode={config.LanMode} policy={config.LanAdmissionPolicy} port={config.LanPort}），重启监听并重建 LAN 端点");
            DiagnosticLog.Write("host", "lan_rebuild_requested", null, null,
                ("device", DiagnosticMask.DeviceId(config.DeviceId)),
                ("reason", "config_changed"),
                ("lan_mode", config.LanMode),
                ("lan_admission_policy", config.LanAdmissionPolicy),
                ("lan_port", config.LanPort));
            CancelListener();
        }
        PublishStatus();
    }

    public void RestartListener()
    {
        CancelListener();
    }

    public void DisconnectCurrentSession()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _currentSessionCts;
        }
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("HostAgent 已在运行");
        }
        // 软件编码/抓屏可能长时间占用 CPU 线程；提高线程池下限，避免 ARQ/文件/剪贴板等异步任务饥饿。
        int minWorkerThreads = Math.Max(16, Environment.ProcessorCount * 4);
        ThreadPool.SetMinThreads(minWorkerThreads, minWorkerThreads);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        CancellationToken token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                HostConfig cfg = CurrentConfig;
                if (cfg.AccessPolicyValue == HostAccessPolicy.Off ||
                    string.IsNullOrEmpty(cfg.DeviceId) || string.IsNullOrEmpty(cfg.DeviceSecret))
                {
                    await ReleaseEndpointAsync().ConfigureAwait(false);
                    lock (_gate)
                    {
                        _listening = false;
                        _currentSession = null;
                    }
                    PublishStatus();
                    try
                    {
                        await Task.Delay(400, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                await EnsureOwnerAsync(cfg, token).ConfigureAwait(false);

                LanDirectOptions? lanOptions = BuildLanOptions(cfg);
                LocalDeviceEndpoint endpoint;
                try
                {
                    endpoint = await EnsureEndpointAsync(cfg, lanOptions).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 创建设备常驻端点失败: {ex.GetType().Name}: {ex.Message}");
                    DiagnosticLog.Write("host", "host_endpoint_failed", null, DiagnosticCodes.FromException(ex),
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)));
                    lock (_gate)
                    {
                        _lastError = ex.Message;
                    }
                    await DelayAsync(_options.AcceptRetryDelay, token).ConfigureAwait(false);
                    continue;
                }

                using var listenerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (_gate)
                {
                    _listenerCts = listenerCts;
                    _listening = true;
                    _lastError = null;
                    _currentSession = null;
                }
                PublishStatus();
                _readyTcs.TrySetResult();
                _log?.Invoke($"[host] 开始监听（常驻端点单 socket）：设备={cfg.DeviceId} 策略={HostPolicyNames.ToWire(cfg.AccessPolicyValue)} LAN={cfg.LanMode} 服务端={_endpoints.PunchHost}:{_endpoints.PunchPort} local={endpoint.LocalEndPoint} registered={endpoint.IsRegistered}");
                LanEffectiveState lanState = LanNetworkProfile.Resolve(cfg.LanMode, LanAdmissionPolicyNames.Parse(cfg.LanAdmissionPolicy), LanNetworkProfile.Detect(forceRefresh: true));
                IReadOnlyList<string> lanConflicts = endpoint.Transport.FindSameSubnetConflicts();
                DiagnosticLog.Write("host", "host_listen_start", null, null,
                    ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                    ("policy", HostPolicyNames.ToWire(cfg.AccessPolicyValue)),
                    ("lan_mode", cfg.LanMode),
                    ("lan_admission_policy", cfg.LanAdmissionPolicy),
                    ("lan_enabled", lanOptions is not null && endpoint.Transport.LanEnabled),
                    ("lan_effective_enabled", lanState.Enabled),
                    ("lan_status", lanState.StatusText),
                    ("lan_port", lanOptions?.Port ?? 0),
                    ("local_endpoint", endpoint.LocalEndPoint.ToString()),
                    ("registered", endpoint.IsRegistered),
                    ("network_profile", lanState.Profile.ToString()),
                    ("subnet_conflicts", string.Join(";", lanConflicts)),
                    ("punch", $"{_endpoints.PunchHost}:{_endpoints.PunchPort}"),
                    ("relay", $"{_endpoints.RelayHost}:{_endpoints.RelayPort}"));
                if (lanConflicts.Count > 0)
                {
                    _log?.Invoke($"[host] 检测到同网段多网卡（{string.Join("；", lanConflicts)}），LAN 发现将按活动接口发送定向广播/组播");
                    DiagnosticLog.Write("host", "lan_subnet_conflict", null, DiagnosticCodes.LanSubnetConflict,
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("conflicts", string.Join(";", lanConflicts)),
                        ("note", "同网段多网卡时广播可能只从主接口发出"));
                }
                using var lanWatchCts = CancellationTokenSource.CreateLinkedTokenSource(listenerCts.Token);
                Task lanWatchTask = WatchLanProfileAsync(cfg.DeviceId, lanState.Profile, lanWatchCts.Token);

                ArqConnection? conn = null;
                IVideoCapture? capture = null;
                IVideoEncoder? encoder = null;
                IHostDisplayController? display = null;
                IDisposable? ownedInjector = null;
                IHostDesktopSession? desktopSession = null;
                IHostDesktopMediaProvider? desktopMedia = _options.DesktopMedia;
                try
                {
                    string? pathFromLog = null;
                    Action<string> log = msg =>
                    {
                        if (msg.Contains("LAN 直连成功", StringComparison.Ordinal))
                        {
                            pathFromLog = "lan";
                        }
                        else if (msg.Contains("打洞成功", StringComparison.Ordinal))
                        {
                            pathFromLog = "direct";
                        }
                        else if (msg.Contains("中继", StringComparison.Ordinal))
                        {
                            pathFromLog = "relay";
                        }
                        _log?.Invoke(msg);
                    };

                    await using var negotiator = new ConnectionNegotiator(_endpoints, new TransportOptions(), log, lanOptions, relayTransportPreference: cfg.ResolveRelayTransportPreference(), relayEnabled: cfg.AllowRelay);
                    conn = await negotiator.AcceptOnEndpointAsync(endpoint, cfg.DeviceId, cfg.DeviceSecret, listenerCts.Token, _options.PunchWaitTimeout).ConfigureAwait(false);
                    string path = negotiator.LastPath ?? pathFromLog ?? "unknown";
                    var info = new HostSessionInfo
                    {
                        ControllerDeviceId = negotiator.LastControllerDeviceId ?? string.Empty,
                        PeerEndPoint = negotiator.LastPeerEndPoint?.ToString(),
                        Path = path,
                        AuthMode = negotiator.LastAuthMode ?? string.Empty,
                        SameAccount = negotiator.LastSameOwner ?? false,
                        StartedAt = DateTimeOffset.UtcNow,
                    };
                    lock (_gate)
                    {
                        _listening = false;
                        _lastPath = path;
                        _currentSession = info;
                    }
                    PublishStatus();
                    _log?.Invoke($"[host] 收到入站连接：路径={path} 认证={info.AuthMode} 同账号={info.SameAccount} 控制端={(string.IsNullOrEmpty(info.ControllerDeviceId) ? "未知(WAN)" : info.ControllerDeviceId)} 对端={info.PeerEndPoint ?? "未知"}");
                    string hostSession = $"0x{conn.SessionId:X8}";
                    DiagnosticLog.Write("host", "host_incoming", hostSession, null,
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("path", path),
                        ("auth_mode", info.AuthMode),
                        ("same_account", info.SameAccount),
                        ("controller_device", string.IsNullOrEmpty(info.ControllerDeviceId) ? "-" : DiagnosticMask.DeviceId(info.ControllerDeviceId)),
                        ("peer_endpoint", info.PeerEndPoint ?? "-"),
                        ("arq_session", hostSession));

                    if (IsUpdating)
                    {
                        _log?.Invoke("[host] 正在更新/强制待更新：拒绝新入站连接（host_updating）");
                        await SendErrorAsync(conn, "被控端正在更新，请稍后重连", "host_updating", retryable: true, updating: true, retryAfterMs: 5000).ConfigureAwait(false);
                        await conn.DisposeAsync().ConfigureAwait(false);
                        conn = null;
                        lock (_gate)
                        {
                            _currentSession = null;
                        }
                        PublishStatus();
                        continue;
                    }
                    HostConfig sessionCfg = CurrentConfig;
                    ApprovalDecision approval = await ApproveAsync(sessionCfg, info, listenerCts.Token).ConfigureAwait(false);
                    if (!approval.Approved)
                    {
                        _log?.Invoke($"[host] 已拒绝入站会话（策略 Off/Ask 拒绝或确认超时）{approval.Message ?? ""}");
                        await SendErrorAsync(conn, approval.Message ?? "被控端拒绝连接", approval.ErrorCode, approval.Retryable).ConfigureAwait(false);
                        await conn.DisposeAsync().ConfigureAwait(false);
                        conn = null;
                        lock (_gate)
                        {
                            _currentSession = null;
                        }
                        PublishStatus();
                        continue;
                    }

                    IHostMediaFactory? media = _options.Media;
                    IHostClipboardBridge? clipboardBridge;
                    IInputInjector injector;
                    if (desktopMedia is not null)
                    {
                        desktopSession = await desktopMedia.OpenSessionAsync(listenerCts.Token).ConfigureAwait(false);
                        clipboardBridge = desktopSession.ClipboardBridge;
                        injector = _options.InputInjector ?? desktopSession.InputInjector ?? new UnavailableInputInjector("助手未提供桌面输入代理");
                        display = sessionCfg.DisplayControlEnabled ? desktopSession.DisplayControl : null;
                        _log?.Invoke($"[host] 服务模式桌面媒体：状态={desktopSession.State.WireState} 抓屏={desktopSession.State.CaptureSource} 输入={injector.Name} 可用={injector.IsAvailable}");
                    }
                    else
                    {
                        media = _options.Media
                            ?? throw new InvalidOperationException("未配置媒体工厂（Windows 需 WindowsHostMediaFactory）或服务桌面媒体提供者");
                        capture = media.CreateCapture(BuildPipeline(sessionCfg, 0, 0), out string? captureFallback);
                        _log?.Invoke($"[host] 抓屏源: {capture.Name} 格式={capture.Format}" + (captureFallback is null ? string.Empty : $"（DXGI 回退原因: {captureFallback}）"));
                        encoder = media.CreateEncoder(BuildPipeline(sessionCfg, capture.Format.Width, capture.Format.Height), capture, _log);
                        _log?.Invoke($"[host] 编码器: {encoder.Name} 硬件={encoder.IsHardware} 回退={encoder.FallbackReason ?? "无"}");
                        display = sessionCfg.DisplayControlEnabled ? media.CreateDisplayController(capture) : null;
                        clipboardBridge = media.CreateClipboardBridge();
                        IInputInjector? createdInjector = _options.InputInjector is null ? media.CreateInputInjector() : null;
                        ownedInjector = createdInjector;
                        injector = _options.InputInjector ?? createdInjector ?? new UnavailableInputInjector();
                        _log?.Invoke($"[host] 输入注入: {injector.Name} 可用={injector.IsAvailable} 原因={injector.UnavailableReason ?? "无"}");
                    }
                    lock (_gate)
                    {
                        _clipboardAvailable = clipboardBridge is not null;
                        _inputAvailable = injector.IsAvailable;
                    }

                    if (desktopMedia is not null)
                    {
                        bool clipboardActive = clipboardBridge is not null && sessionCfg.ClipboardModeValue != HostClipboardMode.Off;
                        desktopMedia.SetSessionActive(true, sessionCfg.InputInjectionEnabled && injector.IsAvailable, clipboardActive);
                    }
                    HostSessionOptions sessionOptions = BuildSessionOptions(sessionCfg, info, capture, encoder, display, clipboardBridge, injector, media, desktopMedia, desktopSession);
                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    lock (_gate)
                    {
                        _currentSessionCts = sessionCts;
                    }
                    PublishStatus();
                    await using var runner = new HostSessionRunner(conn, sessionOptions);
                    lock (_gate)
                    {
                        _currentRunner = runner;
                    }
                    HostSessionRunResult result = await runner.RunAsync(sessionCts.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _lastSession = result;
                        _sessionsServed++;
                        _lastError = null;
                    }
                    _log?.Invoke($"[host] 会话结束：采集={result.Video.FramesCaptured} 编码={result.Video.FramesEncoded} 关键帧={result.Video.KeyFrames} fps={result.Video.Fps:F1} 码率={result.Video.BitrateMbps:F2}Mbps 输入收到={result.InputEventsReceived} 输入注入={result.InputEventsInjected}");
                    string? sessionId = conn is not null ? $"0x{conn.SessionId:X8}" : null;
                    DiagnosticLog.Write("host", "host_session_end", sessionId, null,
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("path", path),
                        ("frames_captured", result.Video.FramesCaptured),
                        ("frames_encoded", result.Video.FramesEncoded),
                        ("key_frames", result.Video.KeyFrames),
                        ("fps", result.Video.Fps),
                        ("bitrate_mbps", result.Video.BitrateMbps),
                        ("input_received", result.InputEventsReceived),
                        ("input_injected", result.InputEventsInjected));
                }
                catch (OperationCanceledException) when (listenerCts.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    _log?.Invoke("[host] 监听/会话已被配置变更或断开请求中止");
                    DiagnosticLog.Write("host", "host_listener_stopped", null, null, ("reason", "cancelled_by_config_or_disconnect"));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (TimeoutException ex)
                {
                    _log?.Invoke($"[host] 等待入站连接超时，重新注册: {ex.Message}");
                    DiagnosticLog.Write("host", "host_error", null, DiagnosticCodes.FromException(ex),
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)));
                    lock (_gate)
                    {
                        _lastError = ex.Message;
                    }
                }
                catch (PunchException ex)
                {
                    _log?.Invoke($"[host] 打洞注册/等待失败: {ex.Message}");
                    DiagnosticLog.Write("host", "host_error", null, DiagnosticCodes.FromException(ex),
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)),
                        ("server_error", DiagnosticMask.SafeText(ex.ServerError)));
                    lock (_gate)
                    {
                        _lastError = ex.Message;
                    }
                    await DelayAsync(_options.AcceptRetryDelay, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 监听/会话异常: {ex.GetType().Name}: {ex.Message}");
                    DiagnosticLog.Write("host", "host_error", null, DiagnosticCodes.FromException(ex),
                        ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                        ("error_type", ex.GetType().Name),
                        ("message", DiagnosticMask.SafeText(ex.Message)));
                    lock (_gate)
                    {
                        _lastError = ex.Message;
                    }
                    await DelayAsync(_options.AcceptRetryDelay, token).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        lanWatchCts.Cancel();
                    }
                    catch
                    {
                    }
                    try
                    {
                        await lanWatchTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                    lock (_gate)
                    {
                        _listening = false;
                        _currentSession = null;
                        _currentSessionCts = null;
                        _currentRunner = null;
                        _listenerCts = null;
                    }
                    if (conn is not null)
                    {
                        try
                        {
                            await conn.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    if (encoder is not null)
                    {
                        try
                        {
                            await encoder.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    if (capture is not null)
                    {
                        try
                        {
                            await capture.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    if (display is not null)
                    {
                        try
                        {
                            await display.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    if (ownedInjector is not null)
                    {
                        try
                        {
                            ownedInjector.Dispose();
                        }
                        catch
                        {
                        }
                        ownedInjector = null;
                    }
                    if (desktopMedia is not null)
                    {
                        desktopMedia.SetSessionActive(false, false, false);
                    }
                    if (desktopSession is not null)
                    {
                        try
                        {
                            await desktopSession.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                        desktopSession = null;
                    }
                    PublishStatus();
                }
            }
        }
        finally
        {
            try
            {
                await ReleaseEndpointAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            lock (_gate)
            {
                _listening = false;
                _currentSession = null;
                _listenerCts = null;
                _currentSessionCts = null;
                _currentRunner = null;
            }
            PublishStatus();
        }
    }

    /// <summary>
    /// 被控端即将更新：若存在活动会话，经信道 0 发送 session.updating + bye(reason=updating) 通知控制端，
    /// 随后断开当前会话以便替换单文件 exe 并重启监听。
    /// </summary>
    public async Task PrepareForUpdateAsync(TimeSpan? retryAfter = null, CancellationToken ct = default)
    {
        HostSessionRunner? runner;
        lock (_gate)
        {
            _updating = true;
            runner = _currentRunner;
        }
        if (runner is not null)
        {
            try
            {
                _log?.Invoke($"[host] 即将更新，通知控制端并结束当前会话 retryAfterMs={(int)(retryAfter ?? TimeSpan.FromSeconds(3)).TotalMilliseconds}");
                await runner.NotifyUpdatingAsync(retryAfter ?? TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                try
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 通知控制端更新状态失败: {ex.Message}");
            }
        }
        DisconnectCurrentSession();
    }

    /// <summary>被控端更新前暂停当前会话（session.pause → session.paused），保持 ARQ/信道 0 存活。</summary>
    public async Task<bool> PauseForUpdateAsync(TimeSpan grace, CancellationToken ct = default)
    {
        HostSessionRunner? runner;
        lock (_gate)
        {
            _updating = true;
            runner = _currentRunner;
        }
        if (runner is null)
        {
            return false;
        }
        try
        {
            _log?.Invoke("[host] 更新前暂停当前入站会话（session.pause）");
            return await runner.PauseForUpdateAsync(grace, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 更新前暂停会话失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>被控端更新下载阶段广播 session.updating（downloading + progress / applying）。</summary>
    public async Task BroadcastUpdatingAsync(
        string state,
        int? progress,
        string? version,
        TimeSpan? retryAfter = null,
        CancellationToken ct = default)
    {
        HostSessionRunner? runner;
        lock (_gate)
        {
            runner = _currentRunner;
        }
        if (runner is null)
        {
            return;
        }
        try
        {
            int? retryMs = retryAfter is { } r ? (int)Math.Clamp(r.TotalMilliseconds, 500, 600000) : null;
            await runner.SendUpdatingAsync(state, progress, version ?? _options.AppVersion, retryMs, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 广播更新状态失败: {ex.Message}");
        }
    }

    /// <summary>被控端更新失败/取消：发送 session.resume 恢复当前会话。</summary>
    public async Task ResumeAfterUpdateCanceledAsync(CancellationToken ct = default)
    {
        HostSessionRunner? runner;
        lock (_gate)
        {
            _updating = false;
            runner = _currentRunner;
        }
        if (runner is null)
        {
            return;
        }
        try
        {
            _log?.Invoke("[host] 更新取消/失败，恢复当前会话（session.resume）");
            await runner.ResumeForUpdateAsync("update_failed", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 恢复会话失败: {ex.Message}");
        }
    }

    /// <summary>辅助替换进程已启动：发送 bye(updating) 告别并断开当前会话，随后由 App 退出以替换 exe。</summary>
    public async Task FinalizeForUpdateAsync(TimeSpan retryAfter, CancellationToken ct = default)
    {
        HostSessionRunner? runner;
        lock (_gate)
        {
            runner = _currentRunner;
        }
        if (runner is not null)
        {
            try
            {
                _log?.Invoke("[host] 更新即将切换版本：发送 bye(updating) 并结束当前会话");
                await runner.SendByeUpdatingAsync(retryAfter, ct).ConfigureAwait(false);
                try
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 发送 bye(updating) 失败: {ex.Message}");
            }
        }
        DisconnectCurrentSession();
    }

    /// <summary>监测网络位置（公用/专用）变化：变化时取消当前监听，循环内按新网络位置重建 LAN 端点（无需重启进程）。</summary>
    private async Task WatchLanProfileAsync(string deviceId, LanNetworkProfileKind initialProfile, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(3000, ct).ConfigureAwait(false);
                LanNetworkProfileKind current = LanNetworkProfile.Detect(forceRefresh: true);
                if (current == initialProfile)
                {
                    continue;
                }
                HostConfig cfg = CurrentConfig;
                LanEffectiveState state = LanNetworkProfile.Resolve(cfg.LanMode, LanAdmissionPolicyNames.Parse(cfg.LanAdmissionPolicy), current);
                _log?.Invoke($"[host] 网络位置变化 {initialProfile} -> {current}：{state.StatusText}，无需重启，正在重建 LAN 端点");
                DiagnosticLog.Write("host", "lan_profile_changed", null, null,
                    ("device", DiagnosticMask.DeviceId(deviceId)),
                    ("from_profile", initialProfile.ToString()),
                    ("to_profile", current.ToString()),
                    ("lan_mode", cfg.LanMode),
                    ("lan_effective_enabled", state.Enabled),
                    ("lan_status", state.StatusText));
                CancelListener();
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<LocalDeviceEndpoint> EnsureEndpointAsync(HostConfig cfg, LanDirectOptions? lanOptions)
    {
        string key = BuildEndpointKey(cfg, lanOptions);
        if (_endpoint is not null && string.Equals(_endpointKey, key, StringComparison.Ordinal))
        {
            _endpoint.MergeLanOptions(lanOptions);
            return _endpoint;
        }
        await ReleaseEndpointAsync().ConfigureAwait(false);
        LocalDeviceEndpoint endpoint = LocalDeviceEndpointRegistry.Acquire(cfg.DeviceId, cfg.DeviceSecret, _endpoints, lanOptions, _log);
        var beacon = new PresenceBeacon(_endpoints, cfg.DeviceId, _log);
        beacon.Start();
        _endpoint = endpoint;
        _presenceBeacon = beacon;
        _endpointKey = key;
        return endpoint;
    }

    private async Task ReleaseEndpointAsync()
    {
        PresenceBeacon? beacon = _presenceBeacon;
        _presenceBeacon = null;
        if (beacon is not null)
        {
            try
            {
                await beacon.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
        LocalDeviceEndpoint? endpoint = _endpoint;
        _endpoint = null;
        _endpointKey = string.Empty;
        if (endpoint is not null)
        {
            LocalDeviceEndpointRegistry.Release(endpoint, _log);
        }
    }

    private string BuildEndpointKey(HostConfig cfg, LanDirectOptions? lan)
    {
        string lanKey = lan is null
            ? "lan:off"
            : $"lan:{lan.BindAddress}:{lan.Port}:{lan.AdmissionPolicy}:{lan.IncludeLoopbackInterfaces}:{string.Join(',', lan.ExtraDiscoveryEndpoints)}";
        return $"{cfg.DeviceId}|{cfg.DeviceSecret}|{cfg.AuthHost}:{cfg.AuthPort}|{cfg.PunchHost}:{cfg.PunchPort}|{cfg.RelayHost}:{cfg.RelayPort}|{lanKey}";
    }

    private HostSessionOptions BuildSessionOptions(
        HostConfig cfg,
        HostSessionInfo info,
        IVideoCapture? capture,
        IVideoEncoder? encoder,
        IHostDisplayController? display,
        IHostClipboardBridge? clipboardBridge,
        IInputInjector injector,
        IHostMediaFactory? media,
        IHostDesktopMediaProvider? desktopMedia,
        IHostDesktopSession? desktopSession)
    {
        HostClipboardMode mode = cfg.ClipboardModeValue;
        ClipboardHostPolicy clipboardPolicy = mode switch
        {
            HostClipboardMode.Off => ClipboardHostPolicy.Off,
            HostClipboardMode.Ask => ClipboardHostPolicy.Ask,
            HostClipboardMode.Allow => ClipboardHostPolicy.Allow,
            _ => info.SameAccount ? ClipboardHostPolicy.Allow : ClipboardHostPolicy.Ask,
        };

        string fileRoot = cfg.ResolveFileRoot(_options.ConfigStore.DirectoryPath);
        if (cfg.FileTransferEnabled)
        {
            try
            {
                Directory.CreateDirectory(fileRoot);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host] 创建文件传输根目录失败（{fileRoot}）: {ex.Message}");
            }
        }

        var fileOptions = new FileTransferHostOptions
        {
            Enabled = cfg.FileTransferEnabled,
            RootDirectory = fileRoot,
            AllowUpload = cfg.FileTransferAllowUpload,
            AllowDownload = cfg.FileTransferAllowDownload,
            AllowMkdir = cfg.FileTransferAllowMkdir,
        };
        var portOptions = new PortMappingHostOptions
        {
            AllowNonLoopbackTargets = cfg.PortMappingAllowNonLoopbackTargets,
            AllowedTargetHosts = HostProvisioner.ParseHostList(cfg.PortMappingAllowedHosts),
        };
        HostShellMode shellMode = cfg.ShellModeValue;
        ShellPolicy shellPolicy = shellMode switch
        {
            HostShellMode.Off => ShellPolicy.Off,
            HostShellMode.Ask => ShellPolicy.Ask,
            HostShellMode.Allow => ShellPolicy.Allow,
            _ => info.SameAccount ? ShellPolicy.Allow : ShellPolicy.Ask,
        };
        var shellOptions = new ShellHostOptions
        {
            Enabled = shellPolicy != ShellPolicy.Off,
            Policy = shellPolicy,
            ShellKind = cfg.ShellKind,
            Approval = _options.ShellApprovalCallback,
        };

        return new HostSessionOptions
        {
            HostDeviceId = cfg.DeviceId,
            Capture = capture,
            Encoder = encoder,
            EncoderFactory = capture is not null && media is not null
                ? format => media.CreateEncoder(BuildPipeline(cfg, format.Width, format.Height), capture, _log)
                : null,
            DesktopMedia = desktopMedia,
            DesktopSession = desktopSession,
            Pipeline = BuildPipeline(cfg, 0, 0),
            DisplayControl = display,
            RestoreScaleOnExit = cfg.RestoreDisplayScaling,
            SameAccount = info.SameAccount,
            ControllerDeviceId = string.IsNullOrEmpty(info.ControllerDeviceId) ? null : info.ControllerDeviceId,
            ControllerName = info.ControllerName,
            Path = info.Path,
            AuthMode = info.AuthMode,
            Clipboard = new ClipboardSessionOptions
            {
                Policy = clipboardPolicy,
                SameAccount = info.SameAccount,
                AllowSensitiveAutoSend = cfg.ClipboardAllowSensitive,
            },
            ClipboardApproval = _options.ClipboardApprovalCallback,
            ClipboardBridge = clipboardBridge,
            FileTransfer = fileOptions,
            PortMapping = portOptions,
            Shell = shellOptions,
            InputInjector = injector,
            Input = new InputHostOptions
            {
                Enabled = cfg.InputInjectionEnabled,
                MaxEventsPerSecond = 4000,
            },
            AudioCaptureSource = cfg.AudioCaptureEnabled ? media?.CreateAudioCaptureSource() : null,
            AudioControl = cfg.AllowHostMute ? media?.CreateAudioControl() : null,
            RestoreAudioOnExit = cfg.RestoreHostAudioOnExit,
            InputLock = cfg.AllowInputLock && media?.CreateInputLockPrimitive() is { } inputLockPrimitive
                ? new P2PRemote.Session.Audio.HostInputLockController(inputLockPrimitive, _log)
                : null,
            PrivacyScreen = cfg.AllowPrivacyScreen
                ? new P2PRemote.Session.Audio.ConfiguredPrivacyScreen(media?.CreatePrivacyScreen(), cfg.PrivacyScreenMode)
                : null,
            Log = _log,
            AppVersion = _options.AppVersion,
        };
    }

    private static VideoPipelineOptions BuildPipeline(HostConfig cfg, int width, int height)
    {
        int fps = Math.Clamp(cfg.Fps <= 0 ? 60 : cfg.Fps, 1, 240);
        return new VideoPipelineOptions
        {
            Width = width > 0 ? width : 1920,
            Height = height > 0 ? height : 1080,
            FrameRate = fps,
            BitRate = cfg.BitRate <= 0 ? 20_000_000 : cfg.BitRate,
            KeyFrameInterval = Math.Max(1, fps * 2),
            PreferHardwareEncode = true,
            PreferHardwareDecode = true,
        };
    }

    private LanDirectOptions? BuildLanOptions(HostConfig cfg)
    {
        bool enabled = cfg.LanMode switch
        {
            "on" => true,
            "off" => false,
            _ => LanNetworkProfile.IsLanEnabledByDefault(LanNetworkProfile.Detect()),
        };
        if (!enabled)
        {
            return null;
        }
        LanAdmissionPolicy policy = LanAdmissionPolicyNames.Parse(cfg.LanAdmissionPolicy);
        if (policy == LanAdmissionPolicy.Off)
        {
            return null;
        }
        IPAddress bind = IPAddress.TryParse(cfg.LanBindAddress, out IPAddress? parsed) ? parsed : IPAddress.Any;
        LanIdentity identity = LanIdentity.LoadOrCreate(_options.LanIdentityPath ?? _options.ConfigStore.LanIdentityPath, cfg.DeviceId);
        IReadOnlyList<IPEndPoint> extra = HostProvisioner.ParseEndpoints(cfg.LanExtraDiscovery);
        var verifier = new AuthLanAdmissionVerifier(
            _endpoints,
            cfg.DeviceId,
            _ownerUsername ?? (string.IsNullOrEmpty(cfg.Username) ? null : cfg.Username),
            cfg.DeviceSecret);
        return new LanDirectOptions
        {
            Enabled = true,
            BindAddress = bind,
            Port = cfg.LanPort,
            AdmissionPolicy = policy,
            Identity = identity,
            TrustStore = _trust,
            Cache = _cache,
            Verifier = verifier,
            AccountToken = string.IsNullOrWhiteSpace(cfg.AccountToken) ? null : cfg.AccountToken.Trim(),
            DeviceName = cfg.DeviceName,
            ExtraDiscoveryEndpoints = extra,
            IncludeLoopbackInterfaces = cfg.LanIncludeLoopbackInterfaces,
            ReuseAddress = true,
            MulticastLoopback = true,
        };
    }

    private async Task EnsureOwnerAsync(HostConfig cfg, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_ownerUsername) && _ownerDeviceId == cfg.DeviceId)
        {
            return;
        }
        try
        {
            await using var auth = new AuthClient(_endpoints);
            DeviceVerifyResult verify = await auth.VerifyDeviceAsync(cfg.DeviceId, cfg.DeviceSecret, ct).ConfigureAwait(false);
            if (verify.Ok && !string.IsNullOrEmpty(verify.Owner))
            {
                _ownerUsername = verify.Owner;
                _ownerDeviceId = cfg.DeviceId;
                _log?.Invoke($"[host] 设备凭证校验通过，所属账号={verify.Owner}");
                DiagnosticLog.Write("host", "host_owner_verified", null, null,
                    ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                    ("account", DiagnosticMask.Account(verify.Owner)));
            }
            else
            {
                _log?.Invoke($"[host] 设备凭证校验未通过（继续使用缓存账号信息）: {verify.Error}");
                DiagnosticLog.Write("host", "host_owner_verify_failed", null, DiagnosticCodes.AuthInvalidCredentials,
                    ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                    ("error", DiagnosticMask.SafeText(verify.Error)));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 设备凭证校验异常（不阻断打洞注册）: {ex.Message}");
            DiagnosticLog.Write("host", "host_owner_verify_failed", null, DiagnosticCodes.FromException(ex),
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("error_type", ex.GetType().Name),
                ("message", DiagnosticMask.SafeText(ex.Message)));
        }
    }

    private sealed record ApprovalDecision(bool Approved, string? ErrorCode = null, string? Message = null, bool Retryable = false);

    private async Task<ApprovalDecision> ApproveAsync(HostConfig cfg, HostSessionInfo info, CancellationToken ct)
    {
        HostAccessPolicy policy = cfg.AccessPolicyValue;
        if (policy == HostAccessPolicy.Allow)
        {
            DiagnosticLog.Write("host", "host_approval", null, null,
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", true),
                ("reason", "policy_allow"));
            return new ApprovalDecision(true);
        }
        if (policy == HostAccessPolicy.Off)
        {
            DiagnosticLog.Write("host", "host_approval", null, null,
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", false),
                ("reason", "policy_off"));
            return new ApprovalDecision(false, "policy_off", "被控端不接受连接（策略 Off）");
        }
        Func<HostApprovalRequest, CancellationToken, Task<bool>>? callback = _options.ApprovalCallback;
        if (callback is null)
        {
            _log?.Invoke("[host] Ask 策略需要本机确认，但当前无确认界面，已拒绝（不静默后台接受）");
            DiagnosticLog.Write("host", "host_approval", null, null,
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", false),
                ("reason", "no_callback"));
            return new ApprovalDecision(false, "approval_unavailable", "被控端当前无人确认（Ask 策略），已拒绝连接（无人值守请使用 Allow 策略）", false);
        }
        string controller = string.IsNullOrEmpty(info.ControllerDeviceId) ? "未知（WAN）" : info.ControllerDeviceId;
        var request = new HostApprovalRequest
        {
            DeviceId = cfg.DeviceId,
            ControllerDeviceId = controller,
            PeerEndPoint = info.PeerEndPoint,
            Path = info.Path,
            AuthMode = info.AuthMode,
            SameAccount = info.SameAccount,
            Summary = $"来自 {controller} 的远程连接请求\n路径：{info.Path}    认证：{(info.SameAccount ? "同账号免密" : "跨账号已授权（设备码+密码票据）")}\n对端：{info.PeerEndPoint ?? "未知"}",
        };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.ApprovalTimeout);
        try
        {
            bool approved = await callback(request, timeoutCts.Token).ConfigureAwait(false);
            _log?.Invoke(approved ? "[host] 本机用户已接受入站会话" : "[host] 本机用户已拒绝入站会话");
            DiagnosticLog.Write("host", "host_approval", null, null,
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", approved));
            return new ApprovalDecision(approved, approved ? null : "approval_denied", approved ? null : "被控端拒绝连接");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log?.Invoke("[host] 等待本机确认超时，已拒绝入站会话");
            DiagnosticLog.Write("host", "host_approval", null, "APPROVAL_TIMEOUT",
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", false),
                ("reason", "timeout"));
            return new ApprovalDecision(false, "approval_timeout", "被控端等待本机确认超时，已拒绝连接");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 本机确认回调异常，已拒绝入站会话: {ex.Message}");
            DiagnosticLog.Write("host", "host_approval", null, "APPROVAL_ERROR",
                ("device", DiagnosticMask.DeviceId(cfg.DeviceId)),
                ("path", info.Path),
                ("approved", false),
                ("message", DiagnosticMask.SafeText(ex.Message)));
            return new ApprovalDecision(false, "approval_failed", "被控端本机确认异常，已拒绝连接");
        }
    }

    private static async Task SendErrorAsync(
        ArqConnection conn,
        string message,
        string? code = null,
        bool retryable = false,
        bool updating = false,
        int? retryAfterMs = null)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var control = new ControlChannel(conn);
            await control.SendAsync(new ControlMessage
            {
                Type = ControlMessageTypes.Error,
                Message = message,
                Code = code,
                ErrorCode = code,
                Retryable = retryable ? true : null,
                Updating = updating ? true : null,
                RetryAfterMs = retryAfterMs,
            }, cts.Token).ConfigureAwait(false);
            DiagnosticLog.Write("host", "host_error_sent", null, code,
                ("code", code),
                ("retryable", retryable),
                ("message", DiagnosticMask.SafeText(message)));
            await Task.Delay(200, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelListener()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _listenerCts;
        }
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
    }

    private HostRuntimeInfo BuildStatusLocked() => new()
    {
        DeviceId = _config.DeviceId,
        Username = _config.Username,
        ConnectionPassword = _config.ConnectionPassword,
        Policy = _config.AccessPolicyValue,
        Listening = _listening,
        CurrentSession = _currentSession,
        LastError = _lastError,
        LastSession = _lastSession,
        SessionsServed = _sessionsServed,
        LastPath = _lastPath,
        ClipboardAvailable = _clipboardAvailable,
        InputInjectionAvailable = _inputAvailable,
        Provisioned = !string.IsNullOrEmpty(_config.DeviceId) && !string.IsNullOrEmpty(_config.DeviceSecret),
    };

    private void PublishStatus()
    {
        Action<HostRuntimeInfo>? handler = _options.StatusChanged;
        if (handler is null)
        {
            return;
        }
        try
        {
            handler(Status);
        }
        catch
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        try
        {
            _lifetimeCts.Cancel();
        }
        catch
        {
        }
        DisconnectCurrentSession();
        CancelListener();
        _lifetimeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
