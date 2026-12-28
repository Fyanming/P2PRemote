using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

public sealed class ServiceControlRequest
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("approved")] public bool? Approved { get; set; }
}

public sealed class ServiceControlResponse
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("ok")] public bool? Ok { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("status")] public ServiceStatusSnapshot? Status { get; set; }
    // approval.request 字段（仅控制端设备码/路径/认证方式/对端地址，不含密码/票据/内容）
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("controllerDeviceId")] public string? ControllerDeviceId { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("authMode")] public string? AuthMode { get; set; }
    [JsonPropertyName("sameAccount")] public bool? SameAccount { get; set; }
    [JsonPropertyName("peerEndPoint")] public string? PeerEndPoint { get; set; }
}

public sealed class ServiceStatusSnapshot
{
    [JsonPropertyName("serviceState")] public string ServiceState { get; set; } = "unknown";
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("hostListening")] public bool HostListening { get; set; }
    [JsonPropertyName("hostPolicy")] public string HostPolicy { get; set; } = string.Empty;
    [JsonPropertyName("hostBusy")] public bool HostBusy { get; set; }
    [JsonPropertyName("sessionsServed")] public int SessionsServed { get; set; }
    [JsonPropertyName("hostLastError")] public string? HostLastError { get; set; }
    [JsonPropertyName("helperState")] public string HelperState { get; set; } = "unknown";
    [JsonPropertyName("helperReason")] public string? HelperReason { get; set; }
    [JsonPropertyName("desktopKind")] public string DesktopKind { get; set; } = "none";
    [JsonPropertyName("desktopName")] public string? DesktopName { get; set; }
    [JsonPropertyName("secureDesktop")] public bool SecureDesktop { get; set; }
    [JsonPropertyName("captureSource")] public string CaptureSource { get; set; } = "none";
    [JsonPropertyName("helperGeneration")] public uint HelperGeneration { get; set; }
    [JsonPropertyName("helperPid")] public int HelperPid { get; set; }
    [JsonPropertyName("helperSession")] public uint HelperSession { get; set; }
    [JsonPropertyName("helperConnected")] public bool HelperConnected { get; set; }
    [JsonPropertyName("inputAvailable")] public bool InputAvailable { get; set; }
    [JsonPropertyName("clipboardAvailable")] public bool ClipboardAvailable { get; set; }
    [JsonPropertyName("consecutiveFailures")] public int ConsecutiveFailures { get; set; }
    [JsonPropertyName("lastError")] public string? LastError { get; set; }
}

