using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Transport;

namespace P2PRemote.Session.Punch;

public sealed record PunchRegistration(IPEndPoint Observed, IPEndPoint Relay);

public sealed record PunchOffer(bool Direct, IPEndPoint? PeerEndPoint, IPEndPoint RelayEndPoint, bool FromPeerMessage = false);

/// <summary>
/// 打洞协调客户端（47.114.87.165 UDP 3478）。使用与应用共享的 <see cref="IDatagramLink"/>，
/// 这样服务端观察到的 NAT 映射就是后续 ARQ 使用的同一端口。
///
/// 注意：服务端源码未入库，以下 JSON 消息与字段为假设协议（archive 记录：上线登记、NAT 映射上报、
/// 两端互发打洞指令、失败下发中继地址、每 10 秒心跳），尚未与线上服务联调。
/// </summary>
public sealed class PunchClient : IAsyncDisposable
{
    private static byte[] ProbeMagic => "PPRB"u8.ToArray();
    private const int ProbeTagLength = 8;

    private readonly IDatagramLink _link;
    private readonly ServerEndpoints _endpoints;
    private readonly string _deviceId;
    private readonly string _token;
    private readonly Channel<JsonDocument> _messages = Channel.CreateUnbounded<JsonDocument>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readTask;
    private readonly Task _heartbeatTask;
    private readonly TaskCompletionSource<bool> _probeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _probeTag;
    private volatile bool _heartbeatEnabled = true;
    private bool _detached;
    private int _disposed;

    public PunchClient(IDatagramLink link, ServerEndpoints endpoints, string deviceId, string token)
    {
        _link = link;
        _endpoints = endpoints;
        _deviceId = deviceId;
        _token = token;
        _link.RemoteEndPoint = endpoints.PunchEndPoint;
        _readTask = Task.Run(ReadLoopAsync);
        _heartbeatTask = Task.Run(HeartbeatLoopAsync);
    }

    public IPEndPoint? ObservedEndPoint { get; private set; }
    public IPEndPoint? RelayEndPoint { get; private set; }

