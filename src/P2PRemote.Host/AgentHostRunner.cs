using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Text;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;

namespace P2PRemote.Host;

/// <summary>生产 Host runner 配置：真实 Punch → PPE1 → ARQ → 信道 4 → Channel4Server（真实确认/执行/审计/可见性）。</summary>
public sealed class AgentHostRunnerOptions
{
    public required HostSettings HostSettings { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceSecret { get; init; }
    public ServerEndpoints? Endpoints { get; init; }
    public DeviceIdentity? Identity { get; init; }
    public string? IdentityKeyPath { get; init; }
    public IKeyProtector? KeyProtector { get; init; }
    public IHostConfirmPrompt? ConfirmPrompt { get; init; }
    public IHostVisibility? Visibility { get; init; }
    public HostAuditLog? Audit { get; init; }
    public ICommandExecutor? Executor { get; init; }
    public HostJobHistory? History { get; init; }
    public Action<string>? Log { get; init; }
    public bool SkipIdentityRegistration { get; init; }
    /// <summary>P1-02：允许并发服务的 Agent 会话数上限（默认 4）。</summary>
    public int MaxConcurrentSessions { get; init; } = 4;
}

/// <summary>
/// 生产 Host runner（客户端启动编排）：启动时经 Auth /api/meta + /api/device/identity 登记设备身份（失败退避，426 停止），
/// 然后循环调用 ConnectionNegotiator.AcceptWithOfferAsync（Punch 签名 offer + PPE1 握手校验），
/// 将已验证的 offer.SameOwner/E2e 传入 Channel4Server，并注入进程级 HostJobHistory.Shared、真实确认提示、
/// 可见性、审计与执行器。Agent 路径要求 offer.E2e=true（LAN 明文直连会被 fail-closed 拒绝）。
/// </summary>
public sealed class AgentHostRunner : IAsyncDisposable
{
    private readonly AgentHostRunnerOptions _options;
    private readonly ServerEndpoints _endpoints;
    private readonly DeviceIdentity _identity;
    private readonly HostAuditLog _audit;
    private readonly IHostVisibility _visibility;
    private readonly IHostConfirmPrompt _confirmPrompt;
    private readonly ICommandExecutor _executor;
    private readonly HostJobHistory _history;
    private readonly AuthClient _auth;
    private readonly DeviceIdentityRegistrar _registrar;
    private readonly Action<string>? _log;
    private readonly bool _ownsAudit;
    private readonly bool _ownsVisibility;
    private int _disposed;

    public AgentHostRunner(AgentHostRunnerOptions options)
    {
        _options = options;
        if (string.IsNullOrWhiteSpace(options.DeviceId) || string.IsNullOrWhiteSpace(options.DeviceSecret))
        {
            throw new ArgumentException("Host runner 需要 deviceId 与 deviceSecret");
        }
        _endpoints = options.Endpoints ?? ServerEndpoints.Default;
        _identity = options.Identity ?? DeviceIdentityStore.LoadOrCreate(options.IdentityKeyPath, options.KeyProtector);
        _log = options.Log;
        _audit = options.Audit ?? new HostAuditLog(options.HostSettings.AuditDirectory, options.HostSettings.AuditRetentionDays, onWriteError: msg => _log?.Invoke("[host-audit] " + msg));
        _ownsAudit = options.Audit is null;
        _visibility = options.Visibility ?? new ConsoleHostVisibility();
        _ownsVisibility = options.Visibility is null;
        _confirmPrompt = options.ConfirmPrompt ?? new ConsoleHostConfirmPrompt();
        _executor = options.Executor ?? new SystemProcessExecutor(log: _log, cancelGraceMs: options.HostSettings.CancelGraceMs);
        _history = options.History ?? HostJobHistory.Shared;
        if (string.IsNullOrWhiteSpace(options.HostSettings.HostId))
        {
            options.HostSettings.HostId = options.DeviceId;
        }
        _auth = new AuthClient(_endpoints);
        _registrar = new DeviceIdentityRegistrar(_auth, options.DeviceId, options.DeviceSecret, _identity, _log);
    }

