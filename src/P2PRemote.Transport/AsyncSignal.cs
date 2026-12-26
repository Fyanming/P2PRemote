namespace P2PRemote.Transport;

/// <summary>
/// 轻量异步唤醒信号：带版本号，避免“检查条件后、注册等待前”发生 Pulse 导致丢失唤醒。
/// </summary>
internal sealed class AsyncSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _version;

    public long Version => Interlocked.Read(ref _version);

    public Task WaitAsync(long seenVersion)
    {
        lock (_gate)
        {
            if (_version != seenVersion)
            {
                return Task.CompletedTask;
            }
            return _tcs.Task;
        }
    }

    public void Pulse()
    {
        TaskCompletionSource old;
        lock (_gate)
        {
            _version++;
            old = _tcs;
            _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
    }
}
