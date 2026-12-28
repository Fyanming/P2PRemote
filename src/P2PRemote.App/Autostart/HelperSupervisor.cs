using System.IO;
using System.Security.Cryptography;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 助手生命周期监督者 + IHostDesktopMediaProvider 实现：
/// 会话监控协调（同会话锁屏/注销不重启助手；控制台会话切换时停旧助手并在新会话重启）、
/// 令牌跨会话启动、管道握手/认证、心跳超时与退避重启、世代管理与状态快照。
/// 网络会话（ARQ）留在 HostAgent，本类不接触网络与设备密钥。
/// </summary>
internal sealed class HelperSupervisor : IHostDesktopMediaProvider, IAsyncDisposable
{
    private static readonly string[] ProviderCapabilities =
    {
        HostCapabilities.DesktopState,
        HostCapabilities.Sas,
        HostCapabilities.Dxgi,
        HostCapabilities.Gdi,
    };

    private readonly string _instanceHash;
    private readonly int _servicePid;
    private readonly string _exePath;
    private readonly string _appVersion;
    private readonly string _displayJournalPath;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Dictionary<ulong, TaskCompletionSource<HelperPipeFrame>> _pending = new();
    private readonly IpcInputInjector _input;
    private readonly CancellationTokenSource _cts = new();
    private volatile HostDesktopState _state = HostDesktopState.WaitingForLogin("service_starting");
    private HelperPipeServer? _pipeServer;
    private LaunchedHelper? _helper;
    private HelperPipeConnection? _connection;
    private IpcVideoSession? _currentVideo;
    private SessionMonitor? _monitor;
    private Task? _supervisorTask;
    private uint _generation;
    private uint _currentSession;
    private uint _helperPid;
    private ulong _requestSeq;
    private long _lastHeartbeatSentMs;
    private long _lastFailureMs;
    private long _lastActiveMs;
    private long _nextLaunchAllowedMs;
    private int _consecutiveFailures;
    private volatile bool _stopping;
    private bool _sessionActive;
    private bool _sessionInputEnabled;
    private bool _sessionClipboardEnabled;
    private string? _lastError;
    private int _disposed;

    public event Action<HostDesktopState>? DesktopStateChanged;

    internal event Action<HelperPipeFrame>? FrameReceived;

    public HelperSupervisor(
        string instanceHash,
        int servicePid,
        string exePath,
        string appVersion,
        string displayJournalPath,
        Action<string>? log = null)
    {
        _instanceHash = instanceHash;
        _servicePid = servicePid;
        _exePath = exePath;
        _appVersion = appVersion;
        _displayJournalPath = displayJournalPath;
        _log = log;
        _input = new IpcInputInjector(this);
    }

    public HostDesktopState CurrentState => _state;
    public string[] Capabilities => ProviderCapabilities;
    public IInputInjector InputInjector => _input;
    public bool HasConnection => _connection is { IsClosed: false };
    public bool IsDesktopActiveAndConnected => HasConnection && _state.IsActive && _state.InputAvailable;
    public uint CurrentGeneration => _generation;
    public uint CurrentHelperSession => _currentSession;
    public int CurrentHelperPid => (int)_helperPid;
    public string? LastErrorText => _lastError;
    public int ConsecutiveFailures => _consecutiveFailures;
    public long InputSent => _input.Sent;
    public long InputDropped => _input.Dropped;

    internal void Log(string message) => _log?.Invoke(message);

    public void Start(SessionMonitor monitor)
    {
        _monitor = monitor;
        monitor.ActiveConsoleSessionChanged += OnActiveConsoleSessionChanged;
        monitor.SessionEvent += OnSessionEvent;
        _supervisorTask = Task.Run(() => SupervisorLoopAsync(_cts.Token), CancellationToken.None);
    }

    private void OnActiveConsoleSessionChanged(uint sessionId)
    {
        _log?.Invoke($"[service][helper] 控制台会话切换为 {sessionId}，准备重启助手（网络会话不断）");
        _ = Task.Run(() => HandleActiveSessionChangedAsync(sessionId), CancellationToken.None);
    }

