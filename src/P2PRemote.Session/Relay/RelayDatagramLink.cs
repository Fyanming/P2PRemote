using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Transport;

namespace P2PRemote.Session.Relay;

/// <summary>
/// 中继链路（默认 47.114.87.165 UDP 63187 直连公网；原 8.163.29.60:63187 经 frp，仅作显式覆盖）。
///
/// 服务端真实协议（二进制帧，首字节区分类型）：
/// - 注册/保活: 0x01 + JSON {"session":"...","device":"..."}
///   服务端回 0x03 + JSON {"ok":true,"ready":1|2,"initiator":bool}（按 session 两侧登记顺序分 a/b 侧）
/// - 数据: 0x02 + [2 字节大端 session 长度][session UTF-8][原始 payload]
///   服务端仅在两侧都已登记时转发给对端，转发出去的是原始 payload（不带任何头）。
/// session 由打洞服务在 punch/incoming 中生成（32 位十六进制），两侧必须一致。
/// </summary>
public sealed class RelayDatagramLink : IDatagramLink
{
    private const byte TypeRegister = 0x01;
    private const byte TypeData = 0x02;
    private const byte TypeStatus = 0x03;

    private readonly IDatagramLink _inner;
    private readonly IPEndPoint _relayEndPoint;
    private readonly byte[] _sessionBytes;
    private readonly byte[] _registerPacket;
    private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _pumpTask;
    private readonly Task _registerTask;
    private readonly bool _ownsInner;
    private readonly string _diagRole;
    private readonly string _diagSession;
    private readonly string _maskedDevice;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private int _registerSends;
    private int _firstDataLogged;
    private int _disposed;

