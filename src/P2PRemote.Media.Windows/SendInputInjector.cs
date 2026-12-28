using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using P2PRemote.Session.Input;

namespace P2PRemote.Media.Windows;

/// <summary>
/// Windows SendInput 输入注入器。
/// 仅在交互式桌面会话可用：检测进程不在 Session 0、用户交互会话、窗口站可见且可打开输入桌面；
/// 不满足时 IsAvailable=false 并拒绝注入。日志/错误信息不包含按键内容。
/// 鼠标坐标按归一化 [0,65535] 注入；VirtualDesktop 标志对应 MOUSEEVENTF_VIRTUALDESK（多显示器虚拟桌面）。
/// </summary>
public sealed class SendInputInjector : IInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventXDown = 0x0080;
    private const uint MouseEventXUp = 0x0100;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint MouseEventAbsolute = 0x8000;

    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;

    private const uint XButton1 = 0x0001;
    private const uint XButton2 = 0x0002;

    private const uint UoiFlags = 1;
    private const uint WsfVisible = 0x0001;
    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0002;

    private readonly object _gate = new();
    private readonly bool _available;
    private readonly string? _unavailableReason;
    private readonly int _inputSize;
    private readonly List<PressedKey> _pressedKeys = new();
    private readonly HashSet<MouseButton> _pressedButtons = new();
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private int _disposed;

    private readonly record struct PressedKey(ushort VirtualKey, ushort ScanCode, bool Extended);

    public SendInputInjector()
    {
        _inputSize = Marshal.SizeOf<INPUT>();
        _available = CheckAvailability(out _unavailableReason);
    }

    public bool IsAvailable => _available && _disposed == 0;
    public string? UnavailableReason => _unavailableReason;
    public string Name => "Win32 SendInput";

    /// <summary>检查当前进程是否位于可注入的交互式桌面会话（非 Session 0）。</summary>
    public static bool CheckInteractiveDesktop(out string? reason)
    {
        return CheckAvailability(out reason);
    }

    private static bool CheckAvailability(out string? reason)
    {
        try
        {
            int sessionId = Process.GetCurrentProcess().SessionId;
            if (sessionId == 0)
            {
                reason = "进程位于 Session 0（非交互会话），拒绝输入注入";
                return false;
            }
            if (!Environment.UserInteractive)
            {
                reason = "当前进程非交互式用户会话，拒绝输入注入";
                return false;
            }
            IntPtr windowStation = GetProcessWindowStation();
            if (windowStation == IntPtr.Zero)
            {
                reason = "无法获取进程窗口站";
                return false;
            }
            if (!GetUserObjectInformationW(windowStation, UoiFlags, out UserObjectFlags flags, Marshal.SizeOf<UserObjectFlags>(), out _))
            {
                reason = $"无法读取窗口站标志（Win32 {Marshal.GetLastWin32Error()}）";
                return false;
            }
            if ((flags.Flags & WsfVisible) == 0)
            {
                reason = "当前窗口站不可见（非交互桌面）";
                return false;
            }
            IntPtr inputDesktop = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects);
            if (inputDesktop == IntPtr.Zero)
            {
                reason = $"无法打开输入桌面（Win32 {Marshal.GetLastWin32Error()}）";
                return false;
            }
            CloseDesktop(inputDesktop);
            reason = null;
            return true;
        }
        catch (Exception ex)
        {
            reason = $"交互桌面检测失败: {ex.GetType().Name}";
            return false;
        }
    }

    public bool TryInject(in InputEvent inputEvent, out string? error)
    {
        if (!IsAvailable)
        {
            error = _unavailableReason ?? "输入注入不可用";
            return false;
        }
        if (!inputEvent.TryValidate(out string? validationError))
        {
            error = validationError;
            return false;
        }

        lock (_gate)
        {
            if (_disposed != 0)
            {
                error = "注入器已释放";
                return false;
            }
            return inputEvent.Type switch
            {
                InputEventType.MouseMove => InjectMouseMove(inputEvent, out error),
                InputEventType.MouseButton => InjectMouseButton(inputEvent, out error),
                InputEventType.MouseWheel => InjectMouseWheel(inputEvent, out error),
                InputEventType.KeyDown or InputEventType.KeyUp => InjectKey(inputEvent, out error),
                _ => Fail("未知输入事件类型", out error),
            };
        }
    }

    /// <summary>
    /// 释放本地记录的所有已按下按键/鼠标按钮（桌面切换/会话暂停/断线时避免卡键）。
    /// 仅发送抬起事件，不记录按键内容/坐标。
    /// </summary>
    public void ReleasePressed()
    {
        lock (_gate)
        {
            if (_disposed != 0 || !_available)
            {
                _pressedKeys.Clear();
                _pressedButtons.Clear();
                return;
            }
            foreach (PressedKey key in _pressedKeys.ToArray())
            {
                var up = new InputEvent
                {
                    Type = InputEventType.KeyUp,
                    Flags = key.Extended ? InputEventFlags.ExtendedKey : InputEventFlags.None,
                    ScanCode = InputEvent.PackKey(key.ScanCode, key.VirtualKey),
                };
                TrySendRawKey(up);
            }
            foreach (MouseButton button in _pressedButtons.ToArray())
            {
                var up = new InputEvent
                {
                    Type = InputEventType.MouseButton,
                    Button = (byte)button,
                    Flags = 0,
                    X = _lastX == int.MinValue ? 0 : _lastX,
                    Y = _lastY == int.MinValue ? 0 : _lastY,
                };
                TrySendRawButton(up);
            }
            _pressedKeys.Clear();
            _pressedButtons.Clear();
        }
    }

    private void TrySendRawKey(InputEvent ev)
    {
        ushort scan = ev.ScanCode16;
        ushort virtualKey = ev.VirtualKey;
        bool useScanCode = scan != 0;
        bool extended = ev.IsExtendedKey || InputKeyMap.IsExtendedVirtualKey(virtualKey);
        uint flags = 0;
        if (ev.Type == InputEventType.KeyUp)
        {
            flags |= KeyEventKeyUp;
        }
        if (useScanCode)
        {
            flags |= KeyEventScanCode;
        }
        if (extended)
        {
            flags |= KeyEventExtendedKey;
        }
        INPUT input = new()
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = useScanCode ? (ushort)0 : virtualKey,
                    ScanCode = useScanCode ? scan : (ushort)0,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
        SendSingle(in input, out _);
    }

    private void TrySendRawButton(InputEvent ev)
    {
        uint flags;
        uint mouseData = 0;
        switch ((MouseButton)ev.Button)
        {
            case MouseButton.Left: flags = MouseEventLeftUp; break;
            case MouseButton.Right: flags = MouseEventRightUp; break;
            case MouseButton.Middle: flags = MouseEventMiddleUp; break;
            case MouseButton.X1: flags = MouseEventXUp; mouseData = XButton1; break;
            case MouseButton.X2: flags = MouseEventXUp; mouseData = XButton2; break;
            default: return;
        }
        INPUT input = new()
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    MouseData = mouseData,
                    Flags = flags,
                },
            },
        };
        SendSingle(in input, out _);
    }

    private bool InjectMouseMove(in InputEvent ev, out string? error)
    {
        INPUT input = new()
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = ev.X,
                    Dy = ev.Y,
                    MouseData = 0,
                    Flags = MouseEventMove | MouseEventAbsolute | (ev.IsVirtualDesktop ? MouseEventVirtualDesk : 0),
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
        if (!SendSingle(in input, out error))
        {
            return false;
        }
        _lastX = ev.X;
        _lastY = ev.Y;
        return true;
    }

    private bool EnsurePosition(in InputEvent ev, out string? error)
    {
        error = null;
        if (_lastX == ev.X && _lastY == ev.Y)
        {
            return true;
        }
        InputEvent move = InputEvent.MouseMove(ev.X, ev.Y, ev.IsVirtualDesktop);
        return InjectMouseMove(move, out error);
    }

    private bool InjectMouseButton(in InputEvent ev, out string? error)
    {
        if (!EnsurePosition(ev, out error))
        {
            return false;
        }
        bool down = ev.IsButtonDown;
        uint flags;
        uint mouseData = 0;
        switch ((MouseButton)ev.Button)
        {
            case MouseButton.Left:
                flags = down ? MouseEventLeftDown : MouseEventLeftUp;
                break;
            case MouseButton.Right:
                flags = down ? MouseEventRightDown : MouseEventRightUp;
                break;
            case MouseButton.Middle:
                flags = down ? MouseEventMiddleDown : MouseEventMiddleUp;
                break;
            case MouseButton.X1:
                flags = down ? MouseEventXDown : MouseEventXUp;
                mouseData = XButton1;
                break;
            case MouseButton.X2:
                flags = down ? MouseEventXDown : MouseEventXUp;
                mouseData = XButton2;
                break;
            default:
                return Fail($"非法鼠标按键: {ev.Button}", out error);
        }
        INPUT input = new()
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = 0,
                    Dy = 0,
                    MouseData = mouseData,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
        bool ok = SendSingle(in input, out error);
        if (ok)
        {
            if (down)
            {
                _pressedButtons.Add((MouseButton)ev.Button);
            }
            else
            {
                _pressedButtons.Remove((MouseButton)ev.Button);
            }
        }
        return ok;
    }

    private bool InjectMouseWheel(in InputEvent ev, out string? error)
    {
        if (!EnsurePosition(ev, out error))
        {
            return false;
        }
        INPUT input = new()
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = 0,
                    Dy = 0,
                    MouseData = unchecked((uint)ev.WheelDelta),
                    Flags = MouseEventWheel,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
        return SendSingle(in input, out error);
    }

    private bool InjectKey(in InputEvent ev, out string? error)
    {
        ushort scan = ev.ScanCode16;
        ushort virtualKey = ev.VirtualKey;
        // 扫描码注入可让系统按当前键盘布局生成正确的 VK/WM_CHAR；仅在缺少扫描码时使用虚拟键码。
        bool useScanCode = scan != 0;
        bool extended = ev.IsExtendedKey || InputKeyMap.IsExtendedVirtualKey(virtualKey);
        uint flags = 0;
        if (ev.Type == InputEventType.KeyUp)
        {
            flags |= KeyEventKeyUp;
        }
        if (useScanCode)
        {
            flags |= KeyEventScanCode;
        }
        if (extended)
        {
            flags |= KeyEventExtendedKey;
        }
        INPUT input = new()
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = useScanCode ? (ushort)0 : virtualKey,
                    ScanCode = useScanCode ? scan : (ushort)0,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero,
                },
            },
        };
        bool ok = SendSingle(in input, out error);
        if (ok)
        {
            var pressed = new PressedKey(virtualKey, scan, extended);
            if (ev.Type == InputEventType.KeyDown)
            {
                if (!_pressedKeys.Contains(pressed))
                {
                    _pressedKeys.Add(pressed);
                }
            }
            else
            {
                _pressedKeys.Remove(pressed);
            }
        }
        return ok;
    }

    private bool SendSingle(in INPUT input, out string? error)
    {
        INPUT[] inputs = { input };
        uint sent = SendInput(1, inputs, _inputSize);
        if (sent != 1)
        {
            int code = Marshal.GetLastWin32Error();
            string message = code != 0 ? new Win32Exception(code).Message : "SendInput 被拒绝";
            return Fail($"SendInput 失败（Win32 {code}: {message}）", out error);
        }
        error = null;
        return true;
    }

    private static bool Fail(string message, out string? error)
    {
        error = message;
        return false;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;

        [FieldOffset(0)]
        public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Message;
        public ushort ParamLow;
        public ushort ParamHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserObjectFlags
    {
        public int Inherit;
        public int Reserved;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, uint nIndex, out UserObjectFlags pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
