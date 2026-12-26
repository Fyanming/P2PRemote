namespace P2PRemote.Session;

/// <summary>轻量可重复唤醒信号：每次 Pulse 唤醒所有当前等待者，后续等待者等待下一次 Pulse。</summary>
internal sealed class AsyncPulse
{
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitAsync(CancellationToken ct)
    {
        Task task = Volatile.Read(ref _tcs).Task;
        return task.WaitAsync(ct);
    }

    public void Pulse()
    {
        TaskCompletionSource old = Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        old.TrySetResult();
    }
}