/// <summary>
/// UI ↔ 服务控制管道（\\.\pipe\P2PRemote.ServiceControl.<instance>）：
/// DACL 为 SYSTEM + Administrators + 安装 ownerSid；仅状态查询/配置通知/断开会话/Ask 确认转发，
/// 不返回连接密码、设备密钥、账号 token、剪贴板或输入内容。
/// </summary>
internal sealed class ServiceControlPipe : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _pipeName;
    private readonly string _sddl;
    private readonly Func<ServiceStatusSnapshot> _statusProvider;
    private readonly Action _onConfigChanged;
    private readonly Action _onDisconnectSession;
    private readonly Action? _onRestartHelper;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientsGate = new(1, 1);
    private readonly List<ClientContext> _clients = new();
    private readonly Dictionary<string, TaskCompletionSource<bool>> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly object _approvalGate = new();
    private NamedPipeServerStream? _server;
    private Task? _acceptTask;
    private int _disposed;

    private sealed class ClientContext
    {
        public required StreamWriter Writer { get; init; }
        public required SemaphoreSlim WriteLock { get; init; }
    }

    public ServiceControlPipe(
        string instanceHash,
        string ownerSid,
        Func<ServiceStatusSnapshot> statusProvider,
        Action onConfigChanged,
        Action onDisconnectSession,
        Action? onRestartHelper,
        Action<string>? log)
    {
        _pipeName = HelperPipeNames.ServiceControl(instanceHash);
        if (!ownerSid.StartsWith("S-1-", StringComparison.Ordinal) || ownerSid.Any(c => !(char.IsDigit(c) || c == '-')))
        {
            throw new ArgumentException("ownerSid 非法");
        }
        // SYSTEM + Administrators + 安装 owner 读写；不授予其他用户。
        _sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{ownerSid})";
        _statusProvider = statusProvider;
        _onConfigChanged = onConfigChanged;
        _onDisconnectSession = onDisconnectSession;
        _onRestartHelper = onRestartHelper;
        _log = log;
    }

    public int ConnectedClients => _clients.Count;

    public void Start()
    {
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = WindowsNamedPipe.Create(_pipeName, _sddl, maxInstances: 4);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { server?.Dispose(); } catch { }
                break;
            }
            catch (Exception ex)
            {
                try { server?.Dispose(); } catch { }
                _log?.Invoke($"[service][control] 等待控制管道连接失败: {ex.Message}");
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }
            NamedPipeServerStream connected = server;
            _ = Task.Run(() => HandleClientAsync(connected, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var ctx = new ClientContext { Writer = writer, WriteLock = new SemaphoreSlim(1, 1) };
        await _clientsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _clients.Add(ctx);
        }
        finally
        {
            _clientsGate.Release();
        }
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                ServiceControlRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<ServiceControlRequest>(line, JsonOptions);
                }
                catch
                {
                    continue;
                }
                if (request is null)
                {
                    continue;
                }
                ServiceControlResponse response = HandleRequest(request);
                await SendToClientAsync(ctx, response, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            await _clientsGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _clients.Remove(ctx);
            }
            finally
            {
                _clientsGate.Release();
            }
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private ServiceControlResponse HandleRequest(ServiceControlRequest request)
    {
        switch (request.Type)
        {
            case "status.get":
                try
                {
                    return new ServiceControlResponse
                    {
                        Type = "status",
                        RequestId = request.RequestId,
                        Ok = true,
                        Status = _statusProvider(),
                    };
                }
                catch (Exception ex)
                {
                    return new ServiceControlResponse { Type = "status", RequestId = request.RequestId, Ok = false, Error = ex.Message };
                }
            case "config.changed":
                _ = Task.Run(() =>
                {
                    try
                    {
                        _onConfigChanged();
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[service][control] 配置重载失败: {ex.Message}");
                    }
                });
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
            case "disconnect_session":
                _ = Task.Run(_onDisconnectSession);
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
            case "restart_helper":
                _ = Task.Run(() => _onRestartHelper?.Invoke());
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
            case "approval.response":
                if (request.RequestId is not null)
                {
                    TaskCompletionSource<bool>? tcs = null;
                    lock (_approvalGate)
                    {
                        if (_pendingApprovals.Remove(request.RequestId, out tcs))
                        {
                        }
                    }
                    tcs?.TrySetResult(request.Approved == true);
                }
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
            default:
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "未知命令" };
        }
    }

    private static async Task SendToClientAsync(ClientContext ctx, ServiceControlResponse response, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(response, JsonOptions);
        await ctx.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ctx.Writer.WriteLineAsync(json).ConfigureAwait(false);
            await ctx.Writer.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            ctx.WriteLock.Release();
        }
    }

    private async Task BroadcastAsync(ServiceControlResponse message, CancellationToken ct)
    {
        List<ClientContext> snapshot;
        await _clientsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            snapshot = _clients.ToList();
        }
        finally
        {
            _clientsGate.Release();
        }
        foreach (ClientContext client in snapshot)
        {
            await SendToClientAsync(client, message, ct).ConfigureAwait(false);
        }
    }

    /// <summary>服务模式下 Ask 准入转交 owner GUI 的 ApprovalWindow；无 GUI/拒绝/超时一律拒绝（不静默接受）。</summary>
    public async Task<bool> RequestApprovalAsync(HostApprovalRequest request, CancellationToken ct)
    {
        List<ClientContext> snapshot;
        await _clientsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            snapshot = _clients.ToList();
        }
        finally
        {
            _clientsGate.Release();
        }
        if (snapshot.Count == 0)
        {
            _log?.Invoke("[service][control] Ask 策略需要确认，但无 owner GUI 连接，已拒绝（不静默后台接受）");
            return false;
        }
        string requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_approvalGate)
        {
            _pendingApprovals[requestId] = tcs;
        }
        try
        {
            var message = new ServiceControlResponse
            {
                Type = "approval.request",
                RequestId = requestId,
                Summary = request.Summary,
                ControllerDeviceId = request.ControllerDeviceId,
                Path = request.Path,
                AuthMode = request.AuthMode,
                SameAccount = request.SameAccount,
                PeerEndPoint = request.PeerEndPoint,
            };
            await BroadcastAsync(message, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        finally
        {
            lock (_approvalGate)
            {
                _pendingApprovals.Remove(requestId);
            }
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
            _cts.Cancel();
        }
        catch
        {
        }
        if (_server is not null)
        {
            try
            {
                await _server.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _server = null;
        }
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _cts.Dispose();
    }
}

/// <summary>UI 侧控制管道客户端：短超时读取服务状态/发送配置变更；不接收密码/密钥。</summary>
public sealed class ServiceControlClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<ServiceStatusSnapshot?> GetStatusAsync(string instanceHash, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            ServiceControlResponse? response = await RequestAsync(instanceHash, new ServiceControlRequest
            {
                Type = "status.get",
                RequestId = "1",
            }, timeout, ct).ConfigureAwait(false);
            return response?.Ok == true ? response.Status : null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> NotifyConfigChangedAsync(string instanceHash, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            ServiceControlResponse? response = await RequestAsync(instanceHash, new ServiceControlRequest
            {
                Type = "config.changed",
                RequestId = "1",
            }, timeout, ct).ConfigureAwait(false);
            return response?.Ok == true;
        }
        catch
        {
            return false;
        }
    }

    public static Task<bool> DisconnectSessionAsync(string instanceHash, TimeSpan timeout, CancellationToken ct = default)
        => SendCommandAsync(instanceHash, "disconnect_session", timeout, ct);

    public static Task<bool> RestartHelperAsync(string instanceHash, TimeSpan timeout, CancellationToken ct = default)
        => SendCommandAsync(instanceHash, "restart_helper", timeout, ct);

    private static async Task<bool> SendCommandAsync(string instanceHash, string type, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            ServiceControlResponse? response = await RequestAsync(instanceHash, new ServiceControlRequest
            {
                Type = type,
                RequestId = "1",
            }, timeout, ct).ConfigureAwait(false);
            return response?.Ok == true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<ServiceControlResponse?> RequestAsync(string instanceHash, ServiceControlRequest request,
        TimeSpan timeout, CancellationToken ct)
    {
        string pipeName = HelperPipeNames.ServiceControl(instanceHash);
        using var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        await stream.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions)).ConfigureAwait(false);
        await writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        string? line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }
        return JsonSerializer.Deserialize<ServiceControlResponse>(line, JsonOptions);
    }

    /// <summary>常驻监听 approval.request（owner GUI 弹既有 ApprovalWindow 并回执）；断开后自动重连。</summary>
    public static async Task RunApprovalListenerAsync(string instanceHash,
        Func<ServiceControlResponse, CancellationToken, Task<bool>> handler, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string pipeName = HelperPipeNames.ServiceControl(instanceHash);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(2));
                await stream.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }
                    ServiceControlResponse? message;
                    try
                    {
                        message = JsonSerializer.Deserialize<ServiceControlResponse>(line, JsonOptions);
                    }
                    catch
                    {
                        continue;
                    }
                    if (message is null || message.Type != "approval.request" || message.RequestId is null)
                    {
                        continue;
                    }
                    bool approved = false;
                    try
                    {
                        approved = await handler(message, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        approved = false;
                    }
                    var reply = new ServiceControlRequest
                    {
                        Type = "approval.response",
                        RequestId = message.RequestId,
                        Approved = approved,
                    };
                    try
                    {
                        await writer.WriteLineAsync(JsonSerializer.Serialize(reply, JsonOptions)).ConfigureAwait(false);
                        await writer.FlushAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
