using System.IO;
using System.Runtime.InteropServices;

namespace P2PRemote.Host;

/// <summary>Host 进程令牌权限探测（Windows TokenElevation；非 Windows 恒为非提权）。</summary>
public static class HostPrivilege
{
    private const int TokenElevation = 20;
    private const uint TokenQuery = 0x0008;

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
            {
                return false;
            }
            int size = sizeof(int);
            if (!GetTokenInformation(token, TokenElevation, out int elevated, size, out int returned))
            {
                return false;
            }
            return elevated != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
