using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session.Channel4;
using P2PRemote.Transport;

namespace P2PRemote.AgentIT;

internal sealed class MutableHostConfirmPrompt : IHostConfirmPrompt
{
    public Func<HostConfirmRequest, CancellationToken, Task<HostConfirmDecision>> OnCommand { get; set; } =
        (_, _) => Task.FromResult(HostConfirmDecision.Rejected);

    public Func<HostAdminConfirmRequest, CancellationToken, Task<HostConfirmDecision>> OnAdmin { get; set; } =
        (_, _) => Task.FromResult(HostConfirmDecision.Rejected);

    public List<HostConfirmRequest> SeenRequests { get; } = new();
    public List<HostAdminConfirmRequest> SeenAdminRequests { get; } = new();

    public Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct)
    {
        lock (SeenRequests) SeenRequests.Add(request);
        return OnCommand(request, ct);
    }

    public Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct)
    {
        lock (SeenAdminRequests) SeenAdminRequests.Add(request);
        return OnAdmin(request, ct);
    }
}

internal sealed class StubDirectory : IAccountDeviceDirectory
{
    public List<AccountDeviceEntry> Devices { get; } = new()
    {
        new AccountDeviceEntry { DeviceId = "111111111", IsCurrentDevice = true, Presence = "unknown" },
        new AccountDeviceEntry { DeviceId = "222222222", IsCurrentDevice = false, Presence = "unknown" },
        new AccountDeviceEntry { DeviceId = "333333333", IsCurrentDevice = false, Presence = "unknown" },
    };

    public Task<IReadOnlyList<AccountDeviceEntry>> GetDevicesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AccountDeviceEntry>>(Devices.ToList());
}

/// <summary>
/// 测试用 Host 传输：每次 ConnectAsync 建立一条回环 UDP ARQ 连接并在被控端运行真实 Channel4Server
/// （策略/逐条确认/执行器/审计/可见性/作业历史均为真实实现；测试注入 Linux /bin/sh 作为进程启动器）。
/// </summary>
internal sealed class LoopbackHostTransport : IAgentTransport
{
    private readonly HostSettings _settings;
    private readonly IHostConfirmPrompt _prompt;
    private readonly HostAuditLog _audit;
    private readonly IHostVisibility _visibility;
    private readonly Func<int, HostJobHistory> _historyProvider;
    private readonly Action<string>? _log;
    private readonly List<ArqConnection> _guestConnections = new();
    private readonly List<Task> _hostRuns = new();
    private int _attempts;

    public LoopbackHostTransport(
        HostSettings settings,
        IHostConfirmPrompt prompt,
        HostAuditLog audit,
        IHostVisibility visibility,
        Func<int, HostJobHistory> historyProvider,
        Action<string>? log = null)
    {
        _settings = settings;
        _prompt = prompt;
        _audit = audit;
        _visibility = visibility;
        _historyProvider = historyProvider;
        _log = log;
    }

    public int ConnectCount => Volatile.Read(ref _attempts);
    public Exception? NextConnectError { get; set; }
    public bool PeerSameOwner { get; set; } = true;
    public bool PeerE2e { get; set; } = true;
    public int ConnectDelayMs { get; set; }
    public Func<ExecProcessSpec, ProcessStartInfo>? StartInfoFactory { get; set; }

