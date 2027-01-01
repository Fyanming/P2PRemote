using System.Net.Sockets;
using P2PRemote.Mobile.Platforms.Android;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;
using P2PRemote.Video;
using DeviceInfo = P2PRemote.Session.Auth.DeviceInfo;

namespace P2PRemote.Mobile.Services;

/// <summary>连接进度（对齐 Windows 端步骤文案）。</summary>
public sealed record MobileConnectProgress(string Step);

/// <summary>
/// 远控连接服务：复用 P2PRemote.Session 控制端协议栈
/// （LocalDeviceEndpoint 常驻端点 → Punch 打洞/Relay 兜底 → ARQ → RemoteSessionController）。
/// </summary>
public sealed class RemoteConnectionService : IAsyncDisposable
{
    private LocalDeviceEndpoint? _endpoint;
    private IDisposable? _endpointLease;
    private ConnectionNegotiator? _negotiator;
    private RemoteSessionController? _controller;
    private IVideoDecoder? _decoder;
    private IVideoRenderer? _renderer;
    private CancellationTokenSource? _sessionCts;
    private Task? _runTask;
    private Task? _inputTask;
    private InputController? _input;
    private readonly Action<string> _log;

    public RemoteConnectionService(Action<string> log)
    {
        _log = log;
    }

    public RemoteSessionController? Controller => _controller;
    public bool IsConnected { get; private set; }

    public string? LastPath { get; private set; }
    public bool SameAccount { get; private set; }

    /// <summary>
    /// 发起连接：LAN 直连优先（同网段 UDP 47820 发现）→ 打洞 → 中继兜底，ARQ 建立。
    /// </summary>
    public async Task ConnectAsync(
        string myDeviceId,
        string myDeviceSecret,
        string targetDeviceId,
        string? connectionPassword,
        string? accountToken,
        IProgress<MobileConnectProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new MobileConnectProgress("正在准备连接…"));
        LanDirectOptions? lanOptions = BuildLanOptions(myDeviceId, accountToken);
        _endpoint = LocalDeviceEndpointRegistry.Acquire(
            myDeviceId, myDeviceSecret, ServerEndpoints.Default, lan: lanOptions, log: _log);
        try
        {
            _endpointLease = await _endpoint.AcquireSessionAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        catch
        {
            LocalDeviceEndpointRegistry.Release(_endpoint, _log);
            _endpoint = null;
            throw;
        }

        _negotiator = new ConnectionNegotiator(
            log: _log,
            lan: lanOptions,
            onProgress: p => progress?.Report(new MobileConnectProgress(p.Detail)),
            relayTransportPreference: RelayTransportPreference.UdpFirst,
            relayEnabled: true);
        try
        {
            progress?.Report(new MobileConnectProgress("正在建立点对点连接…"));
            var conn = await _negotiator.ConnectOnEndpointAsync(
                _endpoint,
                myDeviceId,
                myDeviceSecret,
                targetDeviceId,
                connectionPassword,
                ct).ConfigureAwait(false);
            LastPath = _negotiator.LastPath;
            SameAccount = _negotiator.LastSameOwner ?? true;
            IsConnected = true;
            Connection = conn;
        }
        catch
        {
            await CleanupEndpointAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 构建 LAN 直连选项（对标 Windows 端 BuildLanOptions）：移动端 Wi-Fi 网段默认启用。
    /// </summary>
    private static LanDirectOptions? BuildLanOptions(string deviceId, string? accountToken)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }
        try
        {
            LanIdentity identity = LanIdentity.LoadOrCreate(LanIdentityStore.DefaultPath(), deviceId);
            return new LanDirectOptions
            {
                Enabled = true,
                Port = LanConstants.DefaultPort,
                AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
                Identity = identity,
                TrustStore = LanTrustStore.Shared,
                Cache = LanPeerCache.Shared,
                AccountToken = accountToken,
                DeviceName = Environment.MachineName,
            };
        }
        catch
        {
            return null;
        }
    }

    public ArqConnection? Connection { get; private set; }

    /// <summary>连接建立后启动会话：输入信道 + 解码 + 控制循环。</summary>
    public Task StartSessionAsync(
        AndroidH264Decoder decoder,
        IVideoRenderer renderer,
        string myDeviceId,
        CancellationToken ct)
    {
        var conn = Connection ?? throw new InvalidOperationException("尚未建立连接");
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _sessionCts.Token;

        _decoder = decoder;
        _renderer = renderer;

        _input = new InputController(conn, InputSender.DefaultMoveIntervalMs, _log);
        _inputTask = Task.Run(() => _input.RunAsync(token), CancellationToken.None);

        _controller = new RemoteSessionController(
            conn,
            decoder,
            renderer,
            _log,
            helloTimeout: Timeout.InfiniteTimeSpan,
            agentVersion: "Android/0.1.0");
        _runTask = Task.Run(async () =>
        {
            try
            {
                await _controller.RunAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log($"[mobile] 会话循环异常: {ex.GetType().Name}: {ex.Message}");
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public InputController? Input => _input;

    /// <summary>断开会话。</summary>
    public async Task DisconnectAsync()
    {
        try { _sessionCts?.Cancel(); } catch { }
        if (_runTask is not null)
        {
            try { await _runTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            _runTask = null;
        }
        if (Connection is not null)
        {
            try { await Connection.DisposeAsync().ConfigureAwait(false); } catch { }
            Connection = null;
        }
        await CleanupEndpointAsync().ConfigureAwait(false);
        IsConnected = false;
    }

    private async Task CleanupEndpointAsync()
    {
        if (_endpointLease is not null)
        {
            try { _endpointLease.Dispose(); } catch { }
            _endpointLease = null;
        }
        if (_endpoint is not null)
        {
            LocalDeviceEndpointRegistry.Release(_endpoint, _log);
            _endpoint = null;
        }
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        if (_input is not null)
        {
            await _input.DisposeAsync().ConfigureAwait(false);
        }
        if (_decoder is not null)
        {
            await _decoder.DisposeAsync().ConfigureAwait(false);
        }
        _renderer?.Dispose();
        _sessionCts?.Dispose();
    }
}
