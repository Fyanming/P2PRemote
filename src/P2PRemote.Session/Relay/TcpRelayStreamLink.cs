using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using P2PRemote.Session.Diagnostics;
using P2PRemote.Transport;

namespace P2PRemote.Session.Relay;

/// <summary>
/// TCP 中继流链路：把 TCP 流还原为数据报（IDatagramLink），供 RelayDatagramLink / ARQ 无感复用。
///
/// 线格式（与 relay-server.js TCP 监听实现一致，双向统一 [u16 BE 帧长][帧体] 分帧）：
/// - 上层（RelayDatagramLink）交来的数据报（0x01 注册 / 0x02 数据）整体作为一个帧体发出；
/// - S→C 帧体 0x03 + JSON：原样还原为数据报投给 Incoming（状态解析路径与 UDP 版一致）；
/// - S→C 帧体 0x04 + payload：剥头后把原始 payload 投给 Incoming（对端转发的 ARQ 数据报）。
///
/// socket 断开（EOF/错误）即完成 Incoming 并触发 <see cref="WhenClosed"/>，
/// 上层按现有"断开重试完整清理并重新取票"流程重连；链路对 ARQ 表现为数据报通道结束。
/// </summary>
public sealed class TcpRelayStreamLink : IDatagramLink
{
    private const byte TypeStatus = 0x03;
    private const byte TypeForwardedData = 0x04;

    private readonly IPEndPoint _relayEndPoint;
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly Channel<ReceivedDatagram> _incoming = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _readTask;
    private readonly string _diagRole;
    private readonly string _diagSession;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private int _firstSendLogged;
    private int _firstRecvLogged;
    private int _firstUnknownLogged;
    private int _disposed;

    private TcpRelayStreamLink(Socket socket, IPEndPoint relayEndPoint, string diagRole, string? diagSession)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: false);
        _relayEndPoint = relayEndPoint;
        _diagRole = diagRole;
        _diagSession = diagSession ?? string.Empty;
        _readTask = Task.Run(ReadLoopAsync);
    }

    /// <summary>建立 TCP 连接（带超时预算），禁用 Nagle 降低小包延迟。</summary>
    public static async Task<TcpRelayStreamLink> ConnectAsync(
        IPEndPoint relayEndPoint,
        TimeSpan connectTimeout,
        string diagRole = "controller",
        string? diagSession = null,
        CancellationToken ct = default)
    {
        var socket = new Socket(relayEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(connectTimeout);
        try
        {
            await socket.ConnectAsync(relayEndPoint, cts.Token).ConfigureAwait(false);
            socket.NoDelay = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"TCP 中继连接超时（{(int)connectTimeout.TotalMilliseconds} ms）：{relayEndPoint}");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        DiagnosticLog.Write(diagRole, "relay_tcp_connect", diagSession, null,
            ("relay_tcp_endpoint", relayEndPoint.ToString()),
            ("elapsed_ms", sw.ElapsedMilliseconds));
        return new TcpRelayStreamLink(socket, relayEndPoint, diagRole, diagSession);
    }

    public EndPoint? LocalEndPoint
    {
        get
        {
            try
            {
                return _socket.LocalEndPoint;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>中继链路对端固定为服务器，ARQ 不会用收到的源地址覆盖。</summary>
    public EndPoint? RemoteEndPoint
    {
        get => _relayEndPoint;
        set { }
    }

    public ChannelReader<ReceivedDatagram> Incoming => _incoming.Reader;

    /// <summary>TCP 连接断开（EOF/错误/主动释放）后完成，供上层提前结束就绪等待与回退。</summary>
    public Task WhenClosed => _closed.Task;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        if (datagram.Length > ushort.MaxValue)
        {
            throw new InvalidOperationException($"TCP 中继帧体超长: {datagram.Length}");
        }
        if (Interlocked.Exchange(ref _firstSendLogged, 1) == 0)
        {
            DiagnosticLog.Write(_diagRole, "relay_tcp_data_send_first", _diagSession, null,
                ("relay_tcp_endpoint", _relayEndPoint.ToString()),
                ("payload_bytes", datagram.Length),
                ("elapsed_ms", _sw.ElapsedMilliseconds));
        }
        byte[] frame = new byte[2 + datagram.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)datagram.Length);
        datagram.CopyTo(frame.AsMemory(2));
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        byte[] header = new byte[2];
        byte[] buffer = new byte[ushort.MaxValue];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await ReadExactAsync(header, _cts.Token).ConfigureAwait(false);
                int bodyLength = BinaryPrimitives.ReadUInt16BigEndian(header);
                if (bodyLength == 0)
                {
                    continue;
                }
                if (bodyLength > buffer.Length)
                {
                    throw new InvalidDataException($"TCP 中继帧长非法: {bodyLength}");
                }
                await ReadExactAsync(buffer.AsMemory(0, bodyLength), _cts.Token).ConfigureAwait(false);
                Dispatch(buffer.AsSpan(0, bodyLength));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidDataException)
        {
            if (ex is not ObjectDisposedException)
            {
                DiagnosticLog.Write(_diagRole, "relay_tcp_read_failed", _diagSession, null,
                    ("relay_tcp_endpoint", _relayEndPoint.ToString()),
                    ("error_type", ex.GetType().Name),
                    ("message", DiagnosticMask.SafeText(ex.Message)),
                    ("elapsed_ms", _sw.ElapsedMilliseconds));
            }
        }
        finally
        {
            _incoming.Writer.TryComplete();
            _closed.TrySetResult();
        }
    }

    private void Dispatch(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return;
        }
        byte type = body[0];
        if (type == TypeStatus)
        {
            // 状态帧：原样还原为数据报（0x03 + JSON），RelayDatagramLink 的解析路径与 UDP 版完全一致。
            _incoming.Writer.TryWrite(new ReceivedDatagram(body.ToArray(), _relayEndPoint));
            return;
        }
        if (type == TypeForwardedData)
        {
            // 服务端实现为 0x04 + payload（帧长前缀已保留数据报边界，无内层长度头）。
            ReadOnlySpan<byte> payload = body[1..];
            if (Interlocked.Exchange(ref _firstRecvLogged, 1) == 0)
            {
                DiagnosticLog.Write(_diagRole, "relay_tcp_data_recv_first", _diagSession, null,
                    ("relay_tcp_endpoint", _relayEndPoint.ToString()),
                    ("frame", "0x04"),
                    ("payload_bytes", payload.Length),
                    ("elapsed_ms", _sw.ElapsedMilliseconds));
            }
            _incoming.Writer.TryWrite(new ReceivedDatagram(payload.ToArray(), _relayEndPoint));
            return;
        }
        if (Interlocked.Exchange(ref _firstUnknownLogged, 1) == 0)
        {
            DiagnosticLog.Write(_diagRole, "relay_tcp_unknown_frame", _diagSession, null,
                ("relay_tcp_endpoint", _relayEndPoint.ToString()),
                ("frame", $"0x{type:X2}"),
                ("elapsed_ms", _sw.ElapsedMilliseconds));
        }
    }

    private async Task ReadExactAsync(Memory<byte> target, CancellationToken ct)
    {
        int total = 0;
        while (total < target.Length)
        {
            int read = await _stream.ReadAsync(target[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("TCP 中继连接已关闭（EOF）");
            }
            total += read;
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
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch
        {
        }
        try
        {
            _socket.Close();
        }
        catch
        {
        }
        try
        {
            await _readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        _stream.Dispose();
        _socket.Dispose();
        _sendGate.Dispose();
        _incoming.Writer.TryComplete();
        _closed.TrySetResult();
        _cts.Dispose();
    }
}