    public RelayDatagramLink(IDatagramLink inner, IPEndPoint relayEndPoint, string sessionId, string deviceId, bool ownsInner = true, string diagRole = "controller", string? diagSession = null)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            throw new ArgumentException("sessionId 不能为空", nameof(sessionId));
        }
        _inner = inner;
        _relayEndPoint = relayEndPoint;
        _sessionBytes = Encoding.UTF8.GetBytes(sessionId);
        if (_sessionBytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("sessionId 过长", nameof(sessionId));
        }
        _ownsInner = ownsInner;
        _diagRole = diagRole;
        _diagSession = diagSession ?? sessionId;
        _maskedDevice = DiagnosticMask.DeviceId(deviceId);
        _registerPacket = BuildRegisterPacket(sessionId, deviceId);
        _inner.RemoteEndPoint = relayEndPoint;
        _pumpTask = Task.Run(PumpIncomingAsync);
        _registerTask = Task.Run(RegisterLoopAsync);
    }

    public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

    /// <summary>中继链路对端固定为服务器，ARQ 不会用收到的源地址覆盖。</summary>
    public EndPoint? RemoteEndPoint
    {
        get => _relayEndPoint;
        set { }
    }

    public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

    /// <summary>服务端确认两侧均已登记（ready=2）后完成。</summary>
    public Task Ready => _ready.Task;

    /// <summary>服务端分配的侧别（true=a 侧/initiator）；收到状态响应前为 null。</summary>
    public bool? IsInitiatorSide { get; private set; }

    public async Task WaitReadyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _ready.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待中继会话就绪超时");
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        byte[] wrapped = WrapData(datagram.Span);
        if (Interlocked.Exchange(ref _firstDataLogged, 1) == 0)
        {
            DiagnosticLog.Write(_diagRole, "relay_data_send_first", _diagSession, null,
                ("relay_endpoint", _relayEndPoint.ToString()),
                ("frame", "0x02"),
                ("payload_bytes", datagram.Length),
                ("elapsed_ms", _sw.ElapsedMilliseconds));
        }
        await _inner.SendAsync(wrapped, ct).ConfigureAwait(false);
    }

    private static byte[] BuildRegisterPacket(string sessionId, string deviceId)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["session"] = sessionId,
            ["device"] = deviceId,
        });
        var packet = new byte[1 + json.Length];
        packet[0] = TypeRegister;
        json.CopyTo(packet, 1);
        return packet;
    }

    private byte[] WrapData(ReadOnlySpan<byte> payload)
    {
        int packetSize = 1 + 2 + _sessionBytes.Length + payload.Length;
        var packet = new byte[packetSize];
        packet[0] = TypeData;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1, 2), (ushort)_sessionBytes.Length);
        _sessionBytes.CopyTo(packet.AsSpan(3));
        payload.CopyTo(packet.AsSpan(3 + _sessionBytes.Length));
        return packet;
    }

    private async Task PumpIncomingAsync()
    {
        try
        {
            await foreach (var dg in _inner.Incoming.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (dg.Data.Length >= 2 && dg.Data.Span[0] == TypeStatus &&
                    TryParseStatus(dg.Data[1..], out bool ok, out int ready, out bool initiator))
                {
                    IsInitiatorSide = initiator;
                    DiagnosticLog.Write(_diagRole, "relay_status_recv", _diagSession, null,
                        ("relay_endpoint", _relayEndPoint.ToString()),
                        ("frame", "0x03"),
                        ("ok", ok),
                        ("ready", ready),
                        ("initiator", initiator),
                        ("device", _maskedDevice),
                        ("elapsed_ms", _sw.ElapsedMilliseconds));
                    if (ok && ready >= 2)
                    {
                        _ready.TrySetResult(true);
                        DiagnosticLog.Write(_diagRole, "relay_ready", _diagSession, null,
                            ("relay_endpoint", _relayEndPoint.ToString()),
                            ("initiator_side", initiator),
                            ("register_sends", Volatile.Read(ref _registerSends)),
                            ("elapsed_ms", _sw.ElapsedMilliseconds));
                    }
                    continue;
                }
                byte[] payload = dg.Data.ToArray();
                _incoming.Writer.TryWrite(new ReceivedDatagram(payload, _relayEndPoint));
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
            _incoming.Writer.TryComplete();
        }
    }

    private static bool TryParseStatus(ReadOnlyMemory<byte> json, out bool ok, out int ready, out bool initiator)
    {
        ok = false;
        ready = 0;
        initiator = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (!root.TryGetProperty("ok", out var okEl) ||
                (okEl.ValueKind != JsonValueKind.True && okEl.ValueKind != JsonValueKind.False))
            {
                return false;
            }
            ok = okEl.GetBoolean();
            if (root.TryGetProperty("ready", out var readyEl) && readyEl.TryGetInt32(out int r))
            {
                ready = r;
            }
            if (root.TryGetProperty("initiator", out var initEl) &&
                (initEl.ValueKind == JsonValueKind.True || initEl.ValueKind == JsonValueKind.False))
            {
                initiator = initEl.GetBoolean();
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task RegisterLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _inner.SendAsync(_registerPacket, _cts.Token).ConfigureAwait(false);
                int sends = Interlocked.Increment(ref _registerSends);
                if (sends == 1 || (sends % 10 == 0 && !_ready.Task.IsCompletedSuccessfully))
                {
                    DiagnosticLog.Write(_diagRole, "relay_register_send", _diagSession, null,
                        ("relay_endpoint", _relayEndPoint.ToString()),
                        ("frame", "0x01"),
                        ("send_seq", sends),
                        ("device", _maskedDevice),
                        ("elapsed_ms", _sw.ElapsedMilliseconds));
                }
                // 未就绪时快速重试，避免两侧先后登记时等待过久；就绪后每 10 秒刷新一次保活（服务端空闲超时 120 秒）。
                int delayMs = _ready.Task.IsCompletedSuccessfully ? 10_000 : 500;
                await Task.Delay(delayMs, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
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
        _cts.Cancel();
        foreach (var task in new[] { _pumpTask, _registerTask })
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (_ownsInner)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        _incoming.Writer.TryComplete();
        _ready.TrySetCanceled();
        _cts.Dispose();
    }
}
