namespace P2PRemote.Session.Input;

/// <summary>控制端鼠标模式：远程=事件直接注入；本地=暂停注入并释放按键；触控=指针事件映射为单指触摸。</summary>
public enum RemoteMouseMode
{
    Remote = 0,
    Local = 1,
    Touch = 2,
}

/// <summary>
/// 触控模式指针映射（WM_POINTER 风格语义）：按下/拖动/抬起 → 左键按下/移动/抬起；
/// 悬停移动与滚轮不注入（触摸无悬停/滚轮语义）；非左键（右/中/X 键）在触控模式丢弃。
/// 触摸事件的绝对坐标语义与鼠标一致（归一化 [0,65535]），被控端仍经信道 2 SendInput 注入。
/// </summary>
public sealed class TouchPointerMapper
{
    private readonly object _gate = new();
    private bool _pointerDown;
    private int _lastX;
    private int _lastY;

    /// <summary>当前指针是否按下（拖动中）。</summary>
    public bool PointerDown
    {
        get { lock (_gate) { return _pointerDown; } }
    }

    /// <summary>映射指针移动：拖动中才产出 MouseMove，悬停返回 null（丢弃）。</summary>
    public InputEvent? MapMove(int x, int y)
    {
        lock (_gate)
        {
            _lastX = x;
            _lastY = y;
            return _pointerDown ? InputEvent.MouseMove(x, y) : null;
        }
    }

    /// <summary>
    /// 映射指针按下/抬起：统一映射为左键单指触摸；右/中/X 键丢弃。
    /// 返回 null 表示该事件不产出注入。
    /// </summary>
    public InputEvent? MapButton(MouseButton button, bool down, int x, int y)
    {
        lock (_gate)
        {
            _lastX = x;
            _lastY = y;
            if (button != MouseButton.Left)
            {
                return null;
            }
            if (down)
            {
                if (_pointerDown)
                {
                    return null; // 重复按下忽略（无多点触控）
                }
                _pointerDown = true;
                return InputEvent.MouseButtonEvent(MouseButton.Left, down: true, x, y);
            }
            if (!_pointerDown)
            {
                return null;
            }
            _pointerDown = false;
            return InputEvent.MouseButtonEvent(MouseButton.Left, down: false, x, y);
        }
    }

    /// <summary>触控模式滚轮不注入（返回 null）。保留方法以显式表达语义。</summary>
    public static InputEvent? MapWheel(int delta, int x, int y) => null;

    /// <summary>模式切换/失焦时释放指针（补发左键抬起，防止卡键）。</summary>
    public InputEvent? Release()
    {
        lock (_gate)
        {
            if (!_pointerDown)
            {
                return null;
            }
            _pointerDown = false;
            return InputEvent.MouseButtonEvent(MouseButton.Left, down: false, _lastX, _lastY);
        }
    }
}
