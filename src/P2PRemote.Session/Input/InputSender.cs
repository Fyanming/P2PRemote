using P2PRemote.Transport;

namespace P2PRemote.Session.Input;

/// <summary>
/// 控制端输入发送队列：非阻塞投递、单后台循环按序经信道 2 发送。
/// 鼠标移动事件合并为最新一条并按 <see cref="MoveIntervalMs"/> 限速；按键/按键抬起/滚轮等事件会先把待发移动刷出以保持顺序。
/// </summary>
public sealed class InputSender : IAsyncDisposable
{
    public const int DefaultMoveIntervalMs = 8; // 约 125Hz
    public const int MaxQueuedEvents = 512;

    private readonly InputChannel _channel;
    private readonly int _moveIntervalMs;
    private readonly object _gate = new();
    private readonly Queue<InputEvent> _events = new();
    private readonly AsyncPulse _pulse = new();
    private InputEvent _pendingMove;
    private bool _hasPendingMove;
    private long _lastMoveSentMs = long.MinValue / 2;
    private long _posted;
    private long _sent;
    private long _coalesced;
    private long _dropped;

    public InputSender(InputChannel channel, int moveIntervalMs = DefaultMoveIntervalMs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        _moveIntervalMs = Math.Clamp(moveIntervalMs, 1, 100);
    }

    public int MoveIntervalMs => _moveIntervalMs;
    public long Posted => Interlocked.Read(ref _posted);
    public long Sent => Interlocked.Read(ref _sent);
    public long Coalesced => Interlocked.Read(ref _coalesced);
    public long Dropped => Interlocked.Read(ref _dropped);

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _events.Count + (_hasPendingMove ? 1 : 0);
            }
        }
    }

    /// <summary>非阻塞投递一条输入事件；格式非法返回 false。</summary>
    public bool Post(InputEvent inputEvent)
    {
        if (!inputEvent.TryValidate(out _))
        {
            return false;
        }
        Interlocked.Increment(ref _posted);
        lock (_gate)
        {
            if (inputEvent.Type == InputEventType.MouseMove)
            {
                if (_events.Count == 0)
                {
                    if (_hasPendingMove)
                    {
                        Interlocked.Increment(ref _coalesced);
                    }
                    _pendingMove = inputEvent;
                    _hasPendingMove = true;
                }
                else
                {
                    // 队列中已有非移动事件时保持严格顺序，不越过它们。
                    EnqueueLocked(inputEvent);
                }
            }
            else
            {
                // 先把待发移动刷到队列尾部，保证“移动到位置 → 点击/按键”的顺序。
                if (_hasPendingMove)
                {
                    _events.Enqueue(_pendingMove);
                    _hasPendingMove = false;
                }
                EnqueueLocked(inputEvent);
            }
        }
        _pulse.Pulse();
        return true;
    }

    private void EnqueueLocked(InputEvent inputEvent)
    {
        if (_events.Count >= MaxQueuedEvents)
        {
            // 极端背压下丢弃最旧事件，避免无限堆积拖垮 UI。
            _events.Dequeue();
            Interlocked.Increment(ref _dropped);
        }
        _events.Enqueue(inputEvent);
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                InputEvent? next = null;
                int delayMs = 0;
                lock (_gate)
                {
                    if (_events.Count > 0)
                    {
                        next = _events.Dequeue();
                        if (next.Value.Type == InputEventType.MouseMove)
                        {
                            // 合并队列中连续移动，只保留最新位置。
                            while (_events.Count > 0 && _events.Peek().Type == InputEventType.MouseMove)
                            {
                                next = _events.Dequeue();
                                Interlocked.Increment(ref _coalesced);
                            }
                        }
                    }
                    else if (_hasPendingMove)
                    {
                        long now = Environment.TickCount64;
                        long due = _lastMoveSentMs + _moveIntervalMs;
                        if (now >= due)
                        {
                            next = _pendingMove;
                            _hasPendingMove = false;
                            _lastMoveSentMs = now;
                        }
                        else
                        {
                            delayMs = (int)Math.Min(due - now, 100);
                        }
                    }
                }

                if (next is InputEvent ev)
                {
                    if (ev.Type == InputEventType.MouseMove)
                    {
                        lock (_gate)
                        {
                            _lastMoveSentMs = Environment.TickCount64;
                        }
                    }
                    try
                    {
                        await _channel.SendAsync(ev, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref _sent);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ConnectionClosedException)
                    {
                        break;
                    }
                    continue;
                }

                if (delayMs > 0)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    delayCts.CancelAfter(delayMs);
                    try
                    {
                        await _pulse.WaitAsync(delayCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // 限速等待到期，回到循环重新判断。
                    }
                }
                else
                {
                    try
                    {
                        await _pulse.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (PendingCount == 0)
            {
                return true;
            }
            try
            {
                await Task.Delay(2, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return PendingCount == 0;
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}
