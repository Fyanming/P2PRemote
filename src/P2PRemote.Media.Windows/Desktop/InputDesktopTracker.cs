using System.Diagnostics;
using System.Runtime.InteropServices;

namespace P2PRemote.Media.Windows.Desktop;

public enum InputDesktopKind
{
    Unavailable = 0,
    Default = 1,
    Winlogon = 2,
    Other = 3,
}

/// <summary>一次 OpenInputDesktop 得到的输入桌面句柄；Dispose 时 CloseDesktop。</summary>
public readonly struct InputDesktopHandle : IDisposable
{
    public IntPtr Handle { get; init; }
    public string Name { get; init; }
    public InputDesktopKind Kind { get; init; }
    public bool SecureDesktop { get; init; }
    public int LastError { get; init; }

    public bool IsValid => Handle != IntPtr.Zero;

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            InputDesktopTracker.CloseDesktop(Handle);
        }
    }
}

/// <summary>
/// 输入桌面跟踪：OpenInputDesktop + GetUserObjectInformationW(UOI_NAME) 识别 Default/Winlogon/UAC 安全桌面。
/// 仅可在交互式控制台会话（Session != 0）使用；调用方负责句柄生命周期（Dispose/CloseDesktop）。
/// </summary>
public static class InputDesktopTracker
{
    public const uint DesktopReadObjects = 0x0001;
    public const uint DesktopWriteObjects = 0x0002;
    public const uint DesktopSwitchDesktop = 0x0100;
    public const int UoiName = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, char[]? pvInfo, int nLength, out int lpnLengthNeeded);

    public static bool TryOpen(out InputDesktopHandle desktop, out int error)
    {
        desktop = default;
        error = 0;
        if (Process.GetCurrentProcess().SessionId == 0)
        {
            error = 5;
            return false;
        }
        IntPtr handle = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop);
        if (handle == IntPtr.Zero)
        {
            int firstError = Marshal.GetLastWin32Error();
            handle = OpenInputDesktop(0, false, DesktopReadObjects | DesktopWriteObjects);
            if (handle == IntPtr.Zero)
            {
                error = Marshal.GetLastWin32Error();
                if (error == 0)
                {
                    error = firstError;
                }
                return false;
            }
        }
        string name = GetDesktopName(handle, out int nameError);
        if (string.IsNullOrEmpty(name))
        {
            CloseDesktop(handle);
            error = nameError != 0 ? nameError : 87;
            return false;
        }
        InputDesktopKind kind = Classify(name);
        desktop = new InputDesktopHandle
        {
            Handle = handle,
            Name = name,
            Kind = kind,
            SecureDesktop = kind == InputDesktopKind.Winlogon,
            LastError = 0,
        };
        return true;
    }

    public static string GetDesktopName(IntPtr handle, out int error)
    {
        error = 0;
        if (handle == IntPtr.Zero)
        {
            return string.Empty;
        }
        char[] buffer = new char[256];
        if (!GetUserObjectInformationW(handle, UoiName, buffer, buffer.Length * sizeof(char), out int needed))
        {
            error = Marshal.GetLastWin32Error();
            return string.Empty;
        }
        int length = Math.Clamp(needed / sizeof(char), 0, buffer.Length);
        if (length > 0 && buffer[length - 1] == '\0')
        {
            length--;
        }
        return new string(buffer, 0, length);
    }

    public static InputDesktopKind Classify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return InputDesktopKind.Unavailable;
        }
        if (string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return InputDesktopKind.Default;
        }
        if (string.Equals(name, "Winlogon", StringComparison.OrdinalIgnoreCase))
        {
            return InputDesktopKind.Winlogon;
        }
        return InputDesktopKind.Other;
    }

    public static string KindToWire(InputDesktopKind kind) => kind switch
    {
        InputDesktopKind.Default => "default",
        InputDesktopKind.Winlogon => "winlogon",
        InputDesktopKind.Other => "other",
        _ => "none",
    };

    public static void CloseDesktop(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            try
            {
                CloseDesktopNative(handle);
            }
            catch
            {
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "CloseDesktop", SetLastError = true)]
    private static extern bool CloseDesktopNative(IntPtr hDesktop);
}

public static class ThreadDesktopNative
{
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetThreadDesktop(IntPtr hDesktop);
}