    public async Task<PunchRegistration> RegisterAsync(CancellationToken ct = default)
    {
        await SendJsonAsync(new Dictionary<string, object?>
        {
            ["type"] = "register",
            ["deviceId"] = _deviceId,
            ["token"] = _token,
        }, ct).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            JsonDocument doc = await _messages.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            using (doc)
            {
                var root = doc.RootElement;
                if (GetType(root) == "registered")
                {
                    var observed = ParseEndPoint(GetString(root, "observed")) ?? throw new InvalidDataException("注册响应缺少 observed");
                    IPEndPoint relay = _endpoints.RelayEndPoint;
                    if (root.TryGetProperty("relay", out var relayEl) && relayEl.ValueKind == JsonValueKind.Object)
                    {
                        string? host = GetString(relayEl, "host");
                        int? port = GetInt(relayEl, "port");
                        if (host is not null && port is int p)
                        {
                            relay = new IPEndPoint(IPAddress.Parse(host), p);
                        }
                    }
                    ObservedEndPoint = observed;
                    RelayEndPoint = relay;
                    return new PunchRegistration(observed, relay);
                }
            }
        }
    }

    /// <summary>主动发起方：请求与目标设备打洞，等待服务端下发对端地址或中继兜底地址。</summary>
    public async Task<PunchOffer> RequestPunchAsync(string targetDeviceId, string sessionId, TimeSpan timeout, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var request = new Dictionary<string, object?>
        {
            ["type"] = "punch",
            ["deviceId"] = _deviceId,
            ["token"] = _token,
            ["targetDeviceId"] = targetDeviceId,
            ["sessionId"] = sessionId,
        };

        try
        {
            while (!timeoutCts.IsCancellationRequested)
            {
                await SendJsonAsync(request, timeoutCts.Token).ConfigureAwait(false);
                if (await WaitForOfferAsync(sessionId, targetDeviceId, 500, timeoutCts.Token).ConfigureAwait(false) is { } offer)
                {
                    return offer;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        return new PunchOffer(false, null, RelayEndPoint ?? _endpoints.RelayEndPoint);
    }

    /// <summary>被控方：等待服务端下发对端打洞地址（对端主动发起后由打洞服务推送）。</summary>
    public async Task<PunchOffer> WaitPunchAsync(string sessionId, TimeSpan timeout, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (!timeoutCts.IsCancellationRequested)
            {
                if (await WaitForOfferAsync(sessionId, null, 1000, timeoutCts.Token).ConfigureAwait(false) is { } offer)
                {
                    return offer;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        return new PunchOffer(false, null, RelayEndPoint ?? _endpoints.RelayEndPoint);
    }

    private async Task<PunchOffer?> WaitForOfferAsync(string sessionId, string? targetDeviceId, int pollMs, CancellationToken ct)
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(pollMs);
        while (!pollCts.IsCancellationRequested)
        {
            JsonDocument doc;
            try
            {
                doc = await _messages.Reader.ReadAsync(pollCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            using (doc)
            {
                var root = doc.RootElement;
                string type = GetType(root);
                string? msgSession = GetString(root, "sessionId");
                if (msgSession is not null && msgSession != sessionId)
                {
                    continue;
                }
                if (type is "punch" or "peer")
                {
                    if (targetDeviceId is not null && GetString(root, "fromDeviceId") is { } from && from != targetDeviceId)
                    {
                        continue;
                    }
                    var address = ParseEndPoint(GetString(root, "address") ?? GetString(root, "peer"));
                    if (address is not null)
                    {
                        return new PunchOffer(true, address, RelayEndPoint ?? _endpoints.RelayEndPoint, FromPeerMessage: true);
                    }
                }
                else if (type == "relay")
                {
                    string? host = GetString(root, "host");
                    int? port = GetInt(root, "port");
                    var relay = host is not null && port is int p
                        ? new IPEndPoint(IPAddress.Parse(host), p)
                        : RelayEndPoint ?? _endpoints.RelayEndPoint;
                    return new PunchOffer(false, null, relay);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 在共享链路上向对端地址发送打洞探测包（PPRB + 8 字节会话标签），
    /// 收到对端同标签探测包即认为 NAT 穿透成功。
    /// </summary>
    public async Task<bool> ProbeAsync(IPEndPoint peer, byte[] sessionTag, TimeSpan timeout, CancellationToken ct = default)
    {
        if (sessionTag.Length != ProbeTagLength)
        {
            throw new ArgumentException("会话标签必须为 8 字节", nameof(sessionTag));
        }
        _heartbeatEnabled = false;
        _probeTag = sessionTag.ToArray();
        _link.RemoteEndPoint = peer;

        byte[] probe = new byte[ProbeMagic.Length + ProbeTagLength];
        ProbeMagic.CopyTo(probe, 0);
        sessionTag.CopyTo(probe, ProbeMagic.Length);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (!_probeSeen.Task.IsCompleted)
            {
                await _link.SendAsync(probe, timeoutCts.Token).ConfigureAwait(false);
                var delay = Task.Delay(80, timeoutCts.Token);
                var winner = await Task.WhenAny(_probeSeen.Task, delay).ConfigureAwait(false);
                if (winner == _probeSeen.Task)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        return _probeSeen.Task.IsCompletedSuccessfully;
    }

    /// <summary>移交底层链路给 ARQ 层：停止打洞收发循环与心跳，不释放链路。</summary>
    public async Task DetachLinkAsync()
    {
        if (_detached)
        {
            return;
        }
        _detached = true;
        _heartbeatEnabled = false;
        _cts.Cancel();
        foreach (var task in new[] { _readTask, _heartbeatTask })
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task SendJsonAsync(Dictionary<string, object?> message, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        await _link.SendAsync(payload, ct).ConfigureAwait(false);
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested && _heartbeatEnabled)
            {
                await Task.Delay(10_000, _cts.Token).ConfigureAwait(false);
                if (!_heartbeatEnabled)
                {
                    break;
                }
                await SendJsonAsync(new Dictionary<string, object?>
                {
                    ["type"] = "heartbeat",
                    ["deviceId"] = _deviceId,
                    ["token"] = _token,
                }, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var dg in _link.Incoming.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var span = dg.Data.Span;
                if (span.Length == ProbeMagic.Length + ProbeTagLength && span[..ProbeMagic.Length].SequenceEqual(ProbeMagic))
                {
                    var tag = _probeTag;
                    if (tag is not null && span.Slice(ProbeMagic.Length, ProbeTagLength).SequenceEqual(tag))
                    {
                        _probeSeen.TrySetResult(true);
                    }
                    continue;
                }
                if (span.Length == 0 || span[0] != (byte)'{')
                {
                    continue;
                }
                try
                {
                    var doc = JsonDocument.Parse(dg.Data);
                    _messages.Writer.TryWrite(doc);
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _messages.Writer.TryComplete();
        }
    }

    private static string GetType(JsonElement root) =>
        root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

    private static IPEndPoint? ParseEndPoint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        return IPEndPoint.TryParse(text, out var ep) ? ep : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _heartbeatEnabled = false;
        _cts.Cancel();
        foreach (var task in new[] { _readTask, _heartbeatTask })
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (!_detached)
        {
            await _link.DisposeAsync().ConfigureAwait(false);
        }
        _messages.Writer.TryComplete();
        _probeSeen.TrySetCanceled();
        _cts.Dispose();
    }
}
