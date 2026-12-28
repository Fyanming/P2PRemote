using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 原生命名管道创建：精确控制 SDDL DACL、PIPE_REJECT_REMOTE_CLIENTS、单实例与字节流模式。
/// </summary>
internal static class WindowsNamedPipe
{
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint PipeWait = 0;
    private const uint PipeTypeByte = 0;
    private const uint PipeReadmodeByte = 0;
    private const uint SddlRevision1 = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSDRevision, out IntPtr securityDescriptor, out int securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSDRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SecurityAttributes lpSecurityAttributes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static NamedPipeServerStream CreateSystemOnly(string pipeName)
    {
        // D:P(A;;GA;;;SY) = 仅 NT AUTHORITY\SYSTEM 完全控制；不授予 Users/Administrators。
        return Create(pipeName, "D:P(A;;GA;;;SY)");
    }

    public static NamedPipeServerStream Create(string pipeName, string sddl, uint maxInstances = 1)
    {
        IntPtr sd = IntPtr.Zero;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out sd, out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法构造管道安全描述符: {sddl}");
        }
        try
        {
            var sa = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = sd,
                InheritHandle = false,
            };
            string fullName = @"\\.\pipe\" + pipeName;
            uint openMode = PipeAccessDuplex | FileFlagOverlapped;
            uint pipeMode = PipeTypeByte | PipeReadmodeByte | PipeWait | PipeRejectRemoteClients;
            IntPtr handle = CreateNamedPipeW(fullName, openMode, pipeMode, maxInstances, 65536, 65536, 0, ref sa);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateNamedPipeW 失败 ({pipeName}, Win32 {err})");
            }
            var safeHandle = new SafePipeHandle(handle, ownsHandle: true);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, safeHandle);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }
}
