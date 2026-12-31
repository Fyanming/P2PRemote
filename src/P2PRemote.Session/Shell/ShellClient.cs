using P2PRemote.Transport;

namespace P2PRemote.Session.Shell;

/// <summary>
/// 远程命令行控制端（mux 信道 4）：shell_open 握手、stdin/resize/kill/close 发送，
/// 接收 stdout/stderr/exited/error 并回调；连接断开时触发 Closed（供 UI 提示）。
/// </summary>
public sealed class ShellClient : IAsyncDisposable
{
    private readonly MuxChannel _channel;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();
    private TaskCompletionSource<ShellOpenResult>? _pendingOpen;
    private int _disposed;

    public ShellClient(ArqConnection connection, ShellClientOptions? options = null, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.Terminal);
        _options = options ?? new ShellClientOptions();
        _log = log;
    }

    private readonly ShellClientOptions _options;

    /// <summary>被控端 stdout 原始字节（UTF-8 解码由 UI 层处理）。</summary>
    public event Action<byte[]>? Stdout;

    /// <summary>被控端 stderr 原始字节。</summary>
    public event Action<byte[]>? Stderr;

    /// <summary>shell 进程退出（退出码）。</summary>
    public event Action<int>? Exited;

    /// <summary>被控端异步错误（errorCode + 描述）。</summary>
    public event Action<string, string>? HostError;

    /// <summary>信道关闭（连接断开/被控端退出），UI 应提示并禁用输入。</summary>
    public event Action? Closed;

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                byte[]? message;
                try
                {
                    message = await _channel.ReceiveAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                if (message is null || message.Length == 0)
                {
                    break;
                }
                HandleMessage(message);
            }
        }
        finally
        {
            FailPendingOpen("shell_closed", "命令行通道已关闭");
            Closed?.Invoke();
        }
    }

    private void HandleMessage(byte[] message)
    {
        if (!ShellWire.TryParse(message, out byte type, out int offset, out int length))
        {
            _log?.Invoke("[ui][shell] 收到非法帧，已丢弃");
            return;
        }
        if (!ShellWire.IsHostToClient(type))
        {
            return;
        }
        ReadOnlySpan<byte> payload = message.AsSpan(offset, length);
        switch (type)
        {
            case ShellWire.MsgStdout:
                Stdout?.Invoke(payload.ToArray());
                break;
            case ShellWire.MsgStderr:
                Stderr?.Invoke(payload.ToArray());
                break;
            case ShellWire.MsgExited:
                if (ShellWire.TryParseExited(payload, out int code))
                {
                    Exited?.Invoke(code);
                }
                break;
            case ShellWire.MsgOpened:
                ShellOpenResult result = ShellWire.TryParseOpened(payload, out ShellOpenResult parsed)
                    ? parsed
                    : new ShellOpenResult { Ok = false, ErrorCode = "protocol_error", Error = "opened 帧解析失败" };
                TaskCompletionSource<ShellOpenResult>? pending;
                lock (_gate)
                {
                    pending = _pendingOpen;
                    _pendingOpen = null;
                }
                pending?.TrySetResult(result);
                break;
            case ShellWire.MsgError:
                string text = ShellWire.ParseError(payload);
                int sep = text.IndexOf(": ", StringComparison.Ordinal);
                if (sep > 0)
                {
                    HostError?.Invoke(text[..sep], text[(sep + 2)..]);
                }
                else
                {
                    HostError?.Invoke("shell_error", text);
                }
                break;
        }
    }

    /// <summary>请求被控端打开 shell；10 秒内等待 opened 回执。</summary>
    public async Task<ShellOpenResult> OpenAsync(int? cols = null, int? rows = null, CancellationToken ct = default)
    {
        var pending = new TaskCompletionSource<ShellOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_pendingOpen is not null)
            {
                throw new ShellException("open_in_progress", "已有 shell_open 在途");
            }
            _pendingOpen = pending;
        }
        try
        {
            await _channel.SendAsync(ShellWire.BuildOpen(cols, rows), ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ShellLimits.OpenTimeoutMs);
            try
            {
                return await pending.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ShellOpenResult { Ok = false, ErrorCode = "timeout", Error = "等待被控端 opened 回执超时" };
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingOpen, pending))
                {
                    _pendingOpen = null;
                }
            }
        }
    }

    private void FailPendingOpen(string code, string message)
    {
        TaskCompletionSource<ShellOpenResult>? pending;
        lock (_gate)
        {
            pending = _pendingOpen;
            _pendingOpen = null;
        }
        pending?.TrySetResult(new ShellOpenResult { Ok = false, ErrorCode = code, Error = message });
    }

    /// <summary>发送输入行（附加换行）；超长按 64 KiB 分片顺序发送。</summary>
    public async ValueTask SendStdinTextAsync(string line, CancellationToken ct = default)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(line);
        if (!line.EndsWith('\n'))
        {
            byte[] withNewline = new byte[bytes.Length + 1];
            bytes.CopyTo(withNewline, 0);
            withNewline[^1] = (byte)'\n';
            bytes = withNewline;
        }
        for (int offset = 0; offset < bytes.Length; offset += ShellLimits.MaxStdinChunkBytes)
        {
            int len = Math.Min(ShellLimits.MaxStdinChunkBytes, bytes.Length - offset);
            await _channel.SendAsync(ShellWire.BuildFrame(ShellWire.MsgStdin, bytes.AsSpan(offset, len)), ct).ConfigureAwait(false);
        }
    }

    public ValueTask SendStdinRawAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (data.Length > ShellLimits.MaxStdinChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(data), "stdin 负载不得超过 64 KiB");
        }
        return _channel.SendAsync(ShellWire.BuildFrame(ShellWire.MsgStdin, data.Span), ct);
    }

    public ValueTask SendResizeAsync(int cols, int rows, CancellationToken ct = default)
    {
        if (cols is < ShellLimits.MinCols or > ShellLimits.MaxCols || rows is < ShellLimits.MinRows or > ShellLimits.MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(cols), $"resize 需在 {ShellLimits.MinCols}x{ShellLimits.MinRows}..{ShellLimits.MaxCols}x{ShellLimits.MaxRows}");
        }
        return _channel.SendAsync(ShellWire.BuildResize(cols, rows), ct);
    }

    public ValueTask SendKillAsync(CancellationToken ct = default) =>
        _channel.SendAsync(ShellWire.BuildFrame(ShellWire.MsgKill, ReadOnlySpan<byte>.Empty), ct);

    public ValueTask SendCloseAsync(CancellationToken ct = default) =>
        _channel.SendAsync(ShellWire.BuildFrame(ShellWire.MsgClose, ReadOnlySpan<byte>.Empty), ct);

    public int MaxUiBufferBytes => _options.MaxUiBufferBytes;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        FailPendingOpen("disposed", "ShellClient 已释放");
        _disposeCts.Dispose();
    }
}
