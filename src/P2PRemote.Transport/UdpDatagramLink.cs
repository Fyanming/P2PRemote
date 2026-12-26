using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace P2PRemote.Transport;

/// <summary>直连 UDP 链路：一个已绑定端口的 Socket + 后台接收循环。</summary>
public sealed class UdpDatagramLink : IDatagramLink
{
    private readonly Socket _socket;
    private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveTask;
    private EndPoint? _remoteEndPoint;
    private int _disposed;

    public UdpDatagramLink(IPEndPoint localEndPoint, IPEndPoint? remoteEndPoint = null, TransportOptions? options = null)
    {
        options ??= new TransportOptions();
        if (localEndPoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            _socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            _socket.DualMode = true;
        }
        else
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        }

        _socket.ReceiveBufferSize = options.SocketReceiveBufferBytes;
        _socket.SendBufferSize = options.SocketSendBufferBytes;
        try
        {
            // Windows 上关闭 SIO_UDP_CONNRESET，避免对端端口不可达时 Receive 抛 ConnectionReset。
            _socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        }
        catch
        {
            // 非 Windows 或平台不支持时忽略。
        }

        try
        {
            _socket.Bind(localEndPoint);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }

        LocalEndPoint = _socket.LocalEndPoint;
        _remoteEndPoint = remoteEndPoint;
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public EndPoint? LocalEndPoint { get; }

    public EndPoint? RemoteEndPoint
    {
        get => Volatile.Read(ref _remoteEndPoint);
        set => Volatile.Write(ref _remoteEndPoint, value);
    }

    public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

    /// <summary>是否丢弃来源地址与已配置 RemoteEndPoint 不一致的数据报（默认 true，降低直连/中继 UDP 注入面；调试可关闭）。</summary>
    public bool FilterByRemoteEndPoint { get; set; } = true;

    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        var remote = Volatile.Read(ref _remoteEndPoint);
        if (remote is null)
        {
            throw new InvalidOperationException("UDP 链路尚未设置对端地址");
        }
        try
        {
            _socket.SendTo(datagram.Span, SocketFlags.None, remote);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
            // UDP 发送失败不抛出：由 ARQ 超时/重传兜底。
        }
        return ValueTask.CompletedTask;
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(2048);
            try
            {
                var result = await _socket.ReceiveFromAsync(
                    buffer.AsMemory(0, 2048),
                    SocketFlags.None,
                    new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0),
                    ct).ConfigureAwait(false);
                int length = result.ReceivedBytes;
                if (length > 0)
                {
                    if (FilterByRemoteEndPoint && Volatile.Read(ref _remoteEndPoint) is IPEndPoint expected &&
                        result.RemoteEndPoint is IPEndPoint actual &&
                        (!expected.Address.Equals(actual.Address) || expected.Port != actual.Port))
                    {
                        continue;
                    }
                    var data = new byte[length];
                    Buffer.BlockCopy(buffer, 0, data, 0, length);
                    _incoming.Writer.TryWrite(new ReceivedDatagram(data, result.RemoteEndPoint));
                }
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
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                // 例如 ICMP 端口不可达 / 报文过大：忽略并继续接收。
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        _incoming.Writer.TryComplete();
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
            _socket.Dispose();
        }
        catch
        {
        }
        try
        {
            await _receiveTask.ConfigureAwait(false);
        }
        catch
        {
        }
        _incoming.Writer.TryComplete();
        _cts.Dispose();
    }
}
