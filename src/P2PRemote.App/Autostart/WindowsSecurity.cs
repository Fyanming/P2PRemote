using System.Diagnostics;
using System.Runtime.InteropServices;

namespace P2PRemote.App.Autostart;

/// <summary>Windows 进程/令牌校验工具：确认对端为 NT AUTHORITY\SYSTEM 且位于预期会话，不记录/传输任何凭据。</summary>
internal static class WindowsSecurity
{
    public const int TokenQuery = 0x0008;
    public const int TokenUser = 1;
    public const int ProcessQueryLimitedInformation = 0x1000;
    public const string SystemSid = "S-1-5-18";
    public const string AdministratorsSid = "S-1-5-32-544";

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenUserInfo
    {
        public SidAndAttributes User;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int infoClass, IntPtr info, int infoLength, out int returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static string? GetProcessSidString(int pid, out int win32Error)
    {
        win32Error = 0;
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            win32Error = Marshal.GetLastWin32Error();
            return null;
        }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out IntPtr token))
            {
                win32Error = Marshal.GetLastWin32Error();
                return null;
            }
            try
            {
                return GetTokenSidString(token, out win32Error);
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static string? GetCurrentProcessSidString(out int win32Error)
    {
        win32Error = 0;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TokenQuery, out IntPtr token))
        {
            win32Error = Marshal.GetLastWin32Error();
            return null;
        }
        try
        {
            return GetTokenSidString(token, out win32Error);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static string? GetTokenSidString(IntPtr token, out int win32Error)
    {
        win32Error = 0;
        GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out int needed);
        int firstError = Marshal.GetLastWin32Error();
        if (needed <= 0)
        {
            win32Error = firstError;
            return null;
        }
        IntPtr buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, TokenUser, buffer, needed, out _))
            {
                win32Error = Marshal.GetLastWin32Error();
                return null;
            }
            var info = Marshal.PtrToStructure<TokenUserInfo>(buffer);
            if (info.User.Sid == IntPtr.Zero)
            {
                win32Error = 1337;
                return null;
            }
            if (!ConvertSidToStringSidW(info.User.Sid, out IntPtr sidString))
            {
                win32Error = Marshal.GetLastWin32Error();
                return null;
            }
            try
            {
                return Marshal.PtrToStringUni(sidString);
            }
            finally
            {
                LocalFree(sidString);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool VerifySystemProcess(int pid, int expectedSessionId, out string? error)
    {
        error = null;
        if (pid <= 0)
        {
            error = "PID 无效";
            return false;
        }
        try
        {
            Process process = Process.GetProcessById(pid);
            if (expectedSessionId >= 0 && process.SessionId != expectedSessionId)
            {
                error = $"PID {pid} 会话不匹配: {process.SessionId} != {expectedSessionId}";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = $"无法读取进程 PID={pid}: {ex.Message}";
            return false;
        }
        string? sid = GetProcessSidString(pid, out int win32Error);
        if (!string.Equals(sid, SystemSid, StringComparison.Ordinal))
        {
            error = $"PID {pid} 令牌 SID 不是 SYSTEM: {sid ?? $"读取失败 Win32={win32Error}"}";
            return false;
        }
        return true;
    }

    public static bool IsSystemSid(string? sid) => string.Equals(sid, SystemSid, StringComparison.Ordinal);
}
