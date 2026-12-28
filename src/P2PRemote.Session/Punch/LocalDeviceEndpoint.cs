using System.Diagnostics;
using System.Net;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Session.Lan;

namespace P2PRemote.Session.Punch;

/// <summary>本机设备端点正忙于会话（被控会话或正在发起连接）时抛出，调用方可提示稍后重试。</summary>
public sealed class DeviceEndpointBusyException : InvalidOperationException
{
    public DeviceEndpointBusyException(string message = "本机正在被远程控制或已有远程会话，请稍后重试")
        : base(message)
    {
    }
}

/// <summary>
/// 单 device_id 进程内唯一常驻端点：一个 UDP socket + 一个常驻 PunchClient（注册/心跳/会话期间保活/退避重注册/unregister）。
/// 被控端监听与同进程控制端发起连接共用同一注册端点，避免临时 socket 覆盖常驻端点（线上 BIND_SOURCE 来源绑定冲突）。
/// 同一时刻只允许一个活动会话（被控或发起），会话结束后释放租约、端点继续常驻注册。
/// </summary>
public sealed class LocalDeviceEndpoint : IAsyncDisposable
{
    private readonly UnifiedUdpTransport _transport;
    private readonly PunchClient _punch;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _gate = new();
    private LanDirectOptions? _lanOptions;
    private Task? _registerTask;
    private int _disposed;

    internal LocalDeviceEndpoint(
        string deviceId,
        string deviceSecret,
        ServerEndpoints endpoints,
        LanDirectOptions? lan,
        Action<string>? log)
    {
        DeviceId = deviceId;
        DeviceSecret = deviceSecret;
        Endpoints = endpoints;
        _lanOptions = lan;
        _log = log;
        _transport = new UnifiedUdpTransport(BuildUdpOptions(deviceId, lan));
        var punchLink = _transport.CreatePunchLink(endpoints.PunchEndPoint);
        _punch = new PunchClient(punchLink, endpoints, deviceId, deviceSecret, log, diagRole: "endpoint");
        _registerTask = Task.Run(() => RegistrationLoopAsync(_cts.Token));
    }

    public string DeviceId { get; }
    public string DeviceSecret { get; }
    public ServerEndpoints Endpoints { get; }
    public UnifiedUdpTransport Transport => _transport;
    public PunchClient Punch => _punch;

    public LanDirectOptions? LanOptions
    {
        get
        {
            lock (_gate)
            {
                return _lanOptions;
            }
        }
    }

    public IPEndPoint LocalEndPoint => _transport.LocalEndPoint;
    public bool IsRegistered => _punch.IsRegistered;
    public bool IsSessionBusy => _sessionGate.CurrentCount == 0;

    internal void MergeLanOptions(LanDirectOptions? lan)
    {
        if (lan is null)
        {
            return;
        }
        lock (_gate)
        {
            // 被控端选项带准入校验器；控制端选项没有。若端点由控制端先创建，被控端接入时升级为带校验器的选项。
            // 双角色共用端点时保留控制端凭据字段（AccountToken/DeviceName），避免被被控端选项覆盖后丢失。
            if (_lanOptions is null)
            {
                _lanOptions = lan;
                return;
            }
            LanDirectOptions existing = _lanOptions;
            LanDirectOptions host = lan.Verifier is not null ? lan : existing;
            LanDirectOptions? client = lan.Verifier is null
                ? lan
                : (existing.Verifier is null ? existing : null);
            string? accountToken = FirstNonEmpty(client?.AccountToken, lan.AccountToken, existing.AccountToken);
            string? deviceName = FirstNonEmpty(client?.DeviceName, lan.DeviceName, existing.DeviceName);
            LanTrustStore? trustStore = lan.TrustStore ?? existing.TrustStore;
            LanPeerCache? cache = lan.Cache ?? existing.Cache;
            bool unchanged = ReferenceEquals(host, existing)
                && string.Equals(accountToken, existing.AccountToken, StringComparison.Ordinal)
                && string.Equals(deviceName, existing.DeviceName, StringComparison.Ordinal)
                && ReferenceEquals(trustStore, existing.TrustStore)
                && ReferenceEquals(cache, existing.Cache);
            if (unchanged)
            {
                return;
            }
            _lanOptions = new LanDirectOptions
            {
                Enabled = host.Enabled,
                Port = host.Port,
                BindAddress = host.BindAddress,
                AdmissionPolicy = host.AdmissionPolicy,
                DiscoveryWindowMs = host.DiscoveryWindowMs,
                AcceptTimeoutMs = host.AcceptTimeoutMs,
                ArqHandshakeTimeoutMs = host.ArqHandshakeTimeoutMs,
                CacheTtl = host.CacheTtl,
                ExtraDiscoveryEndpoints = host.ExtraDiscoveryEndpoints,
                IncludeLoopbackInterfaces = host.IncludeLoopbackInterfaces,
                MulticastLoopback = host.MulticastLoopback,
                ReuseAddress = host.ReuseAddress,
                TrustStore = trustStore,
                Cache = cache,
                Identity = host.Identity,
                AccountToken = accountToken,
                DeviceName = deviceName,
                Verifier = host.Verifier,
            };
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }
        return null;
    }

