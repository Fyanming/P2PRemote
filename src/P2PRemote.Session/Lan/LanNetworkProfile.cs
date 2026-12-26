using System.Diagnostics;
using System.Net.NetworkInformation;

namespace P2PRemote.Session.Lan;

public enum LanNetworkProfileKind
{
    Unknown = 0,
    Public = 1,
    Private = 2,
}

/// <summary>
/// 网络位置检测：专用网络默认开启 LAN 直连/监听，公用网络默认关闭（可用设置显式覆盖）。
/// Windows 通过 Get-NetConnectionProfile 读取活动网络类别（结果缓存 60 秒）；其他平台按是否存在活动 IPv4 接口推断。
/// </summary>
public static class LanNetworkProfile
{
    private static readonly object Gate = new();
    private static LanNetworkProfileKind _cached = LanNetworkProfileKind.Unknown;
    private static DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public static bool IsLanEnabledByDefault(LanNetworkProfileKind profile) =>
        profile == LanNetworkProfileKind.Private;

    public static LanNetworkProfileKind Detect(bool forceRefresh = false)
    {
        lock (Gate)
        {
            if (!forceRefresh && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromSeconds(60) && _cachedAt != DateTimeOffset.MinValue)
            {
                return _cached;
            }
            _cached = OperatingSystem.IsWindows() ? DetectWindows() : DetectUnix();
            _cachedAt = DateTimeOffset.UtcNow;
            return _cached;
        }
    }

    public static void OverrideForTest(LanNetworkProfileKind profile)
    {
        lock (Gate)
        {
            _cached = profile;
            _cachedAt = DateTimeOffset.UtcNow;
        }
    }

    private static LanNetworkProfileKind DetectWindows()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-NetConnectionProfile | ForEach-Object { $_.NetworkCategory.ToString() + '|' + $_.IPv4Connectivity.ToString() }\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return LanNetworkProfileKind.Unknown;
            }
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(4000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return LanNetworkProfileKind.Unknown;
            }
            bool sawPrivate = false;
            bool sawPublic = false;
            bool publicInternet = false;
            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = rawLine.Trim().Split('|');
                if (parts.Length < 2)
                {
                    continue;
                }
                bool internet = parts[1].Contains("Internet", StringComparison.OrdinalIgnoreCase);
                if (parts[0].Equals("Private", StringComparison.OrdinalIgnoreCase))
                {
                    sawPrivate = true;
                }
                else if (parts[0].Equals("Public", StringComparison.OrdinalIgnoreCase))
                {
                    sawPublic = true;
                    if (internet)
                    {
                        publicInternet = true;
                    }
                }
            }
            if (publicInternet || sawPublic)
            {
                return LanNetworkProfileKind.Public;
            }
            if (sawPrivate)
            {
                return LanNetworkProfileKind.Private;
            }
        }
        catch
        {
        }
        return LanNetworkProfileKind.Unknown;
    }

    private static LanNetworkProfileKind DetectUnix()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !System.Net.IPAddress.IsLoopback(unicast.Address))
                    {
                        return LanNetworkProfileKind.Private;
                    }
                }
            }
        }
        catch
        {
        }
        return LanNetworkProfileKind.Unknown;
    }
}
