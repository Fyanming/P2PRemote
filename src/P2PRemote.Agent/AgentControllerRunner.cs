using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;

namespace P2PRemote.Agent;

/// <summary>生产控制端（Agent API + 真实会话传输）启动配置。</summary>
public sealed class AgentControllerRunnerOptions
{
    public required AgentSettings Settings { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceSecret { get; init; }
    public required string AccountToken { get; init; }
    public required DeviceIdentity Identity { get; init; }
    public ServerEndpoints? Endpoints { get; init; }
    public IKeyProtector? TokenProtector { get; init; }
    public string? TokenPath { get; init; }
    public Action<string>? Log { get; init; }
    public bool SkipIdentityRegistration { get; init; }
    /// <summary>HARNESS_APPROVAL_REQUIRED 首次接入门控（默认开启；关闭仅用于离线/自动化测试明确配置）。</summary>
    public bool RequireHarnessApproval { get; init; } = true;
    public IHarnessProcessResolver? HarnessResolver { get; init; }
    public string? HarnessAuthPath { get; init; }
    /// <summary>P1-01：与 UI/服务共享的 Harness 授权存储（为空时 runner 自建）。</summary>
    public AgentHarnessAuthStore? HarnessAuthStore { get; init; }
    /// <summary>P2-02：设置持久化回调（PATCH /v1/settings 后调用）。</summary>
    public Action<AgentSettings>? PersistSettings { get; init; }
}

/// <summary>
/// 生产控制端启动编排：真实 Auth 设备目录 + DeviceIdentityRegistrar（/api/meta + 公钥登记退避）
/// + NegotiatorAgentTransport（Punch/PPE1/ARQ 强制 E2E 与同账号）+ AgentSessionPool + AgentApiServer（127.0.0.1:47821）
/// + DPAPI 保护的 Bearer token + 控制端审计。Harness 仅通过本机 HTTP/WS 与本类交互。
/// </summary>
public sealed class AgentControllerRunner : IAsyncDisposable
{
    private readonly AgentControllerRunnerOptions _options;
    private readonly ServerEndpoints _endpoints;
    private readonly AuthClient _auth;
    private readonly DeviceIdentityRegistrar _registrar;
    private readonly AgentTokenStore _tokens;
    private readonly ControllerAuditSink _audit;
    private readonly JobStore _jobs;
    private readonly AuthAccountDeviceDirectory _directory;
    private readonly NegotiatorAgentTransport _transport;
    private readonly DeferredEventSink _events;
    private readonly AgentSessionPool _pool;
    private readonly AgentApiServer _server;
    private readonly AgentHarnessGate? _harnessGate;
    private readonly Action<string>? _log;
    private int _disposed;

    private sealed class DeferredEventSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }

        public void Publish(string eventName, string? sessionId, string? jobId, object data) =>
            Target?.Publish(eventName, sessionId, jobId, data);
    }

    public AgentControllerRunner(AgentControllerRunnerOptions options)
    {
        _options = options;
        _log = options.Log;
        _endpoints = options.Endpoints ?? ServerEndpoints.Default;
        _auth = new AuthClient(_endpoints);
        _registrar = new DeviceIdentityRegistrar(_auth, options.DeviceId, options.DeviceSecret, options.Identity, _log);
        IKeyProtector protector = options.TokenProtector ?? (OperatingSystem.IsWindows()
            ? new DpapiProtector()
            : throw new PlatformNotSupportedException("非 Windows 环境请显式提供 TokenProtector（生产 Windows 使用 DPAPI CurrentUser）"));
        _tokens = new AgentTokenStore(options.TokenPath, protector);
        _audit = new ControllerAuditSink(options.Settings.AuditDirectory);
        _jobs = new JobStore(options.Settings.MaxTotalOutputBufferBytes);
        _directory = new AuthAccountDeviceDirectory(_endpoints, options.AccountToken, options.DeviceId);
        _transport = new NegotiatorAgentTransport(_endpoints, options.DeviceId, options.DeviceSecret, options.Identity, _registrar, _log);
        _events = new DeferredEventSink();
        _pool = new AgentSessionPool(options.Settings, _transport, _directory, _jobs, _audit, _events, _log);
        if (options.RequireHarnessApproval)
        {
            string defaultAuthPath = options.TokenPath is { Length: > 0 }
                ? Path.Combine(Path.GetDirectoryName(options.TokenPath) ?? Path.GetTempPath(), "harness-auth.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2PRemote", "agent", "harness-auth.json");
            string authPath = string.IsNullOrEmpty(options.HarnessAuthPath) ? defaultAuthPath : options.HarnessAuthPath!;
            AgentHarnessAuthStore store = options.HarnessAuthStore ?? new AgentHarnessAuthStore(authPath);
            _harnessGate = new AgentHarnessGate(store, options.Settings.ListenPort, options.HarnessResolver, _audit, currentTokenProvider: () => _tokens.CurrentToken);
        }
        _server = new AgentApiServer(options.Settings, _tokens, _directory, _pool, _jobs, _audit, _log, _harnessGate, options.PersistSettings, harnessGateDisabled: _harnessGate is null && !options.RequireHarnessApproval);
        _events.Target = _server;
    }

    public AgentSettings Settings => _options.Settings;
    public AgentApiServer Server => _server;
    public AgentSessionPool Pool => _pool;
    public JobStore Jobs => _jobs;
    public ControllerAuditSink Audit => _audit;
    public AgentTokenStore TokenStore => _tokens;
    public DeviceIdentityRegistrar Registrar => _registrar;
    public AgentHarnessGate? HarnessGate => _harnessGate;
    public int Port => _server.Port;
    public string Token => _tokens.CurrentToken ?? string.Empty;

    /// <summary>登记设备身份（注册失败/426/TLS 指纹不匹配时 fail-closed），启动本机 API 并生成/加载 token。</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!_options.SkipIdentityRegistration)
        {
            bool ok = await _registrar.RegisterWithBackoffAsync(ct).ConfigureAwait(false);
            if (!ok)
            {
                throw new InvalidOperationException("设备身份登记失败，控制端拒绝启动（fail-closed）");
            }
        }
        // P1-07：端口绑定后、accept 启动前同步 gate.ServerPort，避免 ListenPort=0 启动窗口误解析 Unknown
        _server.Start(port =>
        {
            if (_harnessGate is not null)
            {
                _harnessGate.ServerPort = port;
            }
        });
        if (_harnessGate is not null)
        {
            _harnessGate.ServerPort = _server.Port;
        }
        _log?.Invoke($"[agent-controller] 本机 API 已启动 url=http://127.0.0.1:{_server.Port} device={_options.DeviceId} allowed=[{string.Join(",", _options.Settings.AllowedDeviceIds)}] audit={_options.Settings.AuditDirectory}");
    }

    public string RotateToken() => _server.RotateToken();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _server.DisposeAsync().ConfigureAwait(false);
        await _pool.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        await _directory.DisposeAsync().ConfigureAwait(false);
        await _auth.DisposeAsync().ConfigureAwait(false);
    }
}