    private static UnifiedUdpOptions BuildUdpOptions(string deviceId, LanDirectOptions? lan)
    {
        bool lanActive = lan?.Enabled == true && lan.Identity is not null && lan.Identity.DeviceId == deviceId;
        if (!lanActive)
        {
            return new UnifiedUdpOptions
            {
                BindAddress = IPAddress.Any,
                Port = 0,
                EnableLan = false,
                ReuseAddress = true,
            };
        }
        return new UnifiedUdpOptions
        {
            BindAddress = lan!.BindAddress,
            Port = lan.Port,
            EnableLan = true,
            ReuseAddress = lan.ReuseAddress,
            ExclusiveAddressUse = !lan.ReuseAddress,
            MulticastLoopback = lan.MulticastLoopback,
            IncludeLoopbackInterfaces = lan.IncludeLoopbackInterfaces,
            LanPort = lan.Port,
            ExtraDiscoveryEndpoints = lan.ExtraDiscoveryEndpoints,
        };
    }

    private async Task RegistrationLoopAsync(CancellationToken ct)
    {
        int failureDelayMs = 500;
        while (!ct.IsCancellationRequested)
        {
            if (_punch.IsRegistered)
            {
                try
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }
            var sw = Stopwatch.StartNew();
            try
            {
                PunchRegistration registration = await _punch.RegisterAsync(ct).ConfigureAwait(false);
                _log?.Invoke($"[endpoint] 打洞注册成功 device={DeviceId} observed={registration.Observed} local={_transport.LocalEndPoint}");
                DiagnosticLog.Write("endpoint", "endpoint_register_result", null, null,
                    ("device", DiagnosticMask.DeviceId(DeviceId)),
                    ("ok", true),
                    ("observed", registration.Observed.ToString()),
                    ("local_endpoint", _transport.LocalEndPoint.ToString()),
                    ("lan_enabled", _transport.LanEnabled),
                    ("elapsed_ms", sw.ElapsedMilliseconds));
                failureDelayMs = 500;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[endpoint] 打洞注册失败 device={DeviceId}（{failureDelayMs}ms 后重试）: {ex.Message}");
                DiagnosticLog.Write("endpoint", "endpoint_register_result", null, DiagnosticCodes.FromException(ex),
                    ("device", DiagnosticMask.DeviceId(DeviceId)),
                    ("ok", false),
                    ("local_endpoint", _transport.LocalEndPoint.ToString()),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("retry_in_ms", failureDelayMs),
                    ("elapsed_ms", sw.ElapsedMilliseconds));
                try
                {
                    await Task.Delay(failureDelayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                failureDelayMs = Math.Min(failureDelayMs * 2, 5000);
            }
        }
    }

    /// <summary>等待端点完成 Punch 注册（最多 timeout）。</summary>
    public async Task<bool> WaitRegisteredAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_punch.IsRegistered)
        {
            return true;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (!cts.IsCancellationRequested)
            {
                if (_punch.IsRegistered)
                {
                    return true;
                }
                await Task.Delay(50, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        return _punch.IsRegistered;
    }

    public Task<PunchOffer> WaitIncomingAsync(TimeSpan timeout, CancellationToken ct = default)
        => _punch.WaitPunchAsync(timeout, ct);

    public Task<PunchOffer> RequestPunchAsync(string targetDeviceId, TimeSpan timeout, string? ticket, CancellationToken ct = default)
        => _punch.RequestPunchAsync(targetDeviceId, timeout, ticket, ct);

    public Task<bool> ProbeAsync(IPEndPoint peer, byte[] sessionTag, TimeSpan timeout, CancellationToken ct = default)
        => _punch.ProbeAsync(peer, sessionTag, timeout, ct);

    public IDisposable? TryAcquireSession()
    {
        if (_disposed != 0)
        {
            return null;
        }
        return _sessionGate.Wait(0) ? new SessionLease(this) : null;
    }

    public async Task<IDisposable> AcquireSessionAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(LocalDeviceEndpoint));
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _sessionGate.WaitAsync(cts.Token).ConfigureAwait(false);
            return new SessionLease(this);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DeviceEndpointBusyException();
        }
    }