    public DeviceIdentity Identity => _identity;
    public DeviceIdentityRegistrar Registrar => _registrar;
    public HostAuditLog Audit => _audit;
    public IHostVisibility Visibility => _visibility;
    public HostJobHistory History => _history;
    public ServerEndpoints Endpoints => _endpoints;
    public bool Registered => _registrar.Registered;
    public int SessionsEstablished => Volatile.Read(ref _sessionsEstablished);
    private int _sessionsEstablished;

    /// <summary>确保设备身份已登记（/api/meta + /api/device/identity 指数退避；426 抛 ClientVersionGateException；TLS 指纹不匹配抛 AuthTlsPinMismatchException）。</summary>
    public async Task<bool> EnsureRegisteredAsync(CancellationToken ct)
    {
        if (_registrar.Registered)
        {
            return true;
        }
        return await _registrar.RegisterWithBackoffAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 运行 Host：身份登记 → 持续 accept 循环（Punch + PPE1）→ 每个入连独立并发运行 Channel4Server（受 MaxConcurrentSessions 限制）。
    /// P1-02：accept 不等待会话结束；会话进行中/真实断线后仍保持注册与监听，第二控制器与重连可立即接入。
    /// </summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        if (!_options.SkipIdentityRegistration)
        {
            bool ok = await EnsureRegisteredAsync(ct).ConfigureAwait(false);
            if (!ok)
            {
                throw new InvalidOperationException("设备身份登记失败，Host 拒绝启动（fail-closed）");
            }
        }
        _log?.Invoke($"[host-agent] 就绪 device={_options.DeviceId} auth={_endpoints.AuthHost}:{_endpoints.AuthPort} punch={_endpoints.PunchHost}:{_endpoints.PunchPort} relay={_endpoints.RelayHost}:{_endpoints.RelayPort} e2eRequired={_endpoints.RequireE2E} historyShared={ReferenceEquals(_history, HostJobHistory.Shared)} maxSessions={Math.Max(1, _options.MaxConcurrentSessions)}");

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _visibility.StopToken);
        var channel = Channel.CreateUnbounded<NegotiatedConnection>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        Task acceptTask = Task.Run(() => AcceptLoopAsync(channel.Writer, runCts.Token), CancellationToken.None);
        using var sessionGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentSessions), Math.Max(1, _options.MaxConcurrentSessions));
        var activeSessions = new List<Task>();
        object sessionsGate = new();
        Exception? fatal = null;
        try
        {
            while (await channel.Reader.WaitToReadAsync(runCts.Token).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out NegotiatedConnection? accepted) && accepted is not null)
                {
                    await sessionGate.WaitAsync(runCts.Token).ConfigureAwait(false);
                    NegotiatedConnection sessionConnection = accepted;
                    Task sessionTask = Task.Run(async () =>
                    {
                        try
                        {
                            await RunSessionAsync(sessionConnection, runCts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            sessionGate.Release();
                        }
                    }, CancellationToken.None);
                    lock (sessionsGate)
                    {
                        activeSessions.Add(sessionTask);
                    }
                    _ = sessionTask.ContinueWith(t =>
                    {
                        lock (sessionsGate)
                        {
                            activeSessions.Remove(t);
                        }
                    }, TaskScheduler.Default);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            fatal = ex;
        }
        finally
        {
            runCts.Cancel();
            channel.Writer.TryComplete();
            // 清理排队但尚未开始的连接
            while (channel.Reader.TryRead(out NegotiatedConnection? queued) && queued is not null)
            {
                try
                {
                    await queued.Connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fatal ??= ex;
            }
            Task[] snapshot;
            lock (sessionsGate)
            {
                snapshot = activeSessions.ToArray();
            }
            if (snapshot.Length > 0)
            {
                try
                {
                    await Task.WhenAll(snapshot).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        if (fatal is not null && !ct.IsCancellationRequested && !_visibility.StopToken.IsCancellationRequested)
        {
            throw fatal;
        }
        if (_visibility.StopToken.IsCancellationRequested)
        {
            _log?.Invoke("[host-agent] 用户已请求立即停止并断开，Host 退出");
        }
    }

    private async Task AcceptLoopAsync(ChannelWriter<NegotiatedConnection> writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_visibility.StopToken.IsCancellationRequested)
        {
            NegotiatedConnection accepted;
            try
            {
                await using var negotiator = new ConnectionNegotiator(_endpoints, new TransportOptions(), _log, _identity);
                accepted = await negotiator.AcceptWithOfferAsync(_options.DeviceId, _options.DeviceSecret, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (_visibility.StopToken.IsCancellationRequested)
            {
                break;
            }
            catch (PeerE2eUnavailableException ex)
            {
                _log?.Invoke($"[host-agent] 拒绝未加密/旧客户端会话: {ex.Message}");
                continue;
            }
            catch (PeerAuthenticationException ex)
            {
                _log?.Invoke($"[host-agent] 对端认证失败，已拒绝本次连接: {ex.Message}");
                continue;
            }
            catch (ClientVersionGateException ex)
            {
                _log?.Invoke($"[host-agent] 客户端版本门控（426）：{ex.Code} {ex.Message}，停止");
                writer.TryComplete(ex);
                return;
            }
            catch (AuthTlsPinMismatchException ex)
            {
                writer.TryComplete(ex);
                return;
            }
            catch (TimeoutException ex)
            {
                _log?.Invoke($"[host-agent] 等待入连超时，继续监听: {ex.Message}");
                continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host-agent] 连接尝试失败（{ex.GetType().Name}: {ex.Message}），稍后重试");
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
            if (!writer.TryWrite(accepted))
            {
                try
                {
                    await accepted.Connection.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
                break;
            }
        }
        writer.TryComplete();
    }

    private async Task RunSessionAsync(NegotiatedConnection accepted, CancellationToken ct)
    {
        PunchOffer offer = accepted.Offer;
        string connectionSessionId = "ses_host_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        string peerDeviceId = string.IsNullOrEmpty(offer.PeerDeviceId) ? "unknown" : offer.PeerDeviceId!;
        string peerFingerprint = string.IsNullOrEmpty(offer.PeerIdentity) ? string.Empty : DeviceIdentity.FingerprintOf(offer.PeerIdentity!);
        Interlocked.Increment(ref _sessionsEstablished);
        _log?.Invoke($"[host-agent] 会话已建立 connectionSession={connectionSessionId} peer={peerDeviceId} sameOwner={offer.SameOwner} e2e={offer.E2e} path={accepted.Path} ppe1={offer.E2e}");
        try
        {
            await using (accepted.Connection)
            {
                await using var server = new Channel4Server(
                    accepted.Connection.GetChannel(MuxChannelIds.Terminal),
                    _options.HostSettings,
                    connectionSessionId,
                    peerDeviceId,
                    peerFingerprint,
                    _executor,
                    _confirmPrompt,
                    _audit,
                    _visibility,
                    _history,
                    log: _log,
                    sameOwner: offer.SameOwner,
                    e2e: offer.E2e);
                await server.RunAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host-agent] 会话异常 connectionSession={connectionSessionId}: {ex.GetType().Name}: {ex.Message}");
        }
        _log?.Invoke($"[host-agent] 会话结束 connectionSession={connectionSessionId}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _auth.DisposeAsync().ConfigureAwait(false);
        if (_ownsAudit)
        {
            // HostAuditLog 无 Dispose；文件写入按需打开/关闭
        }
        if (_ownsVisibility)
        {
            _visibility.Dispose();
        }
    }
}
