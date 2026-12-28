using P2PRemote.Transport;

namespace P2PRemote.Session.Input;

public sealed class InputHostOptions
{
    /// <summary>主机是否允许远程输入注入（权限开关，默认开启；可由宿主策略关闭）。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>每秒最多注入事件数，防止信道洪泛；超过部分丢弃。</summary>
    public int MaxEventsPerSecond { get; init; } = 4000;

    /// <summary>退出时是否输出汇总统计（仅计数，不包含按键内容）。</summary>
    public bool LogSummary { get; init; } = true;
}

public sealed record InputHostStats
{
    public long EventsReceived { get; init; }
    public long EventsInjected { get; init; }
    public long EventsIgnored { get; init; }
    public long EventsDropped { get; init; }
    public long MalformedMessages { get; init; }
    public long InjectErrors { get; init; }
    public bool InjectorAvailable { get; init; }
    public string? UnavailableReason { get; init; }
    public bool Paused { get; init; }
}

/// <summary>
/// 被控端输入注入会话（mux 信道 2）：接收控制端输入事件并交给 <see cref="IInputInjector"/>。
/// 支持暂停/恢复、权限关闭、消息边界校验与速率限制；日志仅记录状态与计数，绝不记录按键内容/坐标明细。
/// </summary>
public sealed class InputHostSession : IAsyncDisposable
{
    private readonly InputChannel _channel;
    private readonly IInputInjector _injector;
    private readonly InputHostOptions _options;
    private readonly Action<string>? _log;
    private volatile bool _enabled;
    private volatile bool _paused;
    private readonly object _inputStateGate = new();
    private readonly Dictionary<uint, InputEvent> _pressedKeys = new();
    private readonly Dictionary<byte, InputEvent> _pressedButtons = new();
    private long _received;
    private long _injected;
    private long _ignored;
    private long _dropped;
    private long _malformed;
    private long _injectErrors;

    public InputHostSession(
        ArqConnection connection,
        IInputInjector injector,
        InputHostOptions? options = null,
        Action<string>? log = null)
        : this(new InputChannel(connection), injector, options, log)
    {
    }

