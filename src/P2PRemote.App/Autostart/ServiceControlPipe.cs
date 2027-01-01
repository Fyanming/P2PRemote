using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    [JsonPropertyName("nonce")] public string? Nonce { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("progress")] public int? Progress { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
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
    [JsonPropertyName("nonce")] public string? Nonce { get; set; }
    [JsonPropertyName("approvalKind")] public string? ApprovalKind { get; set; }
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientPid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref int size);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly Lazy<string?> TrustedClientHash = new(() =>
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                return null;
            }
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(exe);
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string _pipeName;
    private readonly string _sddl;
    private readonly Func<ServiceStatusSnapshot> _statusProvider;
    private readonly Action _onConfigChanged;
    private readonly Action _onDisconnectSession;
    private readonly Action? _onRestartHelper;
    private readonly Action<string>? _log;
    private readonly Func<CancellationToken, Task<bool>>? _onPauseUpdate;
    private readonly Func<CancellationToken, Task>? _onResumeUpdate;
    private readonly Func<string, int?, string?, CancellationToken, Task>? _onUpdating;
    private readonly Func<CancellationToken, Task>? _onFinalizeUpdate;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientsGate = new(1, 1);
    private const int MaxControlLineChars = 64 * 1024;
    private readonly List<ClientContext> _clients = new();
    private readonly Dictionary<string, PendingApproval> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly object _approvalGate = new();
    private ClientContext? _approvalClient;
    private NamedPipeServerStream? _server;
    private Task? _acceptTask;
    private int _disposed;

    private sealed class ClientContext
    {
        public required StreamWriter Writer { get; init; }
        public required SemaphoreSlim WriteLock { get; init; }
        public bool ApprovalRegistered { get; set; }
        public int ClientPid { get; init; }
    }

    private sealed class PendingApproval
    {
        public required TaskCompletionSource<bool> Tcs { get; init; }
        public required string Nonce { get; init; }
        public required ClientContext Client { get; init; }
    }

    private sealed class BoundedLineReader
    {
        private readonly StreamReader _reader;
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _count;

        public BoundedLineReader(StreamReader reader) => _reader = reader;

        public async Task<string?> ReadLineAsync(int maxChars, CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_offset >= _count)
                {
                    _offset = 0;
                    _count = await _reader.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
                    if (_count <= 0)
                    {
                        return line.Length > 0 ? line.ToString() : null;
                    }
                }
                int newline = Array.IndexOf(_buffer, '\n', _offset, _count - _offset);
                if (newline >= 0)
                {
                    line.Append(_buffer, _offset, newline - _offset);
                    _offset = newline + 1;
                    if (line.Length > maxChars)
                    {
                        throw new InvalidDataException($"控制管道消息超过上限 {maxChars} 字符");
                    }
                    if (line.Length > 0 && line[^1] == '\r')
                    {
                        line.Length--;
                    }
                    return line.ToString();
                }
                line.Append(_buffer, _offset, _count - _offset);
                _offset = _count;
                if (line.Length > maxChars)
                {
                    throw new InvalidDataException($"控制管道消息超过上限 {maxChars} 字符");
                }
            }
        }
    }

    public ServiceControlPipe(
        string instanceHash,
        string ownerSid,
        Func<ServiceStatusSnapshot> statusProvider,
        Action onConfigChanged,
        Action onDisconnectSession,
        Action? onRestartHelper,
        Action<string>? log,
        Func<CancellationToken, Task<bool>>? onPauseUpdate = null,
        Func<CancellationToken, Task>? onResumeUpdate = null,
        Func<string, int?, string?, CancellationToken, Task>? onUpdating = null,
        Func<CancellationToken, Task>? onFinalizeUpdate = null)
    {
        _pipeName = HelperPipeNames.ServiceControl(instanceHash);
        // 合法 SID 形如 S-1-5-21-...：前缀含字母 S，仅须校验 S-1- 之后全为数字或连字符。
        if (!ownerSid.StartsWith("S-1-", StringComparison.Ordinal) || !ownerSid[2..].All(c => char.IsDigit(c) || c == '-'))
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
        _onPauseUpdate = onPauseUpdate;
        _onResumeUpdate = onResumeUpdate;
        _onUpdating = onUpdating;
        _onFinalizeUpdate = onFinalizeUpdate;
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
        var reader = new BoundedLineReader(new StreamReader(stream, Encoding.UTF8, leaveOpen: true));
        var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        int clientPid = 0;
        try
        {
            if (GetNamedPipeClientProcessId(stream.SafePipeHandle.DangerousGetHandle(), out uint pid))
            {
                clientPid = (int)pid;
            }
        }
        catch
        {
        }
        var ctx = new ClientContext { Writer = writer, WriteLock = new SemaphoreSlim(1, 1), ClientPid = clientPid };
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
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(MaxControlLineChars, ct).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    _log?.Invoke($"[service][control] 客户端消息非法（{ex.Message}），断开该连接");
                    break;
                }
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
                ServiceControlResponse response = await HandleRequestAsync(ctx, request, ct).ConfigureAwait(false);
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
            lock (_approvalGate)
            {
                if (ReferenceEquals(_approvalClient, ctx))
                {
                    _approvalClient = null;
                }
                foreach (string key in _pendingApprovals.Where(kv => ReferenceEquals(kv.Value.Client, ctx)).Select(kv => kv.Key).ToList())
                {
                    if (_pendingApprovals.Remove(key, out PendingApproval? pending))
                    {
                        pending.Tcs.TrySetResult(false);
                    }
                }
            }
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

    private Task<ServiceControlResponse> HandleRequestAsync(ClientContext ctx, ServiceControlRequest request, CancellationToken ct)
    {
        return HandleRequestCoreAsync(ctx, request, ct);
    }

    private async Task<ServiceControlResponse> HandleRequestCoreAsync(ClientContext ctx, ServiceControlRequest request, CancellationToken ct)
    {
        switch (request.Type)
        {
            case "approval.register":
                if (!IsTrustedApprovalClient(ctx))
                {
                    _log?.Invoke($"[service][control] 拒绝 approval.register：客户端 pid={ctx.ClientPid} 二进制校验失败");
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "审批客户端校验失败（需运行经校验的 P2PRemote 客户端）" };
                }
                lock (_approvalGate)
                {
                    if (_approvalClient is null || ReferenceEquals(_approvalClient, ctx))
                    {
                        _approvalClient = ctx;
                        ctx.ApprovalRegistered = true;
                        return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                    }
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "已有审批确认客户端注册" };
                }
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
            case "host.pause_update":
                try
                {
                    if (_onPauseUpdate is null)
                    {
                        return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                    }
                    bool paused = await _onPauseUpdate(ct).ConfigureAwait(false);
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = paused, Error = paused ? null : "暂停会话握手失败/超时" };
                }
                catch (Exception ex)
                {
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = ex.Message };
                }
            case "host.resume_update":
                try
                {
                    if (_onResumeUpdate is not null)
                    {
                        await _onResumeUpdate(ct).ConfigureAwait(false);
                    }
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                }
                catch (Exception ex)
                {
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = ex.Message };
                }
            case "host.updating":
                try
                {
                    if (_onUpdating is not null)
                    {
                        await _onUpdating(request.State ?? "downloading", request.Progress, request.Version, ct).ConfigureAwait(false);
                    }
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                }
                catch (Exception ex)
                {
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = ex.Message };
                }
            case "host.finalize_update":
                try
                {
                    if (_onFinalizeUpdate is not null)
                    {
                        await _onFinalizeUpdate(ct).ConfigureAwait(false);
                    }
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                }
                catch (Exception ex)
                {
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = ex.Message };
                }
            case "approval.response":
                if (request.RequestId is not null)
                {
                    PendingApproval? matched = null;
                    lock (_approvalGate)
                    {
                        if (_pendingApprovals.TryGetValue(request.RequestId, out PendingApproval? pending)
                            && ReferenceEquals(pending.Client, ctx)
                            && !string.IsNullOrEmpty(request.Nonce)
                            && string.Equals(pending.Nonce, request.Nonce, StringComparison.Ordinal))
                        {
                            _pendingApprovals.Remove(request.RequestId);
                            matched = pending;
                        }
                    }
                    if (matched is not null)
                    {
                        matched.Tcs.TrySetResult(request.Approved == true);
                        return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = true };
                    }
                    return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "审批回执未绑定到发起连接/nonce" };
                }
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "缺少 requestId" };
            default:
                return new ServiceControlResponse { Type = "ack", RequestId = request.RequestId, Ok = false, Error = "未知命令" };
        }
    }

    private bool IsTrustedApprovalClient(ClientContext ctx)
    {
        try
        {
            if (ctx.ClientPid <= 0)
            {
                return false;
            }
            IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, ctx.ClientPid);
            if (process == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (!QueryFullProcessImageNameW(process, 0, sb, ref size))
                {
                    return false;
                }
                string path = sb.ToString();
                if (!File.Exists(path))
                {
                    return false;
                }
                string? trusted = TrustedClientHash.Value;
                if (string.IsNullOrEmpty(trusted))
                {
                    return false;
                }
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(path);
                string hash = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
                return string.Equals(hash, trusted, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CloseHandle(process);
            }
        }
        catch
        {
            return false;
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

    /// <summary>服务模式下 Ask 准入转交已注册的 owner GUI ApprovalWindow；无注册客户端/拒绝/超时一律拒绝（不静默接受）。</summary>
    public Task<bool> RequestApprovalAsync(HostApprovalRequest request, CancellationToken ct)
        => RequestApprovalCoreAsync("host", request.Summary, request.ControllerDeviceId, request.Path, request.AuthMode, request.SameAccount, request.PeerEndPoint, ct);

    public Task<bool> RequestClipboardApprovalAsync(P2PRemote.Session.Clipboard.ClipboardOffer offer, CancellationToken ct)
    {
        string source = string.IsNullOrEmpty(offer.SourceDeviceId) ? "对端设备" : offer.SourceDeviceId;
        string preview = offer.Preview ?? $"{offer.SizeBytes} 字节";
        string summary = $"收到来自设备 {source} 的剪贴板内容：{preview}；是否接收并应用？";
        return RequestApprovalCoreAsync("clipboard", summary, offer.SourceDeviceId, null, null, null, null, ct);
    }

    private async Task<bool> RequestApprovalCoreAsync(string kind, string summary, string? controllerDeviceId,
        string? path, string? authMode, bool? sameAccount, string? peerEndPoint, CancellationToken ct)
    {
        ClientContext? client;
        lock (_approvalGate)
        {
            client = _approvalClient;
        }
        if (client is null)
        {
            _log?.Invoke($"[service][control] {kind} 审批需要确认，但无已注册 owner GUI，已拒绝（不静默后台接受）");
            return false;
        }
        string requestId = Guid.NewGuid().ToString("N");
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingApproval { Tcs = tcs, Nonce = nonce, Client = client };
        lock (_approvalGate)
        {
            if (!ReferenceEquals(_approvalClient, client))
            {
                return false;
            }
            _pendingApprovals[requestId] = pending;
        }
        try
        {
            var message = new ServiceControlResponse
            {
                Type = "approval.request",
                RequestId = requestId,
                Nonce = nonce,
                ApprovalKind = kind,
                Summary = summary,
                ControllerDeviceId = controllerDeviceId,
                Path = path,
                AuthMode = authMode,
                SameAccount = sameAccount,
                PeerEndPoint = peerEndPoint,
            };
            await SendToClientAsync(client, message, ct).ConfigureAwait(false);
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

    public static async Task<bool> PauseHostForUpdateAsync(string instanceHash, CancellationToken ct = default)
    {
        ServiceControlResponse? response = await RequestAsync(instanceHash, new ServiceControlRequest
        {
            Type = "host.pause_update",
            RequestId = "1",
        }, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        return response?.Ok == true;
    }

    public static Task<bool> ResumeHostAfterUpdateCanceledAsync(string instanceHash, CancellationToken ct = default)
        => SendCommandAsync(instanceHash, "host.resume_update", TimeSpan.FromSeconds(3), ct);

    public static Task<bool> NotifyHostUpdatingAsync(string instanceHash, string state, int? progress, string? version, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(false);
        }
        return SendUpdateNotificationAsync(instanceHash, state, progress, version, ct);
    }

    private static async Task<bool> SendUpdateNotificationAsync(string instanceHash, string state, int? progress, string? version, CancellationToken ct)
    {
        try
        {
            ServiceControlResponse? response = await RequestAsync(instanceHash, new ServiceControlRequest
            {
                Type = "host.updating",
                RequestId = "1",
                State = state,
                Progress = progress,
                Version = version,
            }, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            return response?.Ok == true;
        }
        catch
        {
            return false;
        }
    }

    public static Task<bool> FinalizeHostForUpdateAsync(string instanceHash, CancellationToken ct = default)
        => SendCommandAsync(instanceHash, "host.finalize_update", TimeSpan.FromSeconds(8), ct);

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
                var register = new ServiceControlRequest { Type = "approval.register", RequestId = "reg" };
                await writer.WriteLineAsync(JsonSerializer.Serialize(register, JsonOptions)).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
                bool registered = false;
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
                    if (message is not null && message.Type == "ack" && message.RequestId == "reg")
                    {
                        registered = message.Ok == true;
                        if (!registered)
                        {
                            break; // 已有审批客户端，重试或退出
                        }
                        continue;
                    }
                    if (!registered || message is null || message.Type != "approval.request" || message.RequestId is null)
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
                        Nonce = message.Nonce,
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
