using System.Buffers.Binary;
using System.Net;
using System.Threading.Channels;
using P2PRemote.Transport;

namespace P2PRemote.Session.Relay;

/// <summary>
/// 中继链路：把 ARQ 的每个 UDP 数据报再包一层 20 字节中继头，发给中继服务器 8.163.29.60:63187，
/// 由服务端按 16 字节 sessionId 转发给对端。打洞失败或超时后自动使用该链路，ARQ 语义完全不变。
///
/// 注意：服务端源码未入库，中继封装格式为假设协议（magic "RL" + version + type + 16 字节 sessionId），
/// 尚未与线上中继联调。
/// </summary>
public sealed class RelayDatagramLink : IDatagramLink
{
    private const byte Magic0 = (byte)'R';
    private const byte Magic1 = (byte)'L';
    private const byte Version = 1;
    private const byte TypeBind = 1;
    private const byte TypeData = 2;
    private const int HeaderSize = 20; // magic(2)+ver(1)+type(1)+sessionId(16)

    private readonly IDatagramLink _inner;
    private readonly IPEndPoint _relayEndPoint;
    private readonly Guid _sessionId;
    private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private readonly Task _keepAliveTask;
    private readonly bool _ownsInner;
    private int _disposed;

    public RelayDatagramLink(IDatagramLink inner, IPEndPoint relayEndPoint, Guid sessionId, bool ownsInner = true)
    {
        _inner = inner;
        _relayEndPoint = relayEndPoint;
        _sessionId = sessionId;
        _ownsInner = ownsInner;
        _inner.RemoteEndPoint = relayEndPoint;
        _pumpTask = Task.Run(PumpIncomingAsync);
        _keepAliveTask = Task.Run(KeepAliveAsync);
    }

    public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

    /// <summary>中继链路对端固定为服务器，ARQ 不会用收到的源地址覆盖。</summary>
    public EndPoint? RemoteEndPoint
    {
        get => _relayEndPoint;
        set { }
    }

    public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        byte[] wrapped = Wrap(TypeData, datagram.Span);
        await _inner.SendAsync(wrapped, ct).ConfigureAwait(false);
    }

    private byte[] Wrap(byte type, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length];
        packet[0] = Magic0;
        packet[1] = Magic1;
        packet[2] = Version;
        packet[3] = type;
        _sessionId.TryWriteBytes(packet.AsSpan(4, 16));
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    private async Task PumpIncomingAsync()
    {
        try
        {
            await foreach (var dg in _inner.Incoming.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                var span = dg.Data.Span;
                if (span.Length < HeaderSize || span[0] != Magic0 || span[1] != Magic1 || span[2] != Version)
                {
                    continue;
                }
                if (!span.Slice(4, 16).SequenceEqual(_sessionId.ToByteArray()))
                {
                    continue;
                }
                if (span[3] != TypeData)
                {
                    continue;
                }
                byte[] payload = span[HeaderSize..].ToArray();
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

    private async Task KeepAliveAsync()
    {
        byte[] bind = Wrap(TypeBind, ReadOnlySpan<byte>.Empty);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _inner.SendAsync(bind, _cts.Token).ConfigureAwait(false);
                await Task.Delay(10_000, _cts.Token).ConfigureAwait(false);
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
        try
        {
            await _pumpTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        try
        {
            await _keepAliveTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        if (_ownsInner)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        _incoming.Writer.TryComplete();
        _cts.Dispose();
    }
}
