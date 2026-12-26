using P2PRemote.Transport;

namespace P2PRemote.Session.Input;

/// <summary>
/// 控制端输入控制器：负责控制/观看/暂停闸门、按键与鼠标按键状态跟踪、焦点丢失/切换模式时释放全部按键，
/// 并把合法事件投递到 <see cref="InputSender"/>（移动合并限速、信道 2 发送）。
/// </summary>
public sealed class InputController : IAsyncDisposable
{
    private readonly InputSender _sender;
    private readonly object _gate = new();
    private readonly Dictionary<uint, bool> _pressedKeys = new();
    private readonly HashSet<MouseButton> _pressedButtons = new();
    private readonly HashSet<ushort> _downShortcutModifiers = new();
    private bool _enabled;
    private bool _paused;
    private bool _allowShortcuts = true;
    private int _lastX;
    private int _lastY;

    public InputController(ArqConnection connection, int moveIntervalMs = InputSender.DefaultMoveIntervalMs, Action<string>? log = null)
        : this(new InputChannel(connection), moveIntervalMs, log)
    {
    }

    public InputController(InputChannel channel, int moveIntervalMs = InputSender.DefaultMoveIntervalMs, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _sender = new InputSender(channel, moveIntervalMs);
        _log = log;
    }

    private readonly Action<string>? _log;

    public InputSender Sender => _sender;
    public bool Enabled { get { lock (_gate) { return _enabled; } } }
    public bool Paused { get { lock (_gate) { return _paused; } } }
    public bool IsActive { get { lock (_gate) { return _enabled && !_paused; } } }

    /// <summary>是否转发 Ctrl/Alt/Win 组合键（默认 true）；关闭时 Shift 及普通字符仍可输入。</summary>
    public bool AllowShortcuts
    {
        get { lock (_gate) { return _allowShortcuts; } }
        set { lock (_gate) { _allowShortcuts = value; } }
    }

    public int PressedKeyCount { get { lock (_gate) { return _pressedKeys.Count; } } }
    public int PressedButtonCount { get { lock (_gate) { return _pressedButtons.Count; } } }

    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            changed = _enabled != enabled;
            if (!enabled && _enabled)
            {
                ReleaseAllLocked();
            }
            _enabled = enabled;
        }
        if (changed)
        {
            _log?.Invoke($"[input] 控制闸门: {(enabled ? "开启" : "关闭（仅观看/断开）")}");
        }
    }

    public void SetPaused(bool paused)
    {
        bool changed;
        lock (_gate)
        {
            changed = _paused != paused;
            if (paused && !_paused)
            {
                ReleaseAllLocked();
            }
            _paused = paused;
        }
        if (changed)
        {
            _log?.Invoke($"[input] 控制状态: {(paused ? "已暂停（已释放按下的键鼠）" : "已恢复")}");
        }
    }

    public void SendMouseMove(int x, int y)
    {
        x = Math.Clamp(x, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        y = Math.Clamp(y, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        lock (_gate)
        {
            _lastX = x;
            _lastY = y;
            if (!_enabled || _paused)
            {
                return;
            }
            _sender.Post(InputEvent.MouseMove(x, y));
        }
    }

    public void SendMouseButton(MouseButton button, bool down, int x, int y)
    {
        x = Math.Clamp(x, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        y = Math.Clamp(y, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        lock (_gate)
        {
            _lastX = x;
            _lastY = y;
            if (!_enabled || _paused)
            {
                return;
            }
            if (down)
            {
                _pressedButtons.Add(button);
                _sender.Post(InputEvent.MouseButtonEvent(button, down: true, x, y));
            }
            else if (_pressedButtons.Remove(button))
            {
                _sender.Post(InputEvent.MouseButtonEvent(button, down: false, x, y));
            }
        }
    }

    public void SendMouseWheel(int delta, int x, int y)
    {
        x = Math.Clamp(x, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        y = Math.Clamp(y, InputEvent.MinCoordinate, InputEvent.MaxCoordinate);
        delta = Math.Clamp(delta, -InputEvent.MaxWheelDelta, InputEvent.MaxWheelDelta);
        if (delta == 0)
        {
            return;
        }
        lock (_gate)
        {
            _lastX = x;
            _lastY = y;
            if (!_enabled || _paused)
            {
                return;
            }
            _sender.Post(InputEvent.MouseWheelEvent(delta, x, y));
        }
    }

    public void SendKey(bool down, ushort virtualKey, ushort scanCode, bool extended)
    {
        if (virtualKey == 0 && scanCode == 0)
        {
            return;
        }
        uint keyId = InputEvent.PackKey(scanCode, virtualKey);
        lock (_gate)
        {
            bool modifier = InputKeyMap.IsShortcutModifier(virtualKey);
            if (modifier)
            {
                if (down)
                {
                    _downShortcutModifiers.Add(virtualKey);
                }
                else
                {
                    _downShortcutModifiers.Remove(virtualKey);
                }
            }

            if (!_enabled || _paused)
            {
                return;
            }
            if (!_allowShortcuts)
            {
                if (modifier || _downShortcutModifiers.Count > 0)
                {
                    return;
                }
            }

            if (down)
            {
                _pressedKeys[keyId] = extended;
                _sender.Post(InputEvent.KeyEvent(down: true, virtualKey, scanCode, extended));
            }
            else if (_pressedKeys.Remove(keyId))
            {
                _sender.Post(InputEvent.KeyEvent(down: false, virtualKey, scanCode, extended));
            }
        }
    }

    /// <summary>释放所有已按下的键鼠（焦点丢失、切到仅观看、暂停控制、断开时调用）。</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            ReleaseAllLocked();
        }
    }

    private void ReleaseAllLocked()
    {
        if (_pressedButtons.Count > 0)
        {
            foreach (MouseButton button in _pressedButtons)
            {
                _sender.Post(InputEvent.MouseButtonEvent(button, down: false, _lastX, _lastY));
            }
            _pressedButtons.Clear();
        }
        if (_pressedKeys.Count > 0)
        {
            foreach (var (keyId, extended) in _pressedKeys)
            {
                ushort scan = (ushort)(keyId & 0xFFFF);
                ushort vk = (ushort)(keyId >> 16);
                _sender.Post(InputEvent.KeyEvent(down: false, vk, scan, extended));
            }
            _pressedKeys.Clear();
        }
        _downShortcutModifiers.Clear();
    }

    public Task RunAsync(CancellationToken ct = default) => _sender.RunAsync(ct);

    public Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken ct = default) => _sender.WaitForIdleAsync(timeout, ct);

    public ValueTask DisposeAsync() => _sender.DisposeAsync();
}
