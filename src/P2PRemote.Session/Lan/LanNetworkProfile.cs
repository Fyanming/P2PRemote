using System.Diagnostics;
using System.Net.NetworkInformation;

namespace P2PRemote.Session.Lan;

public enum LanNetworkProfileKind
{
    Unknown = 0,
    Public = 1,
    Private = 2,
}

/// <summary>LAN 直连有效状态（用于 UI/托盘显性提示，不再静默关闭）。</summary>
public sealed record LanEffectiveState(
    bool Enabled,
    LanNetworkProfileKind Profile,
    bool DisabledByPublicNetwork,
    string StatusText,
    string Reason);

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

    public static string ProfileDisplayName(LanNetworkProfileKind profile) => profile switch
    {
        LanNetworkProfileKind.Private => "专用",
        LanNetworkProfileKind.Public => "公用",
        _ => "未知",
    };

    /// <summary>
    /// 计算 LAN 直连有效状态与显性文案：Public+auto 不再静默关闭，返回
    /// 「LAN 直连已关闭（网络位置=公用）」并标记 DisabledByPublicNetwork 供 UI/托盘引导启用。
    /// </summary>
    public static LanEffectiveState Resolve(string? lanMode, LanAdmissionPolicy admissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode, LanNetworkProfileKind? profileOverride = null)
    {
        LanNetworkProfileKind profile = profileOverride ?? Detect();
        string mode = string.IsNullOrWhiteSpace(lanMode) ? "auto" : lanMode.Trim().ToLowerInvariant();
        if (admissionPolicy == LanAdmissionPolicy.Off)
        {
            return new LanEffectiveState(false, profile, false,
                $"LAN 直连已关闭（准入策略=Off，网络位置={ProfileDisplayName(profile)}）", "admission_off");
        }
        switch (mode)
        {
            case "off":
                return new LanEffectiveState(false, profile, false,
                    $"LAN 直连已关闭（设置=关闭，网络位置={ProfileDisplayName(profile)}）", "user_off");
            case "on":
                string suffix = profile == LanNetworkProfileKind.Public ? "（公用网络需放行 UDP 47820 本地子网）" : string.Empty;
                return new LanEffectiveState(true, profile, false,
                    $"LAN 直连已启用（网络位置={ProfileDisplayName(profile)}）{suffix}", "user_on");
            default:
                if (profile == LanNetworkProfileKind.Private)
                {
                    return new LanEffectiveState(true, profile, false,
                        "LAN 直连已启用（网络位置=专用）", "auto_private");
                }
                if (profile == LanNetworkProfileKind.Public)
                {
                    return new LanEffectiveState(false, profile, true,
                        "LAN 直连已关闭（网络位置=公用）", "auto_public");
                }
                return new LanEffectiveState(false, profile, false,
                    "LAN 直连已关闭（网络位置=未知，自动模式仅在专用网络启用）", "auto_unknown");
        }
    }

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

    /// <summary>检测同网段多网卡冲突（例如两张活动网卡位于同一 192.168.1.0/24）。</summary>
    public static IReadOnlyList<string> FindSameSubnetConflicts(bool includeLoopback = false)
    {
        var conflicts = new List<string>();
        try
        {
            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (!includeLoopback && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }
                    byte[] ip = unicast.Address.GetAddressBytes();
                    byte[] mask = unicast.IPv4Mask.GetAddressBytes();
                    if (ip.Length != 4 || mask.Length != 4)
                    {
                        continue;
                    }
                    var network = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        network[i] = (byte)(ip[i] & mask[i]);
                    }
                    string key = $"{new System.Net.IPAddress(network)}/{unicast.IPv4Mask}";
                    if (!groups.TryGetValue(key, out List<string>? members))
                    {
                        members = new List<string>();
                        groups[key] = members;
                    }
                    members.Add($"{nic.Name}({unicast.Address}/{unicast.IPv4Mask})");
                }
            }
            foreach (KeyValuePair<string, List<string>> kv in groups)
            {
                if (kv.Value.Count > 1)
                {
                    conflicts.Add($"{kv.Key}: {string.Join(" 与 ", kv.Value)}");
                }
            }
        }
        catch
        {
        }
        return conflicts;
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
