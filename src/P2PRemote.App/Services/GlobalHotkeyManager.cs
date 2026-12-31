using System.Runtime.InteropServices;

namespace P2PRemote.App.Services;

/// <summary>
/// 全局热键注册（Windows 专属 RegisterHotKey；非 Windows 平台为空实现，注册调用直接返回 false）。
/// 热键 ID 与动作一一对应；触发时通过 <see cref="Triggered"/>（进程级静态事件）通知订阅方
/// （当前订阅方：远控窗口内的全屏/控制中心等动作映射）。
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    /// <summary>key = 动作名（与设置页 ShortcutKeys 字典一致）。</summary>
    public static event Action<string>? Triggered;

    private const int WmHotkey = 0x0312;
    private const int ModAlt = 0x1;
    private const int ModControl = 0x2;
    private const int ModShift = 0x4;
    private const int ModWin = 0x8;

    private readonly Dictionary<int, string> _registered = new();
    private System.Windows.Interop.HwndSource? _source;
    private readonly bool _isWindows;

    public GlobalHotkeyManager()
    {
        _isWindows = OperatingSystem.IsWindows();
        if (_isWindows)
        {
            _source = System.Windows.Interop.HwndSource.FromHwnd(
                _TryCreateMessageWindow()) ?? throw new InvalidOperationException("全局热键消息窗口创建失败");
            _source.AddHook(WndProc);
        }
    }

    /// <summary>按动作 → 手势字典重建注册（先全部注销）。返回成功注册的动作集合。</summary>
    public IReadOnlyCollection<string> ApplyBindings(IReadOnlyDictionary<string, string> actionToGesture)
    {
        if (!_isWindows)
        {
            return Array.Empty<string>();
        }
        UnregisterAll();
        var ok = new List<string>();
        foreach (var (action, gestureText) in actionToGesture)
        {
            var gesture = P2PRemote.App.Models.ShortcutGesture.Parse(gestureText);
            if (!gesture.IsValid)
            {
                continue;
            }
            if (TryRegister(action, gesture.Ctrl, gesture.Alt, gesture.Shift, gesture.Win, gesture.Key))
            {
                ok.Add(action);
            }
        }
        return ok;
    }

    private bool TryRegister(string action, bool ctrl, bool alt, bool shift, bool win, string key)
    {
        if (!_isWindows || _source is null)
        {
            return false;
        }
        uint mods = 0;
        if (ctrl) { mods |= ModControl; }
        if (alt) { mods |= ModAlt; }
        if (shift) { mods |= ModShift; }
        if (win) { mods |= ModWin; }
        uint vk = VKResolver.Resolve(key);
        if (vk == 0)
        {
            return false;
        }
        int id = action.GetHashCode(StringComparison.Ordinal);
        if (!RegisterHotKey(_source.Handle, id, mods, vk))
        {
            return false;
        }
        _registered[id] = action;
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _registered.TryGetValue(wParam.ToInt32(), out string? action))
        {
            try
            {
                Triggered?.Invoke(action);
            }
            catch
            {
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void UnregisterAll()
    {
        if (!_isWindows || _source is null)
        {
            return;
        }
        foreach (int id in _registered.Keys)
        {
            try
            {
                UnregisterHotKey(_source.Handle, id);
            }
            catch
            {
            }
        }
        _registered.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source?.Dispose();
        _source = null;
    }

    private static IntPtr _TryCreateMessageWindow()
    {
        // WPF Application 已有消息循环；借用一个隐藏窗口句柄承载 WM_HOTKEY。
        var window = new System.Windows.Window
        {
            Width = 0,
            Height = 0,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = System.Windows.WindowStyle.None,
            Visibility = System.Windows.Visibility.Hidden,
            Title = "P2PRemote Hotkey",
        };
        window.Show();
        window.Hide();
        return new System.Windows.Interop.WindowInteropHelper(window).Handle;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>键名 → 虚拟键码（覆盖字母/数字/F1-F24/方向键/常见符号；未识别返回 0）。</summary>
    public static class VKResolver
    {
        public static uint Resolve(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return 0;
            }
            string k = key.Trim();
            if (k.Length == 1)
            {
                char c = char.ToUpperInvariant(k[0]);
                if (c is >= '0' and <= '9' or >= 'A' and <= 'Z')
                {
                    return (uint)c;
                }
                return c switch
                {
                    ';' or ':' => 0xBA,
                    '=' or '+' => 0xBB,
                    ',' or '<' => 0xBC,
                    '-' or '_' => 0xBD,
                    '.' or '>' => 0xBE,
                    '/' or '?' => 0xBF,
                    '`' or '~' => 0xC0,
                    '[' or '{' => 0xDB,
                    '\\' or '|' => 0xDC,
                    ']' or '}' => 0xDD,
                    '\'' or '"' => 0xDE,
                    _ => 0,
                };
            }
            string u = k.ToUpperInvariant();
            if (u.Length is > 1 && u[0] == 'F' && int.TryParse(u[1..], out int f) && f is >= 1 and <= 24)
            {
                return 0x70u + (uint)f - 1;
            }
            return u switch
            {
                "SPACE" or "SPACEBAR" => 0x20,
                "ENTER" or "RETURN" => 0x0D,
                "TAB" => 0x09,
                "ESC" or "ESCAPE" => 0x1B,
                "BACKSPACE" or "BACK" => 0x08,
                "DELETE" or "DEL" => 0x2E,
                "INSERT" or "INS" => 0x2D,
                "HOME" => 0x24,
                "END" => 0x23,
                "PAGEUP" or "PGUP" => 0x21,
                "PAGEDOWN" or "PGDN" => 0x22,
                "LEFT" or "LEFTARROW" or "←" => 0x25,
                "UP" or "UPARROW" or "↑" => 0x26,
                "RIGHT" or "RIGHTARROW" or "→" => 0x27,
                "DOWN" or "DOWNARROW" or "↓" => 0x28,
                _ => 0,
            };
        }
    }
}
