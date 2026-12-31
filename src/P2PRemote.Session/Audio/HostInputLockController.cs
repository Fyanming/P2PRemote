namespace P2PRemote.Session.Audio;

public sealed record InputLockResult(bool Ok, string? Error);

/// <summary>
/// 被控端键鼠锁控制器：包装 <see cref="IHostInputLockPrimitive"/>（Windows 低级钩子），
/// 提供锁定/解锁状态机 + 心跳看门狗：控制端必须周期性 NotifyHeartbeat（host.lock 心跳），
/// 超过 <see cref="watchdogTimeoutMs"/> 无心跳（断连/控制端崩溃）或会话结束（Dispose）时强制释放，
/// 防止把被控端键鼠锁死。看门狗释放经 <see cref="ReleasedByWatchdog"/> 事件上报（host.lock.state）。
/// </summary>
public sealed class HostInputLockController : IDisposable
{
    private readonly IHostInputLockPrimitive _primitive;
    private readonly Action<string>? _log;
    private readonly int _watchdogTimeoutMs;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _watchdogCts = new();
    private long _lastHeartbeatMs;
    private bool _locked;
    private bool _disposed;
    private Task? _watchdogTask;

    public HostInputLockController(
        IHostInputLockPrimitive primitive,
        Action<string>? log = null,
        int watchdogTimeoutMs = 60_000)
    {
        _primitive = primitive;
        _log = log;
        _watchdogTimeoutMs = Math.Max(1000, watchdogTimeoutMs);
        _lastHeartbeatMs = Environment.TickCount64;
    }

    public bool IsLocked
    {
        get { lock (_gate) { return _locked; } }
    }

    public int WatchdogTimeoutMs => _watchdogTimeoutMs;

    /// <summary>看门狗强制释放时触发（参数为原因）；在后台线程触发，订阅方需自行处理线程。</summary>
    public event Action<string>? ReleasedByWatchdog;

    /// <summary>控制端请求锁定；已锁定时幂等成功（心跳/重复请求）。</summary>
    public InputLockResult Lock()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new InputLockResult(false, "被控端会话已结束");
            }
            _lastHeartbeatMs = Environment.TickCount64;
            if (_locked)
            {
                return new InputLockResult(true, null);
            }
            if (!_primitive.TryAcquire(out string? error))
            {
                _log?.Invoke($"[host][lock] 键鼠锁定失败: {error ?? "未知原因"}");
                return new InputLockResult(false, error ?? "安装键鼠拦截失败");
            }
            _locked = true;
            _watchdogTask ??= Task.Run(() => WatchdogLoopAsync(_watchdogCts.Token));
            _log?.Invoke($"[host][lock] 键鼠已锁定: {_primitive.Name}（看门狗 {_watchdogTimeoutMs}ms，心跳中断/会话结束自动释放）");
            return new InputLockResult(true, null);
        }
    }

    /// <summary>控制端心跳（host.lock heartbeat / 任意控制消息刷新）。</summary>
    public void NotifyHeartbeat()
    {
        lock (_gate)
        {
            _lastHeartbeatMs = Environment.TickCount64;
        }
    }

    /// <summary>解锁；未锁定时幂等成功。</summary>
    public InputLockResult Unlock(string? reason = null)
    {
        lock (_gate)
        {
            if (!_locked)
            {
                return new InputLockResult(true, null);
            }
            _locked = false;
            try
            {
                _primitive.Release();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[host][lock] 释放键鼠钩子异常: {ex.Message}");
            }
            _log?.Invoke($"[host][lock] 键鼠已解锁 reason={reason ?? "控制端请求"}");
            return new InputLockResult(true, null);
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        int tickMs = Math.Clamp(_watchdogTimeoutMs / 3, 100, 1000);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(tickMs, ct).ConfigureAwait(false);
                bool released = false;
                lock (_gate)
                {
                    if (_locked && !_disposed && Environment.TickCount64 - _lastHeartbeatMs > _watchdogTimeoutMs)
                    {
                        _locked = false;
                        released = true;
                        try
                        {
                            _primitive.Release();
                        }
                        catch
                        {
                        }
                    }
                }
                if (released)
                {
                    _log?.Invoke($"[host][lock] 心跳超时（>{_watchdogTimeoutMs}ms），看门狗强制释放键鼠锁定");
                    ReleasedByWatchdog?.Invoke("heartbeat_timeout");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        // 看门狗退出前兜底：无论原因，控制器终结即释放
        ForceReleaseQuiet();
    }

    private void ForceReleaseQuiet()
    {
        lock (_gate)
        {
            if (_locked)
            {
                _locked = false;
                try
                {
                    _primitive.Release();
                }
                catch
                {
                }
            }
        }
    }

    public void Dispose()
    {
        bool wasLocked;
        lock (_gate)
        {
            wasLocked = _locked;
            _disposed = true;
        }
        try
        {
            _watchdogCts.Cancel();
        }
        catch
        {
        }
        try
        {
            _watchdogTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
        if (wasLocked)
        {
            _log?.Invoke("[host][lock] 会话结束，强制释放键鼠锁定");
            ReleasedByWatchdog?.Invoke("session_ended");
        }
        ForceReleaseQuiet();
        _watchdogCts.Dispose();
    }
}