    public static ProcessStartInfo CreateTestStartInfo(ExecProcessSpec spec)
    {
        if (OperatingSystem.IsWindows())
        {
            return SystemProcessExecutor.CreateDefaultStartInfo(spec);
        }
        return new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(spec.Cwd) ? Path.GetTempPath() : spec.Cwd!,
            ArgumentList = { "-c", spec.FullCommandText },
        };
    }

    public async Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default)
    {
        int attempt = Interlocked.Increment(ref _attempts);
        if (NextConnectError is { } ex)
        {
            NextConnectError = null;
            throw ex;
        }
        if (ConnectDelayMs > 0)
        {
            await Task.Delay(ConnectDelayMs, ct).ConfigureAwait(false);
        }
        var options = new TransportOptions { ConnectTimeoutMs = 5000 };
        var hostLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), options: options);
        int port = ((IPEndPoint)hostLink.LocalEndPoint!).Port;
        Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(hostLink, options, ct);
        var guestLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, port), options);
        ArqConnection guestConn = await ArqConnection.ConnectAsync(guestLink, options, ct).ConfigureAwait(false);
        ArqConnection hostConn = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        lock (_guestConnections)
        {
            _guestConnections.Add(guestConn);
        }
        Func<ExecProcessSpec, ProcessStartInfo>? factoryOverride = StartInfoFactory;
        Func<ExecProcessSpec, ProcessStartInfo>? executorFactory;
        if (factoryOverride is not null)
        {
            executorFactory = factoryOverride;
        }
        else if (OperatingSystem.IsWindows())
        {
            executorFactory = null;
        }
        else
        {
            executorFactory = CreateTestStartInfo;
        }
        var executor = new SystemProcessExecutor(executorFactory, _log, _settings.CancelGraceMs);
        var hostServer = new Channel4Server(
            hostConn.GetChannel(MuxChannelIds.Terminal),
            _settings,
            "ses_host_" + attempt,
            "111111111",
            "e2e-test-fingerprint",
            executor,
            _prompt,
            _audit,
            _visibility,
            _historyProvider(attempt),
            log: _log,
            sameOwner: PeerSameOwner,
            e2e: PeerE2e);
        Task hostRun = Task.Run(() => hostServer.RunAsync(CancellationToken.None));
        lock (_hostRuns)
        {
            _hostRuns.Add(hostRun);
        }

        var channel = new MuxChannel4(guestConn.GetChannel(MuxChannelIds.Terminal), guestConn);
        try
        {
            using var helloTs = CancellationTokenSource.CreateLinkedTokenSource(ct);
            helloTs.CancelAfter(TimeSpan.FromSeconds(6));
            byte[]? raw = await channel.ReceiveRawAsync(helloTs.Token).ConfigureAwait(false);
            if (raw is null)
            {
                throw new AgentTransportException("CONNECT_FAILED", "未收到 agent_hello（连接已关闭）");
            }
            if (Channel4Codec.TryDeserialize(raw, out Channel4Message? message, out string? error) &&
                message is AgentError firstError &&
                (firstError.Code == Channel4ErrorCodes.CrossAccountNotAllowed || firstError.Code == Channel4ErrorCodes.PeerE2eUnavailable))
            {
                throw new AgentTransportException(firstError.Code, firstError.Message);
            }
            if (message is not AgentHello hello)
            {
                throw new AgentTransportException("CONNECT_FAILED", $"信道 4 首帧不是 agent_hello: {error}");
            }
            Func<Task> closeAsync = async () =>
            {
                await guestConn.DisposeAsync().ConfigureAwait(false);
                await hostServer.DisposeAsync().ConfigureAwait(false);
            };
            return new AgentTransportSession(channel, hello, closeAsync);
        }
        catch
        {
            await guestConn.DisposeAsync().ConfigureAwait(false);
            await hostServer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>模拟连接中断（释放最新一条 guest ARQ 连接；被控端会检测 Close/EOF 并终止运行中作业）。</summary>
    public async Task DropLatestAsync()
    {
        ArqConnection? conn;
        lock (_guestConnections)
        {
            conn = _guestConnections.LastOrDefault();
        }
        if (conn is not null)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<ArqConnection> conns;
        lock (_guestConnections)
        {
            conns = _guestConnections.ToList();
        }
        foreach (var c in conns)
        {
            try
            {
                await c.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}

internal sealed class TestEnvOptions
{
    public bool AgentEnabled { get; set; } = true;
    public bool AdminAllowed { get; set; }
    public bool? ElevatedOverride { get; set; }
    public bool AllowAdminRequest { get; set; }
    public int ConfirmTimeoutMs { get; set; } = 5000;
    public int HostMaxOutputBytes { get; set; } = 1024 * 1024;
    public int HostMaxTimeoutMs { get; set; } = 30_000;
    public int HostCancelGraceMs { get; set; } = 500;
    public int RateLimitPerRequestMinute { get; set; } = 1000;
    public int WsMaxBufferedBytes { get; set; } = 4 * 1024 * 1024;
    public int MaxTotalOutputBufferBytes { get; set; } = 8 * 1024 * 1024;
    public int[] ReconnectBackoffMs { get; set; } = [80, 120];
    public int ReconnectMaxAttempts { get; set; } = 2;
    public bool FreshHistoryOnReconnect { get; set; }
    public int MaxWsConnections { get; set; } = 32;
    public int ConnectDelayMs { get; set; }
    public Func<ExecProcessSpec, ProcessStartInfo>? StartInfoFactory { get; set; }
    public bool PeerSameOwner { get; set; } = true;
    public bool PeerE2e { get; set; } = true;
    public int MaxJobs { get; set; } = 2048;
    public Action<string>? Trace { get; set; }
}

internal sealed class TestEnv : IAsyncDisposable
{
    public required string TempDir { get; init; }
    public required HostSettings HostSettings { get; init; }
    public required MutableHostConfirmPrompt ConfirmPrompt { get; init; }
    public required HostAuditLog HostAudit { get; init; }
    public required HostVisibilityTracker Visibility { get; init; }
    public required HostJobHistory History { get; init; }
    public required LoopbackHostTransport Transport { get; init; }
    public required AgentSettings Settings { get; init; }
    public required AgentTokenStore TokenStore { get; init; }
    public required ControllerAuditSink AuditSink { get; init; }
    public required StubDirectory Directory { get; init; }
    public required JobStore Jobs { get; init; }
    public required AgentSessionPool Pool { get; init; }
    public required AgentApiServer Server { get; init; }
    public required string Token { get; init; }
    public required HttpClient Http { get; init; }

    public string BaseUrl => $"http://127.0.0.1:{Server.Port}";

    public static async Task<TestEnv> StartAsync(TestEnvOptions? options = null)
    {
        options ??= new TestEnvOptions();
        string tempDir = Path.Combine(Path.GetTempPath(), "p2prm-agentit-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);
        var hostSettings = new HostSettings
        {
            HostId = "222222222",
            AgentEnabled = options.AgentEnabled,
            AdminAllowed = options.AdminAllowed,
            ElevatedOverride = options.ElevatedOverride ?? (!OperatingSystem.IsWindows() ? true : (bool?)null),
            ConfirmTimeoutMs = options.ConfirmTimeoutMs,
            MaxOutputBytes = options.HostMaxOutputBytes,
            MaxTimeoutMs = options.HostMaxTimeoutMs,
            CancelGraceMs = options.HostCancelGraceMs,
            AuditDirectory = Path.Combine(tempDir, "host-audit"),
        };
        var prompt = new MutableHostConfirmPrompt();
        var hostAudit = new HostAuditLog(hostSettings.AuditDirectory);
        var visibility = new HostVisibilityTracker();
        var sharedHistory = new HostJobHistory();
        Func<int, HostJobHistory> historyProvider = attempt =>
            options.FreshHistoryOnReconnect && attempt > 1 ? new HostJobHistory() : sharedHistory;
        var transport = new LoopbackHostTransport(hostSettings, prompt, hostAudit, visibility, historyProvider, options.Trace)
        {
            ConnectDelayMs = options.ConnectDelayMs,
            StartInfoFactory = options.StartInfoFactory,
            PeerSameOwner = options.PeerSameOwner,
            PeerE2e = options.PeerE2e,
        };
        var settings = new AgentSettings
        {
            ListenHost = "127.0.0.1",
            ListenPort = 0,
            AllowedDeviceIds = ["222222222"],
            CurrentDeviceId = "111111111",
            MaxConcurrentSessions = 4,
            DefaultTimeoutMs = 5000,
            MaxOutputBytes = 1024 * 1024,
            AllowAdminRequest = options.AllowAdminRequest,
            RateLimitPerRequestMinute = options.RateLimitPerRequestMinute,
            WsMaxBufferedBytes = options.WsMaxBufferedBytes,
            MaxWsConnections = options.MaxWsConnections,
            MaxTotalOutputBufferBytes = options.MaxTotalOutputBufferBytes,
            AuditDirectory = Path.Combine(tempDir, "controller-audit"),
            ReconnectBackoffMs = options.ReconnectBackoffMs,
            ReconnectMaxAttempts = options.ReconnectMaxAttempts,
        };
        var tokenStore = new AgentTokenStore(Path.Combine(tempDir, "agent", "api-token.dat"), new PassThroughProtector());
        var auditSink = new ControllerAuditSink(settings.AuditDirectory);
        var directory = new StubDirectory();
        var jobs = new JobStore(settings.MaxTotalOutputBufferBytes, options.MaxJobs);
        // events sink 在 AgentApiServer 构造后可用；SessionPool 需要 sink，先构造 server? 需要 pool。用延迟代理。
        var eventSink = new DeferredEventSink();
        var pool = new AgentSessionPool(settings, transport, directory, jobs, auditSink, eventSink);
        var server = new AgentApiServer(settings, tokenStore, directory, pool, jobs, auditSink, harnessGateDisabled: true);
        eventSink.Target = server;
        server.Start();
        string token = tokenStore.CurrentToken!;
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var env = new TestEnv
        {
            TempDir = tempDir,
            HostSettings = hostSettings,
            ConfirmPrompt = prompt,
            HostAudit = hostAudit,
            Visibility = visibility,
            History = sharedHistory,
            Transport = transport,
            Settings = settings,
            TokenStore = tokenStore,
            AuditSink = auditSink,
            Directory = directory,
            Jobs = jobs,
            Pool = pool,
            Server = server,
            Token = token,
            Http = http,
        };
        await Task.CompletedTask;
        return env;
    }

    public async Task<(int Status, JsonElement Body)> RequestAsync(HttpMethod method, string path, object? body = null, string? tokenOverride = null, string? rawJson = null)
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (tokenOverride is not null)
        {
            request.Headers.Authorization = tokenOverride.Length == 0
                ? null
                : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokenOverride);
        }
        if (rawJson is not null)
        {
            request.Content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        }
        else if (body is not null)
        {
            string json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        JsonElement element;
        try
        {
            using var doc = JsonDocument.Parse(text);
            element = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            element = JsonDocument.Parse($"{{\"raw\":{JsonSerializer.Serialize(text)}}}").RootElement.Clone();
        }
        return ((int)response.StatusCode, element);
    }

    public async Task<JsonElement> PostJsonAsync(string path, object body)
    {
        var (status, json) = await RequestAsync(HttpMethod.Post, path, body).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            throw new Exception($"POST {path} -> {status}: {json.GetRawText()}");
        }
        return json;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Server.DisposeAsync().ConfigureAwait(false);
            await Pool.DisposeAsync().ConfigureAwait(false);
            Http.Dispose();
        }
        catch
        {
        }
        try
        {
            System.IO.Directory.Delete(TempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class DeferredEventSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }
        public void Publish(string eventName, string? sessionId, string? jobId, object data)
        {
            Target?.Publish(eventName, sessionId, jobId, data);
        }
    }
}

internal sealed class TestWsClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly List<JsonElement> _events = new();
    private readonly object _gate = new();
    private readonly List<(Func<JsonElement, bool> Predicate, TaskCompletionSource<JsonElement> Tcs)> _waiters = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _closed;

    public List<JsonElement> Events
    {
        get { lock (_gate) return _events.ToList(); }
    }

    public int EventCount
    {
        get { lock (_gate) return _events.Count; }
    }

    public ClientWebSocket Socket => _ws;

    public WebSocketCloseStatus? CloseStatus { get; private set; }
    public string? CloseStatusDescription { get; private set; }

    public async Task<bool> WaitClosedAsync(int timeoutMs)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            if (CloseStatus is not null || _ws.State is WebSocketState.Closed or WebSocketState.Aborted)
            {
                return true;
            }
            await Task.Delay(50).ConfigureAwait(false);
            waited += 50;
        }
        return CloseStatus is not null;
    }

    public static async Task<TestWsClient> ConnectAsync(int port, string? headerToken, CancellationToken ct = default)
    {
        var client = new TestWsClient();
        if (!string.IsNullOrEmpty(headerToken))
        {
            client._ws.Options.SetRequestHeader("Authorization", $"Bearer {headerToken}");
        }
        await client._ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/v1/events"), ct).ConfigureAwait(false);
        client._loop = Task.Run(client.ReceiveLoopAsync);
        return client;
    }

    public async Task SendAsync(object message, CancellationToken ct = default)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    public async Task<bool> SendAuthAsync(string token, CancellationToken ct = default)
    {
        await SendAsync(new { type = "auth", token }, ct).ConfigureAwait(false);
        try
        {
            await WaitForAsync(e => e.TryGetProperty("type", out var t) && t.GetString() == "auth_ok", 3000, 0, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<JsonElement> WaitForAsync(Func<JsonElement, bool> predicate, int timeoutMs, int fromIndex = 0, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            for (int i = fromIndex; i < _events.Count; i++)
            {
                if (predicate(_events[i]))
                {
                    return _events[i];
                }
            }
            _waiters.Add((predicate, tcs));
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetException(new TimeoutException("等待 WS 事件超时")));
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.RemoveAll(w => w.Tcs == tcs);
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[16 * 1024];
        var ms = new MemoryStream();
        try
        {
            while (!_cts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await _ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    CloseStatus = result.CloseStatus;
                    CloseStatusDescription = result.CloseStatusDescription;
                    break;
                }
                ms.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }
                byte[] bytes = ms.ToArray();
                ms.SetLength(0);
                JsonElement element;
                try
                {
                    using var doc = JsonDocument.Parse(bytes);
                    element = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }
                Dispatch(element);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Dispatch(JsonElement element)
    {
        lock (_gate)
        {
            _events.Add(element);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                var waiter = _waiters[i];
                try
                {
                    if (waiter.Predicate(element))
                    {
                        waiter.Tcs.TrySetResult(element);
                        _waiters.RemoveAt(i);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(500);
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        _cts.Cancel();
        try
        {
            if (_loop is not null)
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        _ws.Dispose();
        _cts.Dispose();
    }
}
