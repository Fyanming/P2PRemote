using System.Diagnostics;
using System.Runtime.InteropServices;
using P2PRemote.Session.Host;

namespace P2PRemote.App.Autostart;

/// <summary>
/// Ctrl+Alt+Del（SAS）：仅由 Session 0 的 LocalSystem 服务调用 sas.dll!SendSAS(false)。
/// 不经过助手与 SendInput；SendSAS 无丰富返回码，以 DLL/导出可用且调用无异常作为成功依据。
/// </summary>
internal static class SendSasNative
{
    [DllImport("sas.dll")]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    public static SasResult TrySend(bool asUser = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SasResult(false, "仅支持 Windows");
        }
        if (asUser)
        {
            return new SasResult(false, "服务模式仅支持 SendSAS(false)");
        }
        try
        {
            if (Process.GetCurrentProcess().SessionId != 0)
            {
                return new SasResult(false, "仅 Session 0 LocalSystem 服务可调用 SendSAS");
            }
            SendSAS(false);
            return new SasResult(true);
        }
        catch (DllNotFoundException ex)
        {
            return new SasResult(false, $"sas.dll 不可用: {ex.Message}");
        }
        catch (EntryPointNotFoundException ex)
        {
            return new SasResult(false, $"SendSAS 导出不可用: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new SasResult(false, $"SendSAS 调用失败: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
