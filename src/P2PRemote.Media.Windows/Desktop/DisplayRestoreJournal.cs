using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Media.Windows.Desktop;

public sealed class DisplayRestoreRecord
{
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("refreshHz")] public int RefreshHz { get; set; }
    [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }
    [JsonPropertyName("monitorOff")] public bool MonitorOff { get; set; }
    /// <summary>被控端屏幕缩放临时修改前 AppliedDPI 原值（0=未修改缩放；仅 WindowMetrics 注册表路径，注销后生效限制见 DpiScaling）。</summary>
    [JsonPropertyName("scaleDpi")] public int ScaleDpi { get; set; }
    [JsonPropertyName("writtenAtUtc")] public DateTimeOffset WrittenAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// 显示恢复日志：在应用临时分辨率/关闭显示器前原子写入原模式与关屏状态，
/// 助手崩溃/会话切换/服务停止后由新助手或恢复流程先恢复再抓屏，避免永久修改显示设置。
/// 默认路径 %ProgramData%\P2PRemote\display-restore.json。
/// </summary>
public static class DisplayRestoreJournal
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultPath
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            return Path.Combine(root, "P2PRemote", "display-restore.json");
        }
    }

    public static void Save(string path, DisplayRestoreRecord record)
    {
        lock (Gate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    DisplayJournalSecurity.EnsureDirectory(dir);
                }
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions));
                DisplayJournalSecurity.SecureFile(tmp);
                File.Move(tmp, path, overwrite: true);
                DisplayJournalSecurity.SecureFile(path);
            }
            catch
            {
            }
        }
    }

    public static void Delete(string path)
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    public static DisplayRestoreRecord? Load(string path)
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }
                if (!DisplayJournalSecurity.IsFileTrusted(path))
                {
                    return null;
                }
                DisplayRestoreRecord? record = JsonSerializer.Deserialize<DisplayRestoreRecord>(File.ReadAllText(path));
                if (record is null)
                {
                    return null;
                }
                if (record.ScaleDpi is < 0 or > 480)
                {
                    return null;
                }
                if (record.Width == 0 && record.Height == 0)
                {
                    // 仅缩放记录：允许（restore 缩放无需分辨率）。
                    return record;
                }
                if (record.Width is < 320 or > 16384 || record.Height is < 200 or > 16384
                    || record.RefreshHz is < 1 or > 1000 || record.Width <= 0 || record.Height <= 0)
                {
                    return null;
                }
                if (!string.IsNullOrEmpty(record.DeviceName))
                {
                    NativeDisplay.DevMode probe = NativeDisplay.DevMode.Create();
                    if (!NativeDisplay.EnumDisplaySettingsExW(record.DeviceName, NativeDisplay.EnumCurrentSettings, ref probe, 0))
                    {
                        return null;
                    }
                }
                return record;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>发现遗留恢复记录时恢复原分辨率并重新点亮显示器；成功后删除日志。</summary>
    public static bool TryRecover(string path, Action<string>? log = null)
    {
        DisplayRestoreRecord? record = Load(path);
        if (record is null)
        {
            return false;
        }
        bool ok = true;
        if (record.Width > 0 && record.Height > 0)
        {
            ok = TryApplyMode(record.DeviceName, record.Width, record.Height, record.RefreshHz);
            if (!ok && !string.IsNullOrEmpty(record.DeviceName))
            {
                ok = TryApplyMode(null, record.Width, record.Height, record.RefreshHz);
            }
        }
        if (record.MonitorOff)
        {
            TryMonitorPowerOn();
        }
        if (record.ScaleDpi > 0)
        {
            bool scaleRestored = DpiScaling.TryApplyScaleDpi(record.ScaleDpi, out _);
            log?.Invoke(scaleRestored
                ? $"[display] 已按恢复日志还原被控端屏幕缩放 AppliedDPI={record.ScaleDpi}（{DpiScaling.DpiToPercent(record.ScaleDpi)}%）"
                : $"[display] 还原被控端屏幕缩放失败 AppliedDPI={record.ScaleDpi}");
        }
        if (ok)
        {
            Delete(path);
            log?.Invoke($"[display] 已按恢复日志恢复显示 {record.Width}x{record.Height}@{record.RefreshHz}Hz monitorOff={record.MonitorOff}");
        }
        else
        {
            log?.Invoke($"[display] 按恢复日志恢复显示失败（保留日志重试）{record.Width}x{record.Height}@{record.RefreshHz}Hz");
        }
        return ok;
    }

    private static bool TryApplyMode(string? deviceName, int width, int height, int refreshHz)
    {
        NativeDisplay.DevMode mode = NativeDisplay.DevMode.Create();
        bool got = !string.IsNullOrEmpty(deviceName)
            ? NativeDisplay.EnumDisplaySettingsExW(deviceName, NativeDisplay.EnumCurrentSettings, ref mode, 0)
            : NativeDisplay.EnumDisplaySettingsExW(null, NativeDisplay.EnumCurrentSettings, ref mode, 0);
        if (!got)
        {
            return false;
        }
        if ((int)mode.DmPelsWidth == width && (int)mode.DmPelsHeight == height
            && (refreshHz <= 0 || (int)mode.DmDisplayFrequency == refreshHz))
        {
            return true;
        }
        mode.DmFields = NativeDisplay.DmPelsWidth | NativeDisplay.DmPelsHeight | NativeDisplay.DmDisplayFrequency;
        mode.DmPelsWidth = (uint)width;
        mode.DmPelsHeight = (uint)height;
        if (refreshHz > 0)
        {
            mode.DmDisplayFrequency = (uint)refreshHz;
        }
        int code = NativeDisplay.ChangeDisplaySettingsExW(deviceName, ref mode, IntPtr.Zero, NativeDisplay.CdsFullscreen, IntPtr.Zero);
        if (code != 0 && !string.IsNullOrEmpty(deviceName))
        {
            code = NativeDisplay.ChangeDisplaySettingsExW(null, ref mode, IntPtr.Zero, NativeDisplay.CdsFullscreen, IntPtr.Zero);
        }
        if (code != 0)
        {
            return false;
        }
        NativeDisplay.DevMode after = NativeDisplay.DevMode.Create();
        if (NativeDisplay.EnumDisplaySettingsExW(null, NativeDisplay.EnumCurrentSettings, ref after, 0))
        {
            return (int)after.DmPelsWidth == width && (int)after.DmPelsHeight == height;
        }
        return true;
    }

    private static void TryMonitorPowerOn()
    {
        NativeDisplay.SendMessageTimeoutW(
            NativeDisplay.HwndBroadcast,
            NativeDisplay.WmSysCommand,
            new IntPtr(NativeDisplay.ScMonitorPower),
            new IntPtr(NativeDisplay.MonitorPowerOn),
            NativeDisplay.SmtoAbortIfHung,
            2000,
            out _);
    }
}
