using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using P2PRemote.Session.Channel4;

namespace P2PRemote.Agent;

/// <summary>
/// 控制端本机 Agent API（§4）：仅绑定 127.0.0.1:47821，HTTP REST + WebSocket /v1/events；
/// Bearer token（可轮换）；Host 头校验防 DNS rebinding；限流；覆盖会话/命令执行/流式输出/取消/补拉/
/// 审计查询/权限设置/管理员请求与错误码。
/// </summary>
public sealed class AgentApiServer : IAsyncDisposable, IAgentEventSink
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class ApiResult
    {
        public int Status { get; init; }
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    private sealed class HttpRequest
    {
        public string Method { get; init; } = string.Empty;
        public string RawTarget { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public Dictionary<string, string> Query { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = Array.Empty<byte>();
        public string RemoteAddress { get; init; } = string.Empty;
        public int RemotePort { get; init; }
    }

    private readonly AgentSettings _settings;
    private readonly AgentHarnessGate? _harnessGate;
    private readonly AsyncLocal<HarnessAuthorization?> _harnessContext = new();
    private readonly AgentTokenStore _tokens;
    private readonly IAccountDeviceDirectory _directory;
    private readonly AgentSessionPool _pool;
    private readonly JobStore _jobs;
    private readonly ControllerAuditSink _audit;
    private readonly Action<string>? _log;
    private readonly Action<AgentSettings>? _persistSettings;
    private readonly object _wsGate = new();
    private readonly List<WsClient> _wsClients = new();
    private readonly object _rateGate = new();
    private readonly Dictionary<string, List<long>> _rateBuckets = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _port;
    private long _eventSeq;
    private int _wsConnections;
    private int _disposed;

    public AgentApiServer(
        AgentSettings settings,
        AgentTokenStore tokens,
        IAccountDeviceDirectory directory,
        AgentSessionPool pool,
        JobStore jobs,
        ControllerAuditSink audit,
        Action<string>? log = null,
        AgentHarnessGate? harnessGate = null,
        Action<AgentSettings>? persistSettings = null,
        bool harnessGateDisabled = false)
    {
        // P2-01：Harness 审批门控默认 fail-closed；未注入 gate 的调用方必须显式声明禁用（仅离线/测试）
        if (harnessGate is null && !harnessGateDisabled)
        {
            throw new ArgumentException("未注入 AgentHarnessGate 时必须显式设置 harnessGateDisabled=true（Harness 审批门控默认必须开启）", nameof(harnessGate));
        }
        _settings = settings;
        _persistSettings = persistSettings;
        _harnessGate = harnessGate;
        _tokens = tokens;
        _directory = directory;
        _pool = pool;
        _jobs = jobs;
        _audit = audit;
        _log = log;
    }

    public string Version { get; init; } = "0.3.0";
    public AgentHarnessGate? HarnessGate => _harnessGate;
    public event Action<string, string?, string?, object>? EventPublished;
    public int Port => _port;
    public string? CurrentToken => _tokens.CurrentToken;

    public void Start(Action<int>? onPortBound = null)
    {
        if (_listener is not null)
        {
            return;
        }
        if (!string.Equals(_settings.ListenHost, "127.0.0.1", StringComparison.Ordinal) &&
            !string.Equals(_settings.ListenHost, "localhost", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Agent API 仅允许绑定回环地址 127.0.0.1");
        }
        _listener = new TcpListener(IPAddress.Loopback, _settings.ListenPort);
        _listener.Start(64);
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _settings.ListenPort = _port;
        _settings.ListenHost = "127.0.0.1";
        _settings.ApiEnabled = true;
        if (!_tokens.IsConfigured)
        {
            _tokens.EnsureToken();
        }
        _settings.TokenConfigured = _tokens.IsConfigured;
        // 端口已确定后再通知 gate 并启动 accept 循环（消除 ListenPort=0 竞态）
        onPortBound?.Invoke(_port);
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public string RotateToken()
    {
        string token = _tokens.Rotate();
        _settings.TokenConfigured = true;
        // NEW-03：token 轮换后旧 token 已建立的 WebSocket 订阅立即失效并关闭
        CloseAllWsClients(4001, "token rotated");
        // K6：轮换后清空 Harness 首次接入授权，Harness 需重新确认
        _harnessGate?.ClearForTokenRotation();
        _audit.Write("api_request", detail: new Dictionary<string, object?>
        {
            ["action"] = "token_rotated",
            ["method"] = "LOCAL",
            ["path"] = "/settings/token",
        });
        return token;
    }

    public async Task StopAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            _listener?.Stop();
        }
        catch
        {
        }
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        CloseAllWsClients(1001, "server stopping");
        _settings.ApiEnabled = false;
    }

    public async Task DisableAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _tokens.Clear();
        _settings.TokenConfigured = false;
        _audit.Write("api_request", detail: new Dictionary<string, object?>
        {
            ["action"] = "token_cleared",
            ["method"] = "LOCAL",
            ["path"] = "/settings/api",
        });
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(() => HandleConnectionAsync(client));
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                IPEndPoint? remote = client.Client.RemoteEndPoint as IPEndPoint;
                if (remote is null || !IPAddress.IsLoopback(remote.Address))
                {
                    return;
                }
                NetworkStream stream = client.GetStream();
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                readCts.CancelAfter(TimeSpan.FromSeconds(15));
                HttpRequest? request = await ReadRequestAsync(stream, remote.Address.ToString(), remote.Port, readCts.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }
                if (!IsValidHostHeader(request))
                {
                    await WriteJsonAsync(stream, 400, ErrorBody("VALIDATION_ERROR", "Host 头非法（仅允许 127.0.0.1/localhost）"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (request.Headers.ContainsKey("Origin"))
                {
                    await WriteJsonAsync(stream, 403, ErrorBody("VALIDATION_ERROR", "不接受带 Origin 的请求（仅本机原生客户端可访问）"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (request.Headers.TryGetValue("Transfer-Encoding", out string? te) && te.Length > 0)
                {
                    await WriteJsonAsync(stream, 400, ErrorBody("VALIDATION_ERROR", "不支持 Transfer-Encoding，请使用 Content-Length"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (request.Query.ContainsKey("token"))
                {
                    await WriteJsonAsync(stream, 400, ErrorBody("VALIDATION_ERROR", "token 不得放在 URL query 中"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                bool isWsUpgrade = string.Equals(request.Path, "/v1/events", StringComparison.Ordinal) &&
                                   request.Headers.TryGetValue("Upgrade", out string? upgrade) &&
                                   upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase);
                if (isWsUpgrade)
                {
                    await HandleWebSocketAsync(client, stream, request).ConfigureAwait(false);
                    return;
                }
                string? token = GetBearerToken(request);
                if (string.IsNullOrEmpty(token))
                {
                    await WriteJsonAsync(stream, 401, ErrorBody("TOKEN_MISSING", "缺少 Authorization: Bearer token"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (!_tokens.Verify(token))
                {
                    _audit.Write("api_request", detail: new Dictionary<string, object?>
                    {
                        ["method"] = request.Method,
                        ["path"] = request.Path,
                        ["status"] = 401,
                    });
                    await WriteJsonAsync(stream, 401, ErrorBody("TOKEN_INVALID", "token 无效或已轮换"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (!CheckRateLimit(token, request.RemoteAddress, out int retryAfterMs))
                {
                    await WriteJsonAsync(stream, 429, ErrorBody("RATE_LIMITED", "请求过于频繁", retryAfterMs), _cts.Token).ConfigureAwait(false);
                    return;
                }
                if (_harnessGate is not null)
                {
                    HarnessGateResult gateResult = _harnessGate.Authenticate(request.RemoteAddress, request.RemotePort, token, request.Path);
                    if (!gateResult.Authorized)
                    {
                        await WriteJsonAsync(stream, 403, ErrorBody(gateResult.Code ?? "HARNESS_APPROVAL_REQUIRED", gateResult.Message ?? "Harness 首次接入需本机授权"), _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    _harnessContext.Value = gateResult.Authorization;
                }
                var sw = Stopwatch.StartNew();
                ApiResult result;
                try
                {
                    result = await RouteAsync(request, _cts.Token).ConfigureAwait(false);
                }
                catch (AgentApiException ex)
                {
                    result = new ApiResult { Status = ex.Status, Body = ErrorBody(ex.Code, ex.Message, ex.RetryAfterMs) };
                }
                catch (JsonException ex)
                {
                    result = new ApiResult { Status = 400, Body = ErrorBody("VALIDATION_ERROR", $"JSON 解析失败: {ex.Message}") };
                }
                catch (OperationCanceledException)
                {
                    result = new ApiResult { Status = 500, Body = ErrorBody("INTERNAL_ERROR", "请求被取消") };
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[agent-api] 未处理异常: {ex}");
                    result = new ApiResult { Status = 500, Body = ErrorBody("INTERNAL_ERROR", "服务器内部错误") };
                }
                await WriteJsonAsync(stream, result.Status, result.Body, _cts.Token).ConfigureAwait(false);
                var apiDetail = new Dictionary<string, object?>
                {
                    ["method"] = request.Method,
                    ["path"] = request.Path,
                    ["status"] = result.Status,
                    ["durationMs"] = sw.ElapsedMilliseconds,
                };
                if (_harnessContext.Value is { } apiHarness)
                {
                    apiDetail["harnessFingerprint"] = apiHarness.Fingerprint;
                    apiDetail["harnessGrantId"] = apiHarness.Id;
                }
                _audit.Write("api_request", detail: apiDetail);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[agent-api] 连接处理异常: {ex.Message}");
            }
        }
    }

    private bool IsValidHostHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Host", out string? host) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }
        string expected1 = $"127.0.0.1:{_port}";
        string expected2 = $"localhost:{_port}";
        return string.Equals(host.Trim(), expected1, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host.Trim(), expected2, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetBearerToken(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out string? auth))
        {
            return null;
        }
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string token = auth["Bearer ".Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    private bool CheckRateLimit(string token, string ip, out int retryAfterMs)
    {
        retryAfterMs = 0;
        int max = _settings.RateLimitPerRequestMinute;
        if (max <= 0)
        {
            return true;
        }
        long now = Environment.TickCount64;
        const long windowMs = 60_000;
        string key = token.Length > 12 ? token[..12] + ip : token + ip;
        lock (_rateGate)
        {
            // DEF-19：限流字典有界，定期淘汰窗口外过期桶
            if (_rateBuckets.Count > 512)
            {
                var stale = _rateBuckets
                    .Where(kv => kv.Value.Count == 0 || now - kv.Value[^1] >= windowMs)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string staleKey in stale)
                {
                    _rateBuckets.Remove(staleKey);
                }
            }
            if (!_rateBuckets.TryGetValue(key, out List<long>? bucket))
            {
                bucket = new List<long>();
                _rateBuckets[key] = bucket;
            }
            bucket.RemoveAll(t => now - t >= windowMs);
            if (bucket.Count >= max)
            {
                retryAfterMs = (int)Math.Max(1, windowMs - (now - bucket[0]));
                return false;
            }
            bucket.Add(now);
            return true;
        }
    }

    private static byte[] ErrorBody(string code, string message, int? retryAfterMs = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["code"] = code,
            ["error"] = message,
            ["retryAfterMs"] = retryAfterMs,
        }, JsonOptions);

    private static byte[] OkBody(Dictionary<string, object?> body)
    {
        body["ok"] = true;
        return JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
    }

    private async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, string remoteAddress, int remotePort, CancellationToken ct)
    {
        var headerBytes = new List<byte>(1024);
        byte[] one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return null;
            }
            headerBytes.Add(one[0]);
            int c = headerBytes.Count;
            if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
            {
                break;
            }
            if (c > 32 * 1024)
            {
                return null;
            }
        }
        string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 3)
        {
            return null;
        }
        string method = requestLine[0].ToUpperInvariant();
        string rawTarget = requestLine[1];
        string path = rawTarget;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        int q = rawTarget.IndexOf('?');
        if (q >= 0)
        {
            path = rawTarget[..q];
            string queryText = rawTarget[(q + 1)..];
            foreach (string pair in queryText.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string key = Uri.UnescapeDataString(eq >= 0 ? pair[..eq] : pair);
                string value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : string.Empty;
                query[key] = value;
            }
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }
        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? cl))
        {
            if (!int.TryParse(cl, out contentLength) || contentLength < 0)
            {
                return null;
            }
        }
        if (contentLength > _settings.MaxBodyBytes)
        {
            // 读取前直接拒绝（由调用方需要在解析后返回错误；这里由路由提前抛错不可行，交由 body 读取层标记）
            return new HttpRequest
            {
                Method = method,
                RawTarget = rawTarget,
                Path = path,
                Query = query,
                Headers = headers,
                Body = Array.Empty<byte>(),
                RemoteAddress = remoteAddress,
                RemotePort = remotePort,
            };
        }
        byte[] body = new byte[contentLength];
        int offset = 0;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return null;
            }
            offset += n;
        }
        return new HttpRequest
        {
            Method = method,
            RawTarget = rawTarget,
            Path = path,
            Query = query,
            Headers = headers,
            Body = body,
            RemoteAddress = remoteAddress,
            RemotePort = remotePort,
        };
    }

    private static async Task WriteJsonAsync(Stream stream, int status, byte[] payload, CancellationToken ct)
    {
        string reason = status switch
        {
            200 => "OK",
            201 => "Created",
            202 => "Accepted",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            410 => "Gone",
            413 => "Payload Too Large",
            429 => "Too Many Requests",
            500 => "Internal Server Error",
            502 => "Bad Gateway",
            _ => "Status",
        };
        string head = $"HTTP/1.1 {status} {reason}\r\n" +
                      "Content-Type: application/json; charset=utf-8\r\n" +
                      $"Content-Length: {payload.Length}\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "X-Content-Type-Options: nosniff\r\n" +
                      "Referrer-Policy: no-referrer\r\n" +
                      "Connection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<ApiResult> RouteAsync(HttpRequest request, CancellationToken ct)
    {
        string[] seg = request.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length < 2 || seg[0] != "v1")
        {
            throw new AgentApiException(404, "NOT_FOUND", "未知接口");
        }
        // 请求体上限（ReadRequestAsync 已限制不读取超限体，但需在路由返回 400）
        if (request.Body.Length == 0 && request.Headers.TryGetValue("Content-Length", out string? clText) &&
            int.TryParse(clText, out int cl) && cl > _settings.MaxBodyBytes)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "请求体超过 64 KiB 限制");
        }
        if (request.Body.Length > 0 && request.Method is "POST" or "PATCH" || request.Method is "POST" or "PATCH" && request.Body.Length == 0 && request.Headers.ContainsKey("Content-Length"))
        {
            if (!request.Headers.TryGetValue("Content-Type", out string? contentType) ||
                !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "Content-Type 必须为 application/json");
            }
        }

        switch (seg[1])
        {
            case "health" when seg.Length == 2 && request.Method == "GET":
                return Ok(new Dictionary<string, object?>
                {
                    ["version"] = Version,
                    ["protocolVersion"] = 1,
                    ["apiEnabled"] = _settings.ApiEnabled,
                });
            case "devices" when seg.Length == 2 && request.Method == "GET":
                return await HandleListDevicesAsync(ct).ConfigureAwait(false);
            case "devices" when seg.Length == 4 && seg[3] == "policy" && request.Method == "GET":
                EnsureHarnessDeviceAllowed(seg[2]);
                return Ok((Dictionary<string, object?>)_pool.GetDevicePolicy(seg[2]));
            case "sessions":
                return await HandleSessionsAsync(request, seg, ct).ConfigureAwait(false);
            case "jobs":
                return await HandleJobsAsync(request, seg, ct).ConfigureAwait(false);
            case "audit" when seg.Length == 2 && request.Method == "GET":
                return HandleAudit(request);
            case "settings" when seg.Length == 2:
                return await HandleSettingsAsync(request).ConfigureAwait(false);
            case "events":
                throw new AgentApiException(400, "VALIDATION_ERROR", "需要 WebSocket Upgrade 连接 /v1/events");
            default:
                throw new AgentApiException(404, "NOT_FOUND", "未知接口");
        }
    }

    private ApiResult Ok(Dictionary<string, object?> body) => new() { Status = 200, Body = OkBody(body) };

    private async Task<ApiResult> HandleListDevicesAsync(CancellationToken ct)
    {
        IReadOnlyList<AccountDeviceEntry> devices;
        try
        {
            devices = await _directory.GetDevicesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new AgentApiException(502, "CONNECT_FAILED", $"无法获取账号设备列表: {ex.Message}");
        }
        if (IsHarnessScoped)
        {
            devices = devices.Where(d => IsHarnessDeviceAllowed(d.DeviceId)).ToList();
        }
        var list = devices.Select(d => new Dictionary<string, object?>
        {
            ["deviceId"] = d.DeviceId,
            ["name"] = d.Name,
            ["isCurrentDevice"] = d.IsCurrentDevice,
            ["presence"] = "unknown",
        }).ToList();
        return Ok(new Dictionary<string, object?> { ["devices"] = list });
    }

    private bool IsHarnessScoped => _harnessGate is not null && _harnessContext.Value is not null;

    private List<string> EffectiveHarnessDeviceIds()
    {
        HarnessAuthorization? auth = _harnessContext.Value;
        if (auth is null)
        {
            return new List<string>();
        }
        lock (_settings.AllowedDeviceIds)
        {
            return auth.AllowedDeviceIds.Where(d => _settings.AllowedDeviceIds.Contains(d, StringComparer.Ordinal)).ToList();
        }
    }

    private bool IsHarnessDeviceAllowed(string? deviceId)
    {
        if (!IsHarnessScoped)
        {
            return true;
        }
        HarnessAuthorization? auth = _harnessContext.Value;
        return deviceId is not null && auth is not null && _harnessGate!.IsDeviceAllowed(auth, deviceId, d => _settings.IsDeviceAllowed(d));
    }

    private void EnsureHarnessDeviceAllowed(string deviceId)
    {
        if (!IsHarnessScoped)
        {
            return;
        }
        HarnessAuthorization? auth = _harnessContext.Value;
        if (auth is null || !_harnessGate!.IsDeviceAllowed(auth, deviceId, d => _settings.IsDeviceAllowed(d)))
        {
            throw new AgentApiException(403, "DEVICE_NOT_ALLOWED", "设备不在该 Harness 授权范围或全局允许设备列表中");
        }
    }

    private void EnsureHarnessDeviceAllowedForSession(string sessionId)
    {
        if (!IsHarnessScoped)
        {
            return;
        }
        SessionSnapshot snapshot = _pool.GetSession(sessionId);
        EnsureHarnessDeviceAllowed(snapshot.DeviceId);
    }

    private void EnsureHarnessDeviceAllowedForJob(string jobId)
    {
        if (!IsHarnessScoped)
        {
            return;
        }
        JobSnapshot job = _pool.GetJob(jobId);
        EnsureHarnessDeviceAllowed(job.DeviceId);
    }

    private string? TryResolveEventDeviceId(string? sessionId, string? jobId, object? data)
    {
        if (!string.IsNullOrEmpty(jobId))
        {
            try
            {
                JobSnapshot job = _pool.GetJob(jobId);
                if (!string.IsNullOrEmpty(job.DeviceId))
                {
                    return job.DeviceId;
                }
                if (!string.IsNullOrEmpty(job.SessionId))
                {
                    return _pool.GetSession(job.SessionId).DeviceId;
                }
            }
            catch
            {
            }
        }
        if (!string.IsNullOrEmpty(sessionId))
        {
            try
            {
                return _pool.GetSession(sessionId).DeviceId;
            }
            catch
            {
            }
        }
        switch (data)
        {
            case SessionSnapshot ss when !string.IsNullOrEmpty(ss.DeviceId):
                return ss.DeviceId;
            case JobSnapshot js when !string.IsNullOrEmpty(js.DeviceId):
                return js.DeviceId;
            case IDictionary<string, object?> dict:
                foreach (string key in new[] { "deviceId", "device_id", "DeviceId" })
                {
                    if (dict.TryGetValue(key, out object? v) && v is string sv && !string.IsNullOrEmpty(sv))
                    {
                        return sv;
                    }
                }
                break;
            case JsonElement je when je.ValueKind == JsonValueKind.Object:
                foreach (string key in new[] { "deviceId", "device_id", "DeviceId" })
                {
                    if (je.TryGetProperty(key, out JsonElement p) && p.ValueKind == JsonValueKind.String)
                    {
                        return p.GetString();
                    }
                }
                break;
        }
        if (data is not null)
        {
            foreach (string prop in new[] { "DeviceId", "deviceId", "device_id" })
            {
                try
                {
                    var pi = data.GetType().GetProperty(prop);
                    if (pi?.GetValue(data) is string val && !string.IsNullOrEmpty(val))
                    {
                        return val;
                    }
                }
                catch
                {
                }
            }
        }
        return null;
    }

    private async Task<ApiResult> HandleSessionsAsync(HttpRequest request, string[] seg, CancellationToken ct)
    {
        if (seg.Length == 2 && request.Method == "GET")
        {
            var sessions = _pool.ListSessions()
                .Where(s => IsHarnessDeviceAllowed(s.DeviceId))
                .Select(SessionToDict).ToList();
            return Ok(new Dictionary<string, object?> { ["sessions"] = sessions });
        }
        if (seg.Length == 2 && request.Method == "POST")
        {
            JsonElement obj = ParseJsonObject(request.Body, allowEmpty: false);
            string deviceId = RequireString(obj, "deviceId");
            EnsureHarnessDeviceAllowed(deviceId);
            int? waitMs = OptionalInt(obj, "waitMs");
            if (waitMs is < 0 or > 60000)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "waitMs 取值范围 0..60000");
            }
            var (snapshot, reused) = await _pool.OpenSessionAsync(deviceId, waitMs, ct).ConfigureAwait(false);
            var body = SessionToDict(snapshot);
            body.Remove("ok");
            body["reused"] = reused;
            var result = new ApiResult
            {
                Status = reused ? 200 : 201,
                Body = OkBody(body),
            };
            return result;
        }
        if (seg.Length == 3 && request.Method == "GET")
        {
            SessionSnapshot snapshot = _pool.GetSession(seg[2]);
            EnsureHarnessDeviceAllowed(snapshot.DeviceId);
            return Ok(SessionToDict(snapshot));
        }
        if (seg.Length == 3 && request.Method == "DELETE")
        {
            EnsureHarnessDeviceAllowedForSession(seg[2]);
            SessionSnapshot snapshot = await _pool.CloseSessionAsync(seg[2]).ConfigureAwait(false);
            return new ApiResult
            {
                Status = 200,
                Body = OkBody(new Dictionary<string, object?>
                {
                    ["sessionId"] = snapshot.SessionId,
                    ["state"] = snapshot.State,
                }),
            };
        }
        if (seg.Length == 4 && seg[3] == "exec" && request.Method == "POST")
        {
            return await HandleExecAsync(seg[2], request, ct).ConfigureAwait(false);
        }
        if (seg.Length == 4 && seg[3] == "admin-request" && request.Method == "POST")
        {
            EnsureHarnessDeviceAllowedForSession(seg[2]);
            JsonElement obj = ParseJsonObject(request.Body, allowEmpty: true);
            string? reason = OptionalString(obj, "reason");
            await _pool.AdminRequestAsync(seg[2], reason).ConfigureAwait(false);
            return new ApiResult
            {
                Status = 202,
                Body = OkBody(new Dictionary<string, object?> { ["state"] = "pending_confirm" }),
            };
        }
        throw new AgentApiException(404, "NOT_FOUND", "未知接口");
    }

    private async Task<ApiResult> HandleExecAsync(string sessionId, HttpRequest request, CancellationToken ct)
    {
        EnsureHarnessDeviceAllowedForSession(sessionId);
        JsonElement obj = ParseJsonObject(request.Body, allowEmpty: false);
        string command = RequireString(obj, "command");
        if (string.IsNullOrEmpty(command))
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "command 不能为空");
        }
        string? shell = OptionalString(obj, "shell");
        if (shell is null)
        {
            shell = Channel4Protocol.ShellPowerShell;
        }
        if (shell != Channel4Protocol.ShellPowerShell && shell != Channel4Protocol.ShellCmd)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "shell 仅支持 powershell 或 cmd");
        }
        string[]? args = OptionalStringArray(obj, "args");
        string? cwd = OptionalString(obj, "cwd");
        int? timeoutMs = OptionalInt(obj, "timeoutMs");
        if (timeoutMs is <= 0)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "timeoutMs 必须为正整数");
        }
        int? maxOutputBytes = OptionalInt(obj, "maxOutputBytes");
        if (maxOutputBytes is <= 0)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "maxOutputBytes 必须为正整数");
        }
        string? idempotencyKey = OptionalString(obj, "idempotencyKey");
        if (idempotencyKey is { Length: > 256 })
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "idempotencyKey 过长");
        }
        string? reason = OptionalString(obj, "reason");
        if (reason is { Length: > 2048 })
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "reason 过长");
        }
        int effectiveTimeout = timeoutMs ?? _settings.DefaultTimeoutMs;
        int effectiveMaxOutput = Math.Min(maxOutputBytes ?? _settings.MaxOutputBytes, _settings.MaxOutputBytes);
        var submission = new JobSubmission
        {
            Command = command,
            Args = args,
            Shell = shell,
            Cwd = cwd,
            TimeoutMs = effectiveTimeout,
            MaxOutputBytes = effectiveMaxOutput,
            IdempotencyKey = string.IsNullOrEmpty(idempotencyKey) ? null : idempotencyKey,
            Reason = reason,
            HarnessFingerprint = _harnessContext.Value?.Fingerprint,
            HarnessGrantId = _harnessContext.Value?.Id,
        };
        JobSnapshot job = await _pool.SubmitExecAsync(sessionId, submission, ct).ConfigureAwait(false);
        return new ApiResult
        {
            Status = 202,
            Body = OkBody(new Dictionary<string, object?>
            {
                ["jobId"] = job.JobId,
                ["sessionId"] = job.SessionId,
                ["state"] = job.State,
                ["createdAt"] = _jobs.Find(job.JobId)?.CreatedAt ?? JobStore.NowIso(),
            }),
        };
    }

    private async Task<ApiResult> HandleJobsAsync(HttpRequest request, string[] seg, CancellationToken ct)
    {
        if (seg.Length == 3 && request.Method == "GET")
        {
            JobSnapshot job = _pool.GetJob(seg[2]);
            EnsureHarnessDeviceAllowed(job.DeviceId);
            return Ok(new Dictionary<string, object?> { ["job"] = job });
        }
        if (seg.Length == 4 && seg[3] == "cancel" && request.Method == "POST")
        {
            EnsureHarnessDeviceAllowedForJob(seg[2]);
            JsonElement obj = ParseJsonObject(request.Body, allowEmpty: true);
            string? reason = OptionalString(obj, "reason");
            var (_, state) = await _pool.CancelJobAsync(seg[2], reason).ConfigureAwait(false);
            return new ApiResult
            {
                Status = 202,
                Body = OkBody(new Dictionary<string, object?>
                {
                    ["jobId"] = seg[2],
                    ["state"] = state == "cancelling" ? "cancelling" : state,
                }),
            };
        }
        if (seg.Length == 4 && seg[3] == "output" && request.Method == "GET")
        {
            EnsureHarnessDeviceAllowedForJob(seg[2]);
            long afterSeq = 0;
            if (request.Query.TryGetValue("afterSeq", out string? afterText))
            {
                if (!long.TryParse(afterText, out afterSeq) || afterSeq < 0)
                {
                    throw new AgentApiException(400, "VALIDATION_ERROR", "afterSeq 必须为非负整数");
                }
            }
            var (found, evicted, chunks, nextSeq, eof) = _pool.GetJobOutput(seg[2], afterSeq);
            if (!found)
            {
                throw new AgentApiException(404, "NOT_FOUND", "作业不存在");
            }
            if (evicted)
            {
                throw new AgentApiException(410, "OUTPUT_EVICTED", "输出缓冲已淘汰，仅剩审计摘要");
            }
            return Ok(new Dictionary<string, object?>
            {
                ["jobId"] = seg[2],
                ["chunks"] = chunks,
                ["nextSeq"] = nextSeq,
                ["eof"] = eof,
            });
        }
        throw new AgentApiException(404, "NOT_FOUND", "未知接口");
    }

    private ApiResult HandleAudit(HttpRequest request)
    {
        var query = new AuditQuery();
        if (request.Query.TryGetValue("from", out string? fromText) && !string.IsNullOrEmpty(fromText))
        {
            if (!DateTimeOffset.TryParse(fromText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var from))
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "from 时间格式非法");
            }
            query.From = from;
        }
        if (request.Query.TryGetValue("to", out string? toText) && !string.IsNullOrEmpty(toText))
        {
            if (!DateTimeOffset.TryParse(toText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var to))
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "to 时间格式非法");
            }
            query.To = to;
        }
        query.DeviceId = request.Query.TryGetValue("deviceId", out string? deviceId) ? deviceId : null;
        query.SessionId = request.Query.TryGetValue("sessionId", out string? sessionId) ? sessionId : null;
        query.JobId = request.Query.TryGetValue("jobId", out string? jobId) ? jobId : null;
        query.Event = request.Query.TryGetValue("event", out string? eventName) ? eventName : null;
        if (request.Query.TryGetValue("limit", out string? limitText))
        {
            if (!int.TryParse(limitText, out int limit) || limit < 1 || limit > 200)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "limit 取值范围 1..200");
            }
            query.Limit = limit;
        }
        query.Cursor = request.Query.TryGetValue("cursor", out string? cursor) ? cursor : null;
        if (IsHarnessScoped)
        {
            if (!string.IsNullOrEmpty(query.DeviceId))
            {
                EnsureHarnessDeviceAllowed(query.DeviceId);
            }
            else
            {
                query.DeviceIds = EffectiveHarnessDeviceIds();
                if (query.DeviceIds.Count == 0)
                {
                    return Ok(new Dictionary<string, object?>
                    {
                        ["items"] = Array.Empty<ControllerAuditEntry>(),
                        ["nextCursor"] = null,
                    });
                }
            }
        }
        AuditQueryResult result = _audit.Query(query);
        return Ok(new Dictionary<string, object?>
        {
            ["items"] = result.Items,
            ["nextCursor"] = result.NextCursor,
        });
    }

    private async Task<ApiResult> HandleSettingsAsync(HttpRequest request)
    {
        if (request.Method == "GET")
        {
            AgentSettings.AgentSettingsSnapshot snapshot = _settings.Snapshot();
            if (IsHarnessScoped)
            {
                snapshot = new AgentSettings.AgentSettingsSnapshot
                {
                    ApiEnabled = snapshot.ApiEnabled,
                    Listen = snapshot.Listen,
                    TokenConfigured = snapshot.TokenConfigured,
                    AllowedDeviceIds = EffectiveHarnessDeviceIds().ToArray(),
                    MaxConcurrentSessions = snapshot.MaxConcurrentSessions,
                    DefaultTimeoutMs = snapshot.DefaultTimeoutMs,
                    MaxOutputBytes = snapshot.MaxOutputBytes,
                    AllowAdminRequest = snapshot.AllowAdminRequest,
                };
            }
            return Ok(new Dictionary<string, object?> { ["settings"] = snapshot });
        }
        if (request.Method == "PATCH")
        {
            if (IsHarnessScoped)
            {
                throw new AgentApiException(403, "HARNESS_SETTINGS_READONLY", "Harness 仅可读取设置；全局允许设备/并发/超时等只允许本机设置页修改");
            }
            JsonElement obj = ParseJsonObject(request.Body, allowEmpty: false);
            if (obj.ValueKind != JsonValueKind.Object)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "请求体必须为 JSON 对象");
            }
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (prop.Name is not ("allowedDeviceIds" or "maxConcurrentSessions" or "defaultTimeoutMs" or "maxOutputBytes"))
                {
                    throw new AgentApiException(400, "VALIDATION_ERROR", $"字段不可通过 PATCH 修改（只读或未知）: {prop.Name}");
                }
            }
            List<string>? allowed = null;
            if (obj.TryGetProperty("allowedDeviceIds", out JsonElement allowedEl))
            {
                if (allowedEl.ValueKind != JsonValueKind.Array)
                {
                    throw new AgentApiException(400, "VALIDATION_ERROR", "allowedDeviceIds 必须为字符串数组");
                }
                allowed = new List<string>();
                foreach (JsonElement item in allowedEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        throw new AgentApiException(400, "VALIDATION_ERROR", "allowedDeviceIds 必须为字符串数组");
                    }
                    string id = item.GetString() ?? string.Empty;
                    if (id.Length != 9 || !id.All(char.IsDigit))
                    {
                        throw new AgentApiException(400, "VALIDATION_ERROR", "allowedDeviceIds 中设备码必须为 9 位数字");
                    }
                    if (!allowed.Contains(id, StringComparer.Ordinal))
                    {
                        allowed.Add(id);
                    }
                }
            }
            int? maxSessions = OptionalInt(obj, "maxConcurrentSessions");
            if (maxSessions is < 1 or > 64)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "maxConcurrentSessions 取值范围 1..64");
            }
            int? defaultTimeout = OptionalInt(obj, "defaultTimeoutMs");
            if (defaultTimeout is < 1 or > 3_600_000)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "defaultTimeoutMs 取值范围 1..3600000");
            }
            int? maxOutput = OptionalInt(obj, "maxOutputBytes");
            if (maxOutput is < 1 or > 64 * 1024 * 1024)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "maxOutputBytes 取值范围 1..67108864");
            }
            string[] allowedBefore = _settings.Snapshot().AllowedDeviceIds;
            if (allowed is not null)
            {
                lock (_settings.AllowedDeviceIds)
                {
                    _settings.AllowedDeviceIds.Clear();
                    _settings.AllowedDeviceIds.AddRange(allowed);
                }
                // P0-01：全局移除设备时同步裁剪所有 Harness 授权快照，防止旧快照恢复/绕过撤销
                _harnessGate?.PruneGlobalDevices(allowed);
                // DEF-23：移除允许设备后关闭其现有会话
                foreach (SessionSnapshot snap in _pool.ListSessions())
                {
                    if (snap.State is not ("closed" or "failed") && !allowed.Contains(snap.DeviceId, StringComparer.Ordinal))
                    {
                        try
                        {
                            await _pool.CloseSessionAsync(snap.SessionId).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            if (maxSessions is not null)
            {
                _settings.MaxConcurrentSessions = maxSessions.Value;
            }
            if (defaultTimeout is not null)
            {
                _settings.DefaultTimeoutMs = defaultTimeout.Value;
            }
            if (maxOutput is not null)
            {
                _settings.MaxOutputBytes = maxOutput.Value;
            }
            // P2-02：持久化 PATCH 修改（由 runner 注入 settings store 保存回调）
            try
            {
                _persistSettings?.Invoke(_settings);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[agent-api] 持久化设置失败: {ex.Message}");
            }
            _audit.Write("api_request", detail: new Dictionary<string, object?>
            {
                ["action"] = "settings_patch",
                ["method"] = "PATCH",
                ["path"] = "/v1/settings",
                ["allowedDeviceIdsBefore"] = allowedBefore,
                ["allowedDeviceIdsAfter"] = _settings.Snapshot().AllowedDeviceIds,
                ["maxConcurrentSessions"] = _settings.MaxConcurrentSessions,
                ["defaultTimeoutMs"] = _settings.DefaultTimeoutMs,
                ["maxOutputBytes"] = _settings.MaxOutputBytes,
            });
            return Ok(new Dictionary<string, object?> { ["settings"] = _settings.Snapshot() });
        }
        throw new AgentApiException(405, "VALIDATION_ERROR", "方法不允许");
    }

    private static Dictionary<string, object?> SessionToDict(SessionSnapshot s)
    {
        var d = new Dictionary<string, object?>
        {
            ["sessionId"] = s.SessionId,
            ["deviceId"] = s.DeviceId,
            ["state"] = s.State,
            ["reused"] = s.Reused,
            ["createdAt"] = s.CreatedAt,
            ["lastActivityAt"] = s.LastActivityAt,
            ["capabilities"] = s.Capabilities,
            ["policy"] = s.Policy,
            ["adminMode"] = s.AdminMode,
        };
        if (s.Error is not null)
        {
            d["error"] = s.Error;
        }
        return d;
    }

    private static JsonElement ParseJsonObject(byte[] body, bool allowEmpty)
    {
        if (body.Length == 0)
        {
            if (allowEmpty)
            {
                using var emptyDoc = JsonDocument.Parse("{}");
                return emptyDoc.RootElement.Clone();
            }
            throw new AgentApiException(400, "VALIDATION_ERROR", "请求体不能为空");
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", "请求体必须为 JSON 对象");
            }
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", "请求体不是合法 JSON");
        }
    }

    private static string RequireString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.String)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", $"缺少或非法字段: {name}");
        }
        return el.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", $"字段类型非法: {name}");
        }
        return el.GetString();
    }

    private static int? OptionalInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int value))
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", $"字段类型非法: {name}");
        }
        return value;
    }

    private static string[]? OptionalStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new AgentApiException(400, "VALIDATION_ERROR", $"字段必须为字符串数组: {name}");
        }
        var list = new List<string>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new AgentApiException(400, "VALIDATION_ERROR", $"字段必须为字符串数组: {name}");
            }
            list.Add(item.GetString() ?? string.Empty);
        }
        return list.ToArray();
    }

    // ================= WebSocket /v1/events =================

    private sealed class WsClient
    {
        private readonly Channel<(byte[] Frame, int LogicalBytes)> _outbound = Channel.CreateUnbounded<(byte[], int)>();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly int _maxBufferedBytes;
        private long _buffered;
        private int _closed;
        public volatile string? SubscribeSessionId;
        public volatile string? SubscribeJobId;
        public long LastInboundTicks = Environment.TickCount64;
        public bool Authenticated;
        public HarnessAuthorization? HarnessAuth;
        public string RemoteAddress = string.Empty;
        public int RemotePort;
        public readonly TcpClient Tcp;
        public readonly Stream Stream;
        public readonly Task WriterTask;
        public readonly CancellationTokenSource Cts = new();

        public WsClient(TcpClient tcp, Stream stream, int maxBufferedBytes)
        {
            Tcp = tcp;
            Stream = stream;
            _maxBufferedBytes = maxBufferedBytes;
            WriterTask = Task.Run(WriterLoopAsync);
        }

        public bool Matches(string? sessionId, string? jobId)
        {
            string? s = SubscribeSessionId;
            string? j = SubscribeJobId;
            if (s is not null && !string.Equals(s, sessionId, StringComparison.Ordinal))
            {
                return false;
            }
            if (j is not null && !string.Equals(j, jobId, StringComparison.Ordinal))
            {
                return false;
            }
            return true;
        }

        public bool Enqueue(byte[] frame, int logicalBytes)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return false;
            }
            long pending = Interlocked.Add(ref _buffered, logicalBytes);
            if (pending > _maxBufferedBytes)
            {
                Interlocked.Add(ref _buffered, -logicalBytes);
                return false;
            }
            if (!_outbound.Writer.TryWrite((frame, logicalBytes)))
            {
                Interlocked.Add(ref _buffered, -logicalBytes);
                return false;
            }
            return true;
        }

        public bool SendText(string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            return Enqueue(WebSocketProtocol.BuildFrame(WebSocketProtocol.OpcodeText, payload), payload.Length);
        }

        public bool SendPong()
        {
            byte[] frame = WebSocketProtocol.BuildFrame(WebSocketProtocol.OpcodePong, ReadOnlySpan<byte>.Empty);
            return Enqueue(frame, 0);
        }

        public bool SendPingControl()
        {
            byte[] frame = WebSocketProtocol.BuildFrame(WebSocketProtocol.OpcodePing, ReadOnlySpan<byte>.Empty);
            return Enqueue(frame, 0);
        }

        public void BeginClose(int code, string? reason = null)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            byte[] frame = WebSocketProtocol.BuildCloseFrame(code, reason);
            _outbound.Writer.TryWrite((frame, 0));
            _outbound.Writer.TryComplete();
        }

        /// <summary>发送关闭帧后短暂等待刷出，再取消连接级 CTS 强制结束读写循环（NEW-03 轮换踢出）。</summary>
        public void Kick(int code, string? reason = null)
        {
            BeginClose(code, reason);
            try
            {
                Cts.CancelAfter(80);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task WriterLoopAsync()
        {
            try
            {
                await foreach (var (frame, logical) in _outbound.Reader.ReadAllAsync(Cts.Token).ConfigureAwait(false))
                {
                    await _writeLock.WaitAsync(Cts.Token).ConfigureAwait(false);
                    try
                    {
                        await Stream.WriteAsync(frame, Cts.Token).ConfigureAwait(false);
                        await Stream.FlushAsync(Cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _writeLock.Release();
                        Interlocked.Add(ref _buffered, -logical);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task HandleWebSocketAsync(TcpClient client, Stream stream, HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Sec-WebSocket-Key", out string? key) || string.IsNullOrWhiteSpace(key))
        {
            await WriteJsonAsync(stream, 400, ErrorBody("VALIDATION_ERROR", "缺少 Sec-WebSocket-Key"), _cts.Token).ConfigureAwait(false);
            return;
        }
        bool headerAuthenticated = false;
        string? authHeader = GetBearerToken(request);
        if (!string.IsNullOrEmpty(authHeader))
        {
            if (!_tokens.Verify(authHeader))
            {
                await WriteJsonAsync(stream, 401, ErrorBody("TOKEN_INVALID", "token 无效或已轮换"), _cts.Token).ConfigureAwait(false);
                return;
            }
            headerAuthenticated = true;
        }
        // NEW-03/DEF-17：WS 升级同样纳入请求限流（头鉴权按 token 计数；首帧鉴权握手按来源 IP 计数并在首帧认证后再次按 token 计数）
        HarnessAuthorization? headerHarnessAuth = null;
        if (headerAuthenticated)
        {
            if (!CheckRateLimit(authHeader!, request.RemoteAddress, out int wsRetryAfterMs))
            {
                await WriteJsonAsync(stream, 429, ErrorBody("RATE_LIMITED", "请求过于频繁", wsRetryAfterMs), _cts.Token).ConfigureAwait(false);
                return;
            }
            if (_harnessGate is not null)
            {
                HarnessGateResult gateResult = _harnessGate.Authenticate(request.RemoteAddress, request.RemotePort, authHeader!, "/v1/events", isWebSocket: true);
                if (!gateResult.Authorized)
                {
                    await WriteJsonAsync(stream, 403, ErrorBody(gateResult.Code ?? "HARNESS_APPROVAL_REQUIRED", gateResult.Message ?? "Harness 首次接入需本机授权"), _cts.Token).ConfigureAwait(false);
                    return;
                }
                headerHarnessAuth = gateResult.Authorization;
            }
        }
        else if (!CheckRateLimit("ws-handshake", request.RemoteAddress, out int handshakeRetryAfterMs))
        {
            await WriteJsonAsync(stream, 429, ErrorBody("RATE_LIMITED", "请求过于频繁", handshakeRetryAfterMs), _cts.Token).ConfigureAwait(false);
            return;
        }
        if (Interlocked.Increment(ref _wsConnections) > Math.Max(1, _settings.MaxWsConnections))
        {
            Interlocked.Decrement(ref _wsConnections);
            await WriteJsonAsync(stream, 429, ErrorBody("RATE_LIMITED", "WebSocket 连接数已达上限", retryAfterMs: 1000), _cts.Token).ConfigureAwait(false);
            return;
        }
        string accept = WebSocketProtocol.ComputeAcceptKey(key.Trim());
        string handshake = "HTTP/1.1 101 Switching Protocols\r\n" +
                           "Upgrade: websocket\r\n" +
                           "Connection: Upgrade\r\n" +
                           $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
        try
        {
            await stream.WriteAsync(handshakeBytes, _cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Decrement(ref _wsConnections);
            throw;
        }

        var ws = new WsClient(client, stream, _settings.WsMaxBufferedBytes)
        {
            Authenticated = headerAuthenticated,
            HarnessAuth = headerHarnessAuth,
            RemoteAddress = request.RemoteAddress,
            RemotePort = request.RemotePort,
        };
        using var wsCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ws.Cts.Token);
        try
        {
            if (headerAuthenticated)
            {
                RegisterWsClient(ws);
            }
            else
            {
                // 首帧认证窗口 5 秒；超时关闭 4001（§4.2）
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(5000, wsCts.Token).ConfigureAwait(false);
                        if (!ws.Authenticated)
                        {
                            ws.BeginClose(4001, "auth timeout");
                            // 给写循环时间把 4001 关闭帧发出，再取消读循环
                            await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
                            wsCts.Cancel();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
            }
            Task pingTask = Task.Run(() => WsPingLoopAsync(ws, wsCts.Token));
            byte[]? continuation = null;
            while (!wsCts.IsCancellationRequested)
            {
                (bool ok, int opcode, bool fin, byte[] payload) = await WebSocketProtocol.ReadFrameAsync(stream, 64 * 1024, wsCts.Token).ConfigureAwait(false);
                if (!ok)
                {
                    break;
                }
                ws.LastInboundTicks = Environment.TickCount64;
                if (opcode == WebSocketProtocol.OpcodeClose)
                {
                    ws.BeginClose(1000, null);
                    break;
                }
                if (opcode == WebSocketProtocol.OpcodePing)
                {
                    ws.Enqueue(WebSocketProtocol.BuildFrame(WebSocketProtocol.OpcodePong, payload), 0);
                    continue;
                }
                if (opcode == WebSocketProtocol.OpcodePong)
                {
                    continue;
                }
                if (opcode == WebSocketProtocol.OpcodeBinary)
                {
                    continue;
                }
                if (opcode == WebSocketProtocol.OpcodeText || opcode == WebSocketProtocol.OpcodeContinuation)
                {
                    byte[] data;
                    if (opcode == WebSocketProtocol.OpcodeContinuation && continuation is not null)
                    {
                        data = new byte[continuation.Length + payload.Length];
                        continuation.CopyTo(data, 0);
                        payload.CopyTo(data, continuation.Length);
                    }
                    else
                    {
                        data = payload;
                    }
                    if (!fin)
                    {
                        if (data.Length > 64 * 1024)
                        {
                            ws.BeginClose(1009, "message too big");
                            break;
                        }
                        continuation = data;
                        continue;
                    }
                    continuation = null;
                    if (!await HandleWsTextAsync(ws, data, wsCts.Token).ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            try
            {
                await pingTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            wsCts.Cancel();
            ws.BeginClose(1000, null);
            try
            {
                await ws.WriterTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            ws.Cts.Cancel();
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            UnregisterWsClient(ws);
            Interlocked.Decrement(ref _wsConnections);
            ws.BeginClose(1000, null);
            try
            {
                await ws.WriterTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
            }
            ws.Cts.Cancel();
        }
    }

    private async Task<bool> HandleWsTextAsync(WsClient ws, byte[] data, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return true;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }
            string type = root.TryGetProperty("type", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString() ?? string.Empty
                : string.Empty;
            if (type == "auth")
            {
                if (ws.Authenticated)
                {
                    ws.SendText("{\"type\":\"auth_ok\"}");
                    return true;
                }
                string? token = root.TryGetProperty("token", out JsonElement tokenEl) && tokenEl.ValueKind == JsonValueKind.String
                    ? tokenEl.GetString()
                    : null;
                if (!_tokens.Verify(token))
                {
                    ws.BeginClose(4001, "unauthorized");
                    return false;
                }
                if (!CheckRateLimit(token!, ws.RemoteAddress, out _))
                {
                    ws.BeginClose(1008, "rate limited");
                    return false;
                }
                if (_harnessGate is not null)
                {
                    HarnessGateResult gateResult = _harnessGate.Authenticate(ws.RemoteAddress, ws.RemotePort, token!, "/v1/events", isWebSocket: true);
                    if (!gateResult.Authorized)
                    {
                        ws.SendText(JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["type"] = "error",
                            ["code"] = gateResult.Code ?? "HARNESS_APPROVAL_REQUIRED",
                            ["message"] = gateResult.Message ?? "Harness 首次接入需本机授权",
                        }, JsonOptions));
                        ws.BeginClose(4003, "approval required");
                        return false;
                    }
                    ws.HarnessAuth = gateResult.Authorization;
                }
                ws.Authenticated = true;
                RegisterWsClient(ws);
                ws.SendText("{\"type\":\"auth_ok\"}");
                return true;
            }
            if (!ws.Authenticated)
            {
                ws.BeginClose(4001, "unauthorized");
                return false;
            }
            if (type == "subscribe")
            {
                string? subSession = root.TryGetProperty("sessionId", out JsonElement sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                string? subJob = root.TryGetProperty("jobId", out JsonElement jid) && jid.ValueKind == JsonValueKind.String ? jid.GetString() : null;
                if (ws.HarnessAuth is not null)
                {
                    string? deviceId = TryResolveEventDeviceId(subSession, subJob, null);
                    if (deviceId is null || _harnessGate is null ||
                        !_harnessGate.IsDeviceAllowed(ws.HarnessAuth, deviceId, d => _settings.IsDeviceAllowed(d)))
                    {
                        ws.SendText(JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["type"] = "error",
                            ["code"] = "DEVICE_NOT_ALLOWED",
                            ["message"] = "订阅目标不在该 Harness 授权设备范围",
                        }, JsonOptions));
                        ws.BeginClose(4003, "device not allowed");
                        return false;
                    }
                }
                ws.SubscribeSessionId = subSession;
                ws.SubscribeJobId = subJob;
                return true;
            }
            if (type == "ping")
            {
                ws.SendText("{\"type\":\"pong\"}");
                return true;
            }
            if (type == "pong")
            {
                return true;
            }
            return true;
        }
    }

    private async Task WsPingLoopAsync(WsClient ws, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(15_000, ct).ConfigureAwait(false);
                if (!ws.Authenticated)
                {
                    continue;
                }
                if (Environment.TickCount64 - ws.LastInboundTicks > 45_000)
                {
                    ws.BeginClose(1001, "pong timeout");
                    break;
                }
                if (!ws.SendText("{\"type\":\"ping\"}"))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RegisterWsClient(WsClient ws)
    {
        lock (_wsGate)
        {
            if (!_wsClients.Contains(ws))
            {
                _wsClients.Add(ws);
            }
        }
    }

    private void UnregisterWsClient(WsClient ws)
    {
        lock (_wsGate)
        {
            _wsClients.Remove(ws);
        }
    }

    private void CloseAllWsClients(int code, string reason)
    {
        List<WsClient> clients;
        lock (_wsGate)
        {
            clients = _wsClients.ToList();
            _wsClients.Clear();
        }
        foreach (WsClient ws in clients)
        {
            ws.Kick(code, reason);
        }
    }

    public void Publish(string eventName, string? sessionId, string? jobId, object data)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["type"] = "event",
            ["eventSeq"] = Interlocked.Increment(ref _eventSeq),
            ["event"] = eventName,
            ["ts"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["sessionId"] = sessionId,
            ["jobId"] = jobId,
            ["data"] = data,
        };
        string json = JsonSerializer.Serialize(envelope, JsonOptions);
        try
        {
            EventPublished?.Invoke(eventName, sessionId, jobId, data);
        }
        catch
        {
        }
        string? eventDeviceId = TryResolveEventDeviceId(sessionId, jobId, data);
        List<WsClient> targets;
        lock (_wsGate)
        {
            targets = _wsClients.ToList();
        }
        foreach (WsClient ws in targets)
        {
            if (!ws.Matches(sessionId, jobId))
            {
                continue;
            }
            if (ws.HarnessAuth is not null)
            {
                if (_harnessGate is null || !_harnessGate.IsAuthorizationActive(ws.HarnessAuth))
                {
                    UnregisterWsClient(ws);
                    ws.Kick(4003, "authorization revoked");
                    continue;
                }
                if (eventDeviceId is null || !_harnessGate.IsDeviceAllowed(ws.HarnessAuth, eventDeviceId, d => _settings.IsDeviceAllowed(d)))
                {
                    continue;
                }
            }
            if (!ws.SendText(json))
            {
                // 慢消费：待发缓冲超限，关闭该连接（1009/1013），作业不受影响
                UnregisterWsClient(ws);
                ws.BeginClose(1013, "slow consumer");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
