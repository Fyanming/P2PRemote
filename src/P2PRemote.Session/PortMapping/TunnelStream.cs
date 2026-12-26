using System.Net.Sockets;
using P2PRemote.Transport;

namespace P2PRemote.Session.PortMapping;

/// <summary>
/// 单条 TCP 隧穿流：16KiB 分片、256KiB 流窗口、半关闭（EOF）与错误关闭。
/// 两端共用：本地 TCP 读 → 等待发送窗口 → 发数据帧；收到数据帧 → 写本地 TCP → 回窗口额度。
/// </summary>
internal sealed class TunnelStream : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly Socket _socket;
    private readonly Func<int, ReadOnlyMemory<byte>, CancellationToken, ValueTask> _sendDataFrame;
    private readonly Func<PortMappingControl, CancellationToken, ValueTask> _sendControl;
    private readonly Func<TunnelStream, ValueTask>? _onClosed;
    private readonly Action<int>? _onBytesSent;
    private readonly Action<int>? _onBytesReceived;
    private readonly CancellationTokenSource _cts;
    private readonly object _gate = new();
    private readonly AsyncPulse _windowPulse = new();
    private long _availableSendBytes = PortMappingLimits.StreamWindowBytes;
    private bool _closed;
    private bool _localEof;
    private bool _remoteEof;

    public TunnelStream(
        int streamId,
        string mappingId,
        TcpClient client,
        Func<int, ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendDataFrame,
        Func<PortMappingControl, CancellationToken, ValueTask> sendControl,
        Func<TunnelStream, ValueTask>? onClosed,
        Action<int>? onBytesSent,
        Action<int>? onBytesReceived,
        CancellationToken parentCt)
    {
        StreamId = streamId;
        MappingId = mappingId;
        _client = client;
        _socket = client.Client;
        _sendDataFrame = sendDataFrame;
        _sendControl = sendControl;
        _onClosed = onClosed;
        _onBytesSent = onBytesSent;
        _onBytesReceived = onBytesReceived;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
    }

    public int StreamId { get; }
    public string MappingId { get; }
    public CancellationToken CancellationToken => _cts.Token;
    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    public async Task ReadLocalLoopAsync()
    {
        var ct = _cts.Token;
        byte[] buffer = new byte[PortMappingLimits.MaxChunkBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int reserve = await ReserveSendWindowAsync(ct).ConfigureAwait(false);
                if (reserve <= 0)
                {
                    break;
                }
                int n;
                try
                {
                    n = await _socket.ReceiveAsync(buffer.AsMemory(0, reserve), SocketFlags.None, ct).ConfigureAwait(false);
                }
                catch
                {
                    ReleaseSendWindow(reserve);
                    throw;
                }
                if (n <= 0)
                {
                    ReleaseSendWindow(reserve);
                    await SendLocalEofAsync().ConfigureAwait(false);
                    break;
                }
                if (n < reserve)
                {
                    ReleaseSendWindow(reserve - n);
                }
                _onBytesSent?.Invoke(n);
                await _sendDataFrame(StreamId, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
            await CloseLocalAsync(sendClose: true, reason: "error").ConfigureAwait(false);
        }
        catch (ConnectionClosedException)
        {
            await CloseLocalAsync(sendClose: false, reason: "connection").ConfigureAwait(false);
        }
        catch (IOException)
        {
            await CloseLocalAsync(sendClose: true, reason: "error").ConfigureAwait(false);
        }
    }

    public async Task HandleIncomingDataAsync(byte[] frame, int offset, int length, CancellationToken ct)
    {
        if (length <= 0 || length > PortMappingLimits.MaxChunkBytes)
        {
            await CloseLocalAsync(sendClose: true, reason: "protocol").ConfigureAwait(false);
            return;
        }
        try
        {
            await _socket.SendAsync(frame.AsMemory(offset, length), SocketFlags.None, ct).ConfigureAwait(false);
            _onBytesReceived?.Invoke(length);
            int credit = length;
            try
            {
                await _sendControl(new PortMappingControl
                {
                    Type = PortMappingControlTypes.StreamWindow,
                    StreamId = StreamId,
                    Credit = credit,
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ConnectionClosedException)
            {
                await CloseLocalAsync(sendClose: false, reason: "connection").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            await CloseLocalAsync(sendClose: true, reason: "write_error").ConfigureAwait(false);
        }
    }

    public void OnRemoteWindow(int credit)
    {
        if (credit <= 0)
        {
            return;
        }
        lock (_gate)
        {
            _availableSendBytes = Math.Min(PortMappingLimits.StreamWindowBytes, _availableSendBytes + credit);
        }
        _windowPulse.Pulse();
    }

    public async ValueTask HandleRemoteCloseAsync(string? reason)
    {
        bool eof = string.Equals(reason, "eof", StringComparison.Ordinal);
        if (!eof)
        {
            await CloseLocalAsync(sendClose: false, reason: reason ?? "remote_close").ConfigureAwait(false);
            return;
        }

        bool closeNow;
        lock (_gate)
        {
            _remoteEof = true;
            closeNow = _localEof || _closed;
        }
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch
        {
        }
        if (closeNow)
        {
            await CloseLocalAsync(sendClose: false, reason: "eof").ConfigureAwait(false);
        }
    }

    private async Task SendLocalEofAsync()
    {
        bool alreadyClosed;
        bool bothEof;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            alreadyClosed = _localEof;
            _localEof = true;
            bothEof = _remoteEof;
        }
        if (!alreadyClosed)
        {
            try
            {
                await _sendControl(new PortMappingControl
                {
                    Type = PortMappingControlTypes.StreamClose,
                    StreamId = StreamId,
                    Reason = "eof",
                }, _cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        if (bothEof)
        {
            await CloseLocalAsync(sendClose: false, reason: "eof").ConfigureAwait(false);
        }
    }

    private async Task<int> ReserveSendWindowAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_closed)
                {
                    return 0;
                }
                if (_availableSendBytes > 0)
                {
                    int reserve = (int)Math.Min(PortMappingLimits.MaxChunkBytes, _availableSendBytes);
                    _availableSendBytes -= reserve;
                    return reserve;
                }
            }
            await _windowPulse.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void ReleaseSendWindow(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }
        lock (_gate)
        {
            _availableSendBytes = Math.Min(PortMappingLimits.StreamWindowBytes, _availableSendBytes + bytes);
        }
        _windowPulse.Pulse();
    }

    public async Task CloseLocalAsync(bool sendClose, string? reason)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
        }
        _windowPulse.Pulse();
        if (sendClose)
        {
            try
            {
                await _sendControl(new PortMappingControl
                {
                    Type = PortMappingControlTypes.StreamClose,
                    StreamId = StreamId,
                    Reason = reason ?? "close",
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        try
        {
            _cts.Cancel();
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
            _client.Close();
        }
        catch
        {
        }
        if (_onClosed is not null)
        {
            try
            {
                await _onClosed(this).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(CloseLocalAsync(sendClose: false, reason: "dispose"));
    }
}
