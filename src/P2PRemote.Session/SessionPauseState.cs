namespace P2PRemote.Session;

/// <summary>
/// 会话暂停闸门：远控中更新时暂停视频、输入、剪贴板、文件传输与端口映射；
/// 信道 0 与 ARQ 5s Ping 保活不依赖此闸门，保持运行。
/// </summary>
public sealed class SessionPauseState
{
    private volatile bool _paused;

    public bool IsPaused => _paused;

    public event Action<bool>? Changed;

    public void SetPaused(bool paused)
    {
        if (_paused == paused)
        {
            return;
        }
        _paused = paused;
        try
        {
            Changed?.Invoke(paused);
        }
        catch
        {
        }
    }

    public async ValueTask WaitWhilePausedAsync(CancellationToken ct = default)
    {
        while (_paused)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }
}
