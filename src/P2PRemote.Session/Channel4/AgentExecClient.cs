using P2PRemote.Transport;

namespace P2PRemote.Session.Channel4;

/// <summary>信道 4 传输抽象（真实实现为 MuxChannel 4；测试可用内存通道）。</summary>
public interface IChannel4Channel : IAsyncDisposable
{
    Task SendAsync(Channel4Message message, CancellationToken ct = default);
    Task<byte[]?> ReceiveRawAsync(CancellationToken ct = default);
}

/// <summary>基于 ARQ mux 信道 4 的实现；可持有底层 ArqConnection 并在释放时关闭。</summary>
public sealed class MuxChannel4 : IChannel4Channel
{
    private readonly MuxChannel _channel;
    private readonly ArqConnection? _connection;

    public MuxChannel4(MuxChannel channel, ArqConnection? ownedConnection = null)
    {
        _channel = channel;
        _connection = ownedConnection;
    }

    public MuxChannel MuxChannel => _channel;

    public ValueTask SendBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default) =>
        _channel.SendAsync(bytes, ct);

    public async Task SendAsync(Channel4Message message, CancellationToken ct = default)
    {
        byte[] bytes = Channel4Codec.Serialize(message);
        await _channel.SendAsync(bytes, ct).ConfigureAwait(false);
    }

    public Task<byte[]?> ReceiveRawAsync(CancellationToken ct = default) =>
        _channel.ReceiveAsync(ct).AsTask();

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// 控制端信道 4 作业客户端：负责发送 exec_request / exec_cancel / job_status_query / admin_mode_request，
/// 并在后台接收 Host 消息（agent_hello / exec_waiting_confirm / exec_accepted / exec_output / exec_exit /
/// exec_denied / job_status / admin_mode_result / agent_error）回调给上层。
/// </summary>
public sealed class AgentExecClient : IAsyncDisposable
{
    private readonly IChannel4Channel _channel;
    private readonly Action<Channel4Message> _onMessage;
    private readonly Action<Exception?>? _onClosed;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveTask;
    private int _disposed;

    public AgentExecClient(
        IChannel4Channel channel,
        Action<Channel4Message> onMessage,
        Action<Exception?>? onClosed = null)
    {
        _channel = channel;
        _onMessage = onMessage;
        _onClosed = onClosed;
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public async Task SendAsync(Channel4Message message, CancellationToken ct = default)
    {
        await _channel.SendAsync(message, ct).ConfigureAwait(false);
    }

    public Task SendExecRequestAsync(ExecRequest request, CancellationToken ct = default) => SendAsync(request, ct);

    public Task SendCancelAsync(string jobId, string? reason, CancellationToken ct = default) =>
        SendAsync(new ExecCancel { JobId = jobId, Reason = reason }, ct);

    public Task SendJobStatusQueryAsync(string? jobId, string? idempotencyKey, string? sessionId = null, CancellationToken ct = default) =>
        SendAsync(new JobStatusQuery { JobId = jobId, IdempotencyKey = idempotencyKey, SessionId = sessionId }, ct);

    public Task SendAdminModeRequestAsync(string? reason, CancellationToken ct = default) =>
        SendAsync(new AdminModeRequest { Reason = reason }, ct);

    public bool Completed => _receiveTask.IsCompleted;

    private async Task ReceiveLoopAsync()
    {
        Exception? error = null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                byte[]? raw = await _channel.ReceiveRawAsync(_cts.Token).ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }
                if (!Channel4Codec.TryDeserialize(raw, out Channel4Message? message, out string? parseError) || message is null)
                {
                    _onMessage(new AgentError
                    {
                        Code = parseError == "UNSUPPORTED_PROTOCOL_VERSION"
                            ? Channel4ErrorCodes.Unsupported
                            : Channel4ErrorCodes.InvalidRequest,
                        Message = parseError ?? "无法解析信道 4 消息",
                    });
                    continue;
                }
                try
                {
                    _onMessage(message);
                }
                catch
                {
                    // 上层回调异常不应中断接收循环。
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
            if (_disposed == 0)
            {
                try
                {
                    _onClosed?.Invoke(error);
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        await _channel.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _receiveTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
