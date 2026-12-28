using System.IO;
using System.IO.Pipes;
using System.Threading;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 服务 ↔ 助手命名管道连接封装：帧读写、写入串行化、世代校验、序号与最近接收时间；
/// 不传输设备密钥/密码/token/票据。
/// </summary>
internal sealed class HelperPipeConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _log;
    private readonly uint _expectedGeneration;
    private Task? _readTask;
    private ulong _sequence;
    private long _lastReceivedTicks;
    private int _closed;

    public HelperPipeConnection(Stream stream, uint expectedGeneration, Action<string>? log = null)
    {
        _stream = stream;
        _expectedGeneration = expectedGeneration;
        _log = log;
        _lastReceivedTicks = Environment.TickCount64;
    }

    public event Action<HelperPipeFrame>? FrameReceived;
    public event Action<Exception?>? Closed;

    public uint Generation => _expectedGeneration;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public long LastReceivedMs => Interlocked.Read(ref _lastReceivedTicks);
    public long LastReceivedAgeMs => Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTicks);

    public void StartReadLoop()
    {
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task SendAsync(HelperMessageType type, byte[]? payload = null, ulong requestId = 0,
        HelperPipeFlags flags = HelperPipeFlags.None, CancellationToken ct = default)
    {
        if (IsClosed)
        {
            throw new IOException("助手 IPC 管道已关闭");
        }
        ulong seq = Interlocked.Increment(ref _sequence);
        var frame = new HelperPipeFrame
        {
            Type = type,
            Flags = flags,
            Generation = _expectedGeneration,
            RequestId = requestId,
            Sequence = seq,
            Payload = payload ?? Array.Empty<byte>(),
        };
        await HelperPipeProtocol.WriteFrameAsync(_stream, frame, _writeLock, ct).ConfigureAwait(false);
    }

    public Task SendJsonAsync<T>(HelperMessageType type, T payload, ulong requestId = 0,
        HelperPipeFlags flags = HelperPipeFlags.None, CancellationToken ct = default)
        => SendAsync(type, HelperPipeProtocol.EncodeJson(payload), requestId, flags, ct);

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        Exception? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HelperPipeFrame? frame = await HelperPipeProtocol.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }
                Interlocked.Exchange(ref _lastReceivedTicks, Environment.TickCount64);
                if (frame.Generation != _expectedGeneration)
                {
                    _log?.Invoke($"[ipc] 丢弃世代不匹配帧 type={frame.Type} generation={frame.Generation} 期望={_expectedGeneration}");
                    continue;
                }
                try
                {
                    FrameReceived?.Invoke(frame);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[ipc] 帧处理异常 type={frame.Type}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    Closed?.Invoke(error);
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        try
        {
            if (_stream is PipeStream)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _stream.Dispose();
            }
        }
        catch
        {
        }
        if (_readTask is not null)
        {
            try
            {
                await _readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