    public InputHostSession(
        InputChannel channel,
        IInputInjector injector,
        InputHostOptions? options = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(injector);
        _channel = channel;
        _injector = injector;
        _options = options ?? new InputHostOptions();
        _enabled = _options.Enabled;
        _log = log;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            int released = 0;
            lock (_inputStateGate)
            {
                if (_enabled == value)
                {
                    return;
                }
                _enabled = value;
                if (!value)
                {
                    // 权限关闭（如切到仅观看）同样释放已按下键鼠，避免卡键。
                    released = ReleaseInjectedInputsLocked();
                }
            }
            _log?.Invoke($"[host] 输入注入权限: {(value ? "允许" : "拒绝（仅观看/策略关闭）")}" + (released > 0 ? $"（已释放按下键鼠 {released} 个）" : string.Empty));
        }
    }

    public bool Paused
    {
        get => _paused;
        set
        {
            int released = 0;
            lock (_inputStateGate)
            {
                if (_paused == value)
                {
                    return;
                }
                _paused = value;
                if (value)
                {
                    // 暂停时主动释放已注入按键/鼠标键，避免远端来不及发 KeyUp 导致卡键；与注入同一把锁保证无竞态。
                    released = ReleaseInjectedInputsLocked();
                }
            }
            if (value)
            {
                _log?.Invoke($"[host] 输入注入: 已暂停（已释放按下键鼠 {released} 个）");
            }
            else
            {
                _log?.Invoke("[host] 输入注入: 已恢复");
            }
        }
    }

    private int ReleaseInjectedInputsLocked()
    {
        List<InputEvent> releases = new();
        foreach (InputEvent down in _pressedButtons.Values)
        {
            releases.Add(InputEvent.MouseButtonEvent(
                (MouseButton)down.Button, down: false, down.X, down.Y, down.IsVirtualDesktop));
        }
        _pressedButtons.Clear();
        foreach (InputEvent down in _pressedKeys.Values)
        {
            releases.Add(InputEvent.KeyEvent(false, down.VirtualKey, down.ScanCode16, down.IsExtendedKey));
        }
        _pressedKeys.Clear();
        int sent = 0;
        foreach (InputEvent release in releases)
        {
            try
            {
                if (_injector.TryInject(release, out _))
                {
                    sent++;
                }
            }
            catch
            {
            }
        }
        return sent;
    }

    private void TrackInjectedStateLocked(InputEvent evt)
    {
        switch (evt.Type)
        {
            case InputEventType.KeyDown:
                _pressedKeys[evt.ScanCode] = evt;
                break;
            case InputEventType.KeyUp:
                _pressedKeys.Remove(evt.ScanCode);
                break;
            case InputEventType.MouseButton when evt.IsButtonDown:
                _pressedButtons[evt.Button] = evt;
                break;
            case InputEventType.MouseButton:
                _pressedButtons.Remove(evt.Button);
                break;
        }
    }

    public InputHostStats Stats => new()
    {
        EventsReceived = Interlocked.Read(ref _received),
        EventsInjected = Interlocked.Read(ref _injected),
        EventsIgnored = Interlocked.Read(ref _ignored),
        EventsDropped = Interlocked.Read(ref _dropped),
        MalformedMessages = Interlocked.Read(ref _malformed),
        InjectErrors = Interlocked.Read(ref _injectErrors),
        InjectorAvailable = _injector.IsAvailable,
        UnavailableReason = _injector.UnavailableReason,
        Paused = _paused,
    };

    public async Task RunAsync(CancellationToken ct = default)
    {
        bool available = _injector.IsAvailable;
        if (!_enabled)
        {
            _log?.Invoke("[host] 输入注入已禁用（配置/权限）");
        }
        else if (!available)
        {
            _log?.Invoke($"[host] 输入注入不可用: {_injector.UnavailableReason ?? "当前会话不支持"}");
        }
        else
        {
            _log?.Invoke($"[host] 输入注入就绪: {_injector.Name}");
        }

        long rateWindowSecond = Environment.TickCount64 / 1000;
        int rateCount = 0;
        int maxPerSecond = Math.Max(1, _options.MaxEventsPerSecond);
        long lastErrorLogMs = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                InputEvent? inputEvent;
                try
                {
                    inputEvent = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionClosedException)
                {
                    break;
                }
                catch (InvalidDataException)
                {
                    Interlocked.Increment(ref _malformed);
                    continue;
                }
                if (inputEvent is null)
                {
                    break;
                }

                Interlocked.Increment(ref _received);
                if (_paused && (inputEvent.Value.Type is InputEventType.KeyUp
                        || inputEvent.Value.Type is InputEventType.MouseButton && !inputEvent.Value.IsButtonDown))
                {
                    // 晚到 KeyUp/鼠标抬起：暂停时已主动释放；若仍跟踪到对应按下则补发释放，否则忽略（不回放到恢复后）。
                    bool injectedLate = false;
                    lock (_inputStateGate)
                    {
                        bool tracked = inputEvent.Value.Type == InputEventType.KeyUp
                            ? _pressedKeys.Remove(inputEvent.Value.ScanCode)
                            : _pressedButtons.Remove(inputEvent.Value.Button);
                        if (tracked && _injector.IsAvailable)
                        {
                            try
                            {
                                injectedLate = _injector.TryInject(inputEvent.Value, out _);
                            }
                            catch
                            {
                                injectedLate = false;
                            }
                        }
                    }
                    if (injectedLate)
                    {
                        Interlocked.Increment(ref _injected);
                    }
                    else
                    {
                        Interlocked.Increment(ref _ignored);
                    }
                    continue;
                }
                if (!_enabled || _paused || !_injector.IsAvailable)
                {
                    Interlocked.Increment(ref _ignored);
                    continue;
                }

                long nowSecond = Environment.TickCount64 / 1000;
                if (nowSecond != rateWindowSecond)
                {
                    rateWindowSecond = nowSecond;
                    rateCount = 0;
                }
                rateCount++;
                if (rateCount > maxPerSecond)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }

                bool injected = false;
                string? error = null;
                bool skipped = false;
                lock (_inputStateGate)
                {
                    // 与 Paused/Enabled 切换共用锁：暂停释放时不会被并发注入的新按下事件污染。
                    if (_paused || !_enabled || !_injector.IsAvailable)
                    {
                        skipped = true;
                    }
                    else
                    {
                        try
                        {
                            injected = _injector.TryInject(inputEvent.Value, out error);
                        }
                        catch (Exception ex)
                        {
                            injected = false;
                            error = ex.Message;
                        }
                        if (injected)
                        {
                            TrackInjectedStateLocked(inputEvent.Value);
                        }
                    }
                }
                if (skipped)
                {
                    Interlocked.Increment(ref _ignored);
                }
                else if (injected)
                {
                    Interlocked.Increment(ref _injected);
                }
                else
                {
                    Interlocked.Increment(ref _injectErrors);
                    long nowMs = Environment.TickCount64;
                    if (nowMs - lastErrorLogMs >= 2000)
                    {
                        lastErrorLogMs = nowMs;
                        _log?.Invoke($"[host] 输入注入失败（累计 {Interlocked.Read(ref _injectErrors)} 次）: {error ?? "系统拒绝"}");
                    }
                }
            }
        }
        finally
        {
            if (_options.LogSummary)
            {
                _log?.Invoke(
                    $"[host] 输入统计: 收到={Interlocked.Read(ref _received)} 注入={Interlocked.Read(ref _injected)} " +
                    $"忽略={Interlocked.Read(ref _ignored)} 丢弃={Interlocked.Read(ref _dropped)} " +
                    $"非法={Interlocked.Read(ref _malformed)} 失败={Interlocked.Read(ref _injectErrors)}");
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