    private void OnSessionEvent(WtsSessionChangeKind kind, int sessionId)
    {
        // 同会话锁屏/解锁/登录/注销：只通知助手重新探测输入桌面（不重启助手）。
        if (kind is WtsSessionChangeKind.SessionLock or WtsSessionChangeKind.SessionUnlock
            or WtsSessionChangeKind.SessionLogon or WtsSessionChangeKind.SessionLogoff)
        {
            if (_connection is { IsClosed: false } conn && (sessionId == 0 || (uint)sessionId == _currentSession))
            {
                _log?.Invoke($"[service][helper] 会话事件 {kind}（session={sessionId}）→ 通知助手刷新输入桌面（不重启）");
                _ = conn.SendJsonAsync(HelperMessageType.SessionConfig, new SessionConfigPayload { DisplayRefresh = true })
                    .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private async Task SupervisorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_stopping)
                {
                    break;
                }
                HelperPipeConnection? conn = _connection;
                if (conn is not null)
                {
                    if (conn.IsClosed || (_helper?.HasExited ?? false))
                    {
                        await HandleConnectionLostAsync(conn, "helper_exited", ct).ConfigureAwait(false);
                        continue;
                    }
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _lastHeartbeatSentMs) >= 2000)
                    {
                        Interlocked.Exchange(ref _lastHeartbeatSentMs, now);
                        try
                        {
                            await conn.SendJsonAsync(HelperMessageType.Heartbeat, new HeartbeatPayload { TimestampMs = now }, 0,
                                HelperPipeFlags.None, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    if (conn.LastReceivedAgeMs > 6000)
                    {
                        await HandleConnectionLostAsync(conn, "heartbeat_timeout", ct).ConfigureAwait(false);
                        continue;
                    }
                }

                if (await _lifecycleGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (_stopping)
                        {
                            break;
                        }
                        uint active = SessionMonitor.QueryActiveConsoleSessionId();
                        if (active == 0)
                        {
                            if (_helper is not null || _connection is not null)
                            {
                                await StopHelperAsync("no_active_session", sendShutdown: true, ct).ConfigureAwait(false);
                            }
                            if (_state.Kind != HostDesktopStateKind.WaitingForLogin || _state.Reason != "no_active_console_session")
                            {
                                UpdateState(HostDesktopState.WaitingForLogin("no_active_console_session"));
                            }
                        }
                        else if (_helper is null || _connection is null || _currentSession != active)
                        {
                            if (Environment.TickCount64 >= _nextLaunchAllowedMs)
                            {
                                if (_helper is not null)
                                {
                                    UpdateState(HostDesktopState.Switching("session_changed", _generation));
                                    await StopHelperAsync("session_changed", sendShutdown: true, ct).ConfigureAwait(false);
                                }
                                else if (!_state.IsActive)
                                {
                                    UpdateState(HostDesktopState.Switching("helper_starting", _generation));
                                }
                                await TryLaunchHelperAsync(active, ct).ConfigureAwait(false);
                            }
                        }
                        else if (_state.IsActive && _consecutiveFailures > 0
                                 && Environment.TickCount64 - Interlocked.Read(ref _lastActiveMs) >= 60_000)
                        {
                            _consecutiveFailures = 0;
                        }
                    }
                    finally
                    {
                        _lifecycleGate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[service][helper] 监督循环异常: {ex.GetType().Name}: {ex.Message}");
            }
            try
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleActiveSessionChangedAsync(uint sessionId)
    {
        try
        {
            await _lifecycleGate.WaitAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_stopping)
            {
                return;
            }
            if (sessionId == 0)
            {
                if (_helper is not null || _connection is not null)
                {
                    UpdateState(HostDesktopState.Switching("session_changed", _generation));
                    await StopHelperAsync("no_active_session", sendShutdown: true, _cts.Token).ConfigureAwait(false);
                }
                UpdateState(HostDesktopState.WaitingForLogin("no_active_console_session"));
                return;
            }
            if (_helper is not null && _connection is not null && !_connection.IsClosed && _currentSession == sessionId)
            {
                return;
            }
            // 会话切换是主动切换，不累计崩溃退避。
            _consecutiveFailures = 0;
            _nextLaunchAllowedMs = 0;
            if (_helper is not null || _connection is not null)
            {
                UpdateState(HostDesktopState.Switching("session_changed", _generation));
                await StopHelperAsync("session_changed", sendShutdown: true, _cts.Token).ConfigureAwait(false);
            }
            else
            {
                UpdateState(HostDesktopState.Switching("helper_starting", _generation));
            }
            await TryLaunchHelperAsync(sessionId, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[service][helper] 切换会话助手失败: {ex.GetType().Name}: {ex.Message}");
            RecordFailure("session_switch_failed: " + ex.Message, _generation);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task HandleConnectionLostAsync(HelperPipeConnection connection, string reason, CancellationToken ct)
    {
        try
        {
            await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_stopping)
            {
                return;
            }
            if (!ReferenceEquals(_connection, connection) && !(_connection is null && _helper is null))
            {
                return;
            }
            if (_connection is null && _helper is null)
            {
                return;
            }
            _log?.Invoke($"[service][helper] 助手失联/退出（{reason}），进入退避重启");
            await StopHelperAsync(reason, sendShutdown: false, CancellationToken.None).ConfigureAwait(false);
            uint active = SessionMonitor.QueryActiveConsoleSessionId();
            if (active == 0)
            {
                UpdateState(HostDesktopState.WaitingForLogin("no_active_console_session"));
            }
            else
            {
                RecordFailure(reason, _generation);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void RecordFailure(string reason, uint generation)
    {
        long now = Environment.TickCount64;
        if (now - _lastFailureMs > 60_000)
        {
            _consecutiveFailures = 0;
        }
        _lastFailureMs = now;
        _consecutiveFailures++;
        int delayMs = _consecutiveFailures >= 5
            ? 30_000
            : _consecutiveFailures switch { 1 => 500, 2 => 1000, 3 => 2000, _ => 5000 };
        _nextLaunchAllowedMs = now + delayMs;
        _lastError = reason;
        _log?.Invoke($"[service][helper] 助手启动/运行失败（连续 {_consecutiveFailures} 次）：{reason}，{delayMs}ms 后重试");
        UpdateState(HostDesktopState.HelperUnavailable(reason, generation, delayMs));
    }

    private async Task<bool> TryLaunchHelperAsync(uint sessionId, CancellationToken ct)
    {
        if (_stopping || sessionId == 0)
        {
            return false;
        }
        uint generation = _generation + 1;
        if (generation == 0)
        {
            generation = 1;
        }
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string pipeName = HelperPipeNames.Helper(_instanceHash, generation);
        HelperPipeServer? server = null;
        LaunchedHelper? launched = null;
        try
        {
            if (_pipeServer is not null)
            {
                await _pipeServer.DisposeAsync().ConfigureAwait(false);
                _pipeServer = null;
            }
            server = new HelperPipeServer(pipeName, generation, (int)sessionId, nonce, _appVersion, _displayJournalPath, _log);
            HelperLaunchResult launch = HelperProcessLauncher.Launch(
                _exePath, pipeName, generation, (int)sessionId, _servicePid, nonce, _displayJournalPath, _log, ct);
            if (!launch.Ok || launch.Helper is null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                RecordFailure(launch.Error ?? "CreateProcessAsUserW 失败", generation);
                return false;
            }
            launched = launch.Helper;
            HelperPipeConnection connection;
            try
            {
                connection = await server.AcceptAsync(launched.Pid, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (Exception acceptEx)
            {
                _log?.Invoke($"[service][helper] 助手管道握手失败: {acceptEx.Message}");
                launched.Terminate();
                await launched.WaitForExitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                await launched.DisposeAsync().ConfigureAwait(false);
                await server.DisposeAsync().ConfigureAwait(false);
                RecordFailure("helper_handshake_failed: " + acceptEx.Message, generation);
                return false;
            }

            _generation = generation;
            _pipeServer = server;
            _helper = launched;
            _connection = connection;
            _currentSession = sessionId;
            _helperPid = (uint)launched.Pid;
            _lastError = null;
            Interlocked.Exchange(ref _lastHeartbeatSentMs, Environment.TickCount64);
            HelperPipeConnection connRef = connection;
            connection.FrameReceived += OnConnectionFrame;
            connection.Closed += error => _ = Task.Run(() => HandleConnectionLostAsync(connRef, error is null ? "pipe_eof" : "pipe_error", CancellationToken.None));
            connection.StartReadLoop();
            _log?.Invoke($"[service][helper] 助手管道已连接 pid={launched.Pid} session={sessionId} generation={generation}，等待桌面就绪");
            try
            {
                await connection.SendJsonAsync(HelperMessageType.SessionConfig, new SessionConfigPayload
                {
                    SessionActive = _sessionActive,
                    InputEnabled = _sessionInputEnabled,
                    ClipboardEnabled = _sessionClipboardEnabled,
                }, 0, HelperPipeFlags.None, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[service][helper] 初始 session_config 发送失败: {ex.Message}");
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            launched?.Terminate();
            if (launched is not null)
            {
                await launched.DisposeAsync().ConfigureAwait(false);
            }
            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
            return false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[service][helper] 启动助手异常: {ex.GetType().Name}: {ex.Message}");
            launched?.Terminate();
            if (launched is not null)
            {
                await launched.WaitForExitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                await launched.DisposeAsync().ConfigureAwait(false);
            }
            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
            RecordFailure("helper_launch_exception: " + ex.Message, generation);
            return false;
        }
    }

    private async Task StopHelperAsync(string reason, bool sendShutdown, CancellationToken ct)
    {
        HelperPipeConnection? connection = _connection;
        LaunchedHelper? helper = _helper;
        HelperPipeServer? pipe = _pipeServer;
        _connection = null;
        _helper = null;
        _pipeServer = null;
        _currentSession = 0;
        _helperPid = 0;

        if (connection is not null)
        {
            if (sendShutdown && !connection.IsClosed)
            {
                try
                {
                    using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    shutdownCts.CancelAfter(TimeSpan.FromSeconds(1));
                    await connection.SendJsonAsync(HelperMessageType.Shutdown, new ShutdownPayload { Reason = reason }, 0,
                        HelperPipeFlags.None, shutdownCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (helper is not null && sendShutdown)
            {
                await helper.WaitForExitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        if (helper is not null && !helper.HasExited)
        {
            helper.Terminate();
            await helper.WaitForExitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        if (pipe is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
        if (helper is not null)
        {
            await helper.DisposeAsync().ConfigureAwait(false);
        }
        CompleteAllPending(new IOException("助手已停止: " + reason));
        _input.Clear();
        _log?.Invoke($"[service][helper] 旧助手已停止（{reason}）");
    }

    private void OnConnectionFrame(HelperPipeFrame frame)
    {
        switch (frame.Type)
        {
            case HelperMessageType.DesktopState:
            {
                DesktopStatePayload? payload = HelperPipeProtocol.DecodeJson<DesktopStatePayload>(frame.Payload);
                if (payload is null)
                {
                    return;
                }
                HostDesktopStateKind kind = HostDesktopState.ParseKind(payload.State);
                var state = new HostDesktopState(
                    kind,
                    payload.Reason,
                    string.IsNullOrEmpty(payload.DesktopKind) ? "none" : payload.DesktopKind,
                    payload.DesktopName,
                    payload.SecureDesktop,
                    string.IsNullOrEmpty(payload.CaptureSource) ? "none" : payload.CaptureSource,
                    _generation,
                    payload.InputAvailable,
                    payload.ClipboardAvailable,
                    kind switch
                    {
                        HostDesktopStateKind.WaitingForLogin => 1000,
                        HostDesktopStateKind.Switching => 500,
                        HostDesktopStateKind.NoDesktop => 1000,
                        HostDesktopStateKind.HelperUnavailable => 1000,
                        _ => 0,
                    },
                    payload.DesktopGeneration);
                if (kind == HostDesktopStateKind.NoDesktop)
                {
                    _lastError = payload.Reason;
                }
                UpdateState(state);
                break;
            }
            case HelperMessageType.VideoReady:
                CompletePending(frame.RequestId, frame);
                RaiseFrameReceived(frame);
                break;
            case HelperMessageType.DisplayResult:
                CompletePending(frame.RequestId, frame);
                break;
            case HelperMessageType.VideoFrame:
            case HelperMessageType.ClipboardOffer:
            case HelperMessageType.ClipboardAck:
            case HelperMessageType.StatusSnapshot:
                RaiseFrameReceived(frame);
                break;
            case HelperMessageType.Error:
            {
                CompletePending(frame.RequestId, frame);
                ErrorPayload? payload = HelperPipeProtocol.DecodeJson<ErrorPayload>(frame.Payload);
                _log?.Invoke($"[service][helper] 助手错误 code={payload?.Code ?? "-"} message={payload?.Message ?? "-"} fatal={payload?.Fatal}");
                if (payload?.Fatal == true && _connection is not null)
                {
                    HelperPipeConnection connRef = _connection;
                    _ = Task.Run(() => HandleConnectionLostAsync(connRef, "helper_fatal_error", CancellationToken.None));
                }
                break;
            }
            case HelperMessageType.Heartbeat:
                break;
            case HelperMessageType.Shutdown:
                _log?.Invoke("[service][helper] 助手主动退出");
                if (_connection is not null)
                {
                    HelperPipeConnection connRef = _connection;
                    _ = Task.Run(() => HandleConnectionLostAsync(connRef, "helper_shutdown", CancellationToken.None));
                }
                break;
        }
    }

    private void RaiseFrameReceived(HelperPipeFrame frame)
    {
        Action<HelperPipeFrame>? handlers = FrameReceived;
        if (handlers is null)
        {
            return;
        }
        foreach (Action<HelperPipeFrame> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(frame);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[service][ipc] 帧订阅者异常 type={frame.Type}: {ex.Message}");
            }
        }
    }

    private void UpdateState(HostDesktopState state)
    {
        HostDesktopState previous = _state;
        string previousKey = $"{previous.Kind}|{previous.Reason}|{previous.DesktopKind}|{previous.DesktopName}|{previous.SecureDesktop}|{previous.CaptureSource}|{previous.HelperGeneration}|{previous.InputAvailable}|{previous.ClipboardAvailable}|{previous.Revision}";
        string newKey = $"{state.Kind}|{state.Reason}|{state.DesktopKind}|{state.DesktopName}|{state.SecureDesktop}|{state.CaptureSource}|{state.HelperGeneration}|{state.InputAvailable}|{state.ClipboardAvailable}|{state.Revision}";
        if (string.Equals(previousKey, newKey, StringComparison.Ordinal))
        {
            return;
        }
        _state = state;
        if (state.IsActive)
        {
            Interlocked.Exchange(ref _lastActiveMs, Environment.TickCount64);
        }
        _log?.Invoke($"[service][helper] desktop_state={state.WireState} reason={state.Reason ?? "无"} desktopKind={state.DesktopKind} secure={state.SecureDesktop} source={state.CaptureSource} gen={state.HelperGeneration} rev={state.Revision} input={state.InputAvailable} clipboard={state.ClipboardAvailable}");
        if (!state.IsActive)
        {
            _input.Clear();
        }
        try
        {
            DesktopStateChanged?.Invoke(state);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[service][helper] 状态订阅者异常: {ex.Message}");
        }
    }

    internal ulong NextRequestId() => Interlocked.Increment(ref _requestSeq);

    internal Task SendAsync(HelperMessageType type, byte[]? payload, ulong requestId, HelperPipeFlags flags, CancellationToken ct = default)
    {
        HelperPipeConnection? conn = _connection;
        if (conn is null || conn.IsClosed)
        {
            throw new IOException("助手未连接");
        }
        return conn.SendAsync(type, payload, requestId, flags, ct);
    }

    internal Task SendJsonAsync<T>(HelperMessageType type, T payload, ulong requestId = 0,
        HelperPipeFlags flags = HelperPipeFlags.None, CancellationToken ct = default)
        => SendAsync(type, HelperPipeProtocol.EncodeJson(payload), requestId, flags, ct);

    internal async Task SendFireAndForgetAsync(HelperMessageType type, byte[]? payload, ulong requestId, CancellationToken ct)
    {
        try
        {
            HelperPipeConnection? conn = _connection;
            if (conn is not null && !conn.IsClosed)
            {
                await conn.SendAsync(type, payload, requestId, HelperPipeFlags.None, ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    internal async Task<HelperPipeFrame> RequestAsync<T>(HelperMessageType type, T payload, TimeSpan timeout, CancellationToken ct = default)
    {
        HelperPipeConnection? conn = _connection;
        if (conn is null || conn.IsClosed)
        {
            throw new IOException("助手未连接");
        }
        ulong requestId = NextRequestId();
        var tcs = new TaskCompletionSource<HelperPipeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _pending[requestId] = tcs;
        }
        try
        {
            await conn.SendAsync(type, HelperPipeProtocol.EncodeJson(payload), requestId, HelperPipeFlags.None, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"等待助手响应超时（{type}, {timeout.TotalSeconds:F1}s）");
            }
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(requestId);
            }
        }
    }

    private void CompletePending(ulong requestId, HelperPipeFrame frame)
    {
        if (requestId == 0)
        {
            return;
        }
        TaskCompletionSource<HelperPipeFrame>? tcs = null;
        lock (_gate)
        {
            if (_pending.Remove(requestId, out tcs))
            {
            }
        }
        tcs?.TrySetResult(frame);
    }

    private void CompleteAllPending(Exception error)
    {
        List<TaskCompletionSource<HelperPipeFrame>> list;
        lock (_gate)
        {
            list = _pending.Values.ToList();
            _pending.Clear();
        }
        foreach (TaskCompletionSource<HelperPipeFrame> tcs in list)
        {
            tcs.TrySetException(error);
        }
    }

    public async Task RequestRestartAsync()
    {
        try
        {
            await _lifecycleGate.WaitAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_stopping)
            {
                return;
            }
            _consecutiveFailures = 0;
            _nextLaunchAllowedMs = 0;
            if (_helper is not null || _connection is not null)
            {
                UpdateState(HostDesktopState.Switching("manual_restart", _generation));
                await StopHelperAsync("manual_restart", sendShutdown: true, _cts.Token).ConfigureAwait(false);
            }
            uint active = SessionMonitor.QueryActiveConsoleSessionId();
            if (active == 0)
            {
                UpdateState(HostDesktopState.WaitingForLogin("no_active_console_session"));
            }
            else
            {
                UpdateState(HostDesktopState.Switching("helper_starting", _generation));
                await TryLaunchHelperAsync(active, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    // ===== IHostDesktopMediaProvider =====

    public Task<IHostDesktopSession> OpenSessionAsync(CancellationToken ct)
    {
        return Task.FromResult<IHostDesktopSession>(new IpcDesktopSession(this));
    }

    public async Task<IHostVideoSession> StartVideoAsync(VideoPipelineOptions pipeline, CancellationToken ct)
    {
        if (!HasConnection || !CurrentState.IsActive)
        {
            throw new InvalidOperationException($"助手桌面未就绪（state={CurrentState.WireState}）");
        }
        if (_currentVideo is not null)
        {
            await _currentVideo.DisposeAsync().ConfigureAwait(false);
            _currentVideo = null;
        }
        var session = new IpcVideoSession(this, pipeline);
        try
        {
            await session.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _currentVideo = session;
        return session;
    }

    public async Task StopVideoAsync(CancellationToken ct = default)
    {
        IpcVideoSession? session = _currentVideo;
        _currentVideo = null;
        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async Task NotifyVideoSessionDisposedAsync(IpcVideoSession session)
    {
        if (ReferenceEquals(_currentVideo, session))
        {
            _currentVideo = null;
        }
        await Task.CompletedTask;
    }

    public Task<SasResult> SendSasAsync(CancellationToken ct = default)
        => Task.FromResult(SendSasNative.TrySend(false));

    public void SetSessionActive(bool active, bool inputEnabled, bool clipboardEnabled)
    {
        _sessionActive = active;
        _sessionInputEnabled = inputEnabled;
        _sessionClipboardEnabled = clipboardEnabled;
        if (HasConnection)
        {
            _ = SendFireAndForgetAsync(HelperMessageType.SessionConfig, HelperPipeProtocol.EncodeJson(new SessionConfigPayload
            {
                SessionActive = active,
                InputEnabled = inputEnabled,
                ClipboardEnabled = clipboardEnabled,
            }), 0, CancellationToken.None);
        }
    }

    public Task RequestInputReleaseAsync(CancellationToken ct = default)
    {
        _input.Clear();
        if (HasConnection)
        {
            _ = SendFireAndForgetAsync(HelperMessageType.InputRelease, Array.Empty<byte>(), 0, CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stopping = true;
        if (_monitor is not null)
        {
            _monitor.ActiveConsoleSessionChanged -= OnActiveConsoleSessionChanged;
            _monitor.SessionEvent -= OnSessionEvent;
            _monitor = null;
        }
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        if (_supervisorTask is not null)
        {
            try
            {
                await _supervisorTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        bool acquired = false;
        try
        {
            acquired = await _lifecycleGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            acquired = false;
        }
        if (!acquired)
        {
            _log?.Invoke("[service][helper] 停止时等待生命周期锁超时，依赖 Job/管道断开兜底终止助手");
        }
        try
        {
            if (_currentVideo is not null)
            {
                await _currentVideo.DisposeAsync().ConfigureAwait(false);
                _currentVideo = null;
            }
            await StopHelperAsync("service_stopping", sendShutdown: true, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                _lifecycleGate.Release();
            }
        }
        _input.Dispose();
        CompleteAllPending(new ObjectDisposedException(nameof(HelperSupervisor)));
        _cts.Dispose();
        _lifecycleGate.Dispose();
    }
}