    private void ReleaseSession()
    {
        try
        {
            _sessionGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _log?.Invoke($"[endpoint] 释放设备端点 device={DeviceId}，发送 unregister 并停止心跳");
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        try
        {
            // PunchClient.DisposeAsync 内部会先发送 unregister 再停止心跳/接收。
            await _punch.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        if (_registerTask is not null)
        {
            try
            {
                await _registerTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        _sessionGate.Dispose();
        _cts.Dispose();
    }

    private sealed class SessionLease : IDisposable
    {
        private LocalDeviceEndpoint? _owner;

        public SessionLease(LocalDeviceEndpoint owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            LocalDeviceEndpoint? owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseSession();
        }
    }
}

/// <summary>进程内按 device_id + 服务端端点复用的端点注册表（引用计数，归零时 unregister 并释放 socket）。</summary>
public static class LocalDeviceEndpointRegistry
{
    private sealed class Entry
    {
        public required LocalDeviceEndpoint Endpoint { get; init; }
        public int RefCount;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    private static string KeyOf(string deviceId, ServerEndpoints endpoints) =>
        $"{deviceId}|{endpoints.AuthHost}:{endpoints.AuthPort}|{endpoints.PunchHost}:{endpoints.PunchPort}|{endpoints.RelayHost}:{endpoints.RelayPort}";

    /// <summary>取得（或创建）设备常驻端点并增加引用计数；释放时调用 <see cref="Release"/>。</summary>
    public static LocalDeviceEndpoint Acquire(
        string deviceId,
        string deviceSecret,
        ServerEndpoints endpoints,
        LanDirectOptions? lan = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(deviceSecret))
        {
            throw new ArgumentException("设备凭证不能为空");
        }
        string key = KeyOf(deviceId, endpoints);
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out Entry? entry))
            {
                if (!string.Equals(entry.Endpoint.DeviceSecret, deviceSecret, StringComparison.Ordinal))
                {
                    // 凭证变化（重新绑定设备）：丢弃旧端点重建。
                    entry.RefCount = 0;
                    Entries.Remove(key);
                    _ = DisposeEntryAsync(entry.Endpoint, log);
                }
                else
                {
                    entry.RefCount++;
                    entry.Endpoint.MergeLanOptions(lan);
                    return entry.Endpoint;
                }
            }
            var endpoint = new LocalDeviceEndpoint(deviceId, deviceSecret, endpoints, lan, log);
            Entries[key] = new Entry { Endpoint = endpoint, RefCount = 1 };
            return endpoint;
        }
    }

    public static void Release(LocalDeviceEndpoint? endpoint, Action<string>? log = null)
    {
        if (endpoint is null)
        {
            return;
        }
        string key = KeyOf(endpoint.DeviceId, endpoint.Endpoints);
        LocalDeviceEndpoint? toDispose = null;
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out Entry? entry) || !ReferenceEquals(entry.Endpoint, endpoint))
            {
                return;
            }
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                Entries.Remove(key);
                toDispose = endpoint;
            }
        }
        if (toDispose is not null)
        {
            _ = DisposeEntryAsync(toDispose, log);
        }
    }

    private static async Task DisposeEntryAsync(LocalDeviceEndpoint endpoint, Action<string>? log)
    {
        try
        {
            await endpoint.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[endpoint] 释放端点异常: {ex.Message}");
        }
    }
}
