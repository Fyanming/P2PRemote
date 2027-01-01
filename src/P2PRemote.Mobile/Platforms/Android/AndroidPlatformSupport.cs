using Android.Content;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>
/// Android 平台运行时支持：
/// - MulticastLock：Wi-Fi 组播接收（LAN 发现 UDP 239.255.42.99 必需，应用启动即持有）。
/// - 网络绑定：连接前把进程绑定到已验证可上网的 Wi-Fi，避免 Android 因酒店 Wi-Fi
///   强制门户检测失败把默认网络切到蜂窝（蜂窝 CGNAT 多为对称型，UDP 打洞无法会合，
///   而 Windows 版在同网络走 Wi-Fi 能打通）。
/// </summary>
public static class AndroidPlatformSupport
{
    private static global::Android.Net.Wifi.WifiManager.MulticastLock? _multicastLock;

    public static void Acquire()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var wifi = (global::Android.Net.Wifi.WifiManager?)context.GetSystemService(Context.WifiService);
            if (wifi is null)
            {
                return;
            }
            _multicastLock = wifi.CreateMulticastLock("p2premote-lan");
            _multicastLock.SetReferenceCounted(false);
            _multicastLock.Acquire();
        }
        catch
        {
            // 无 Wi-Fi/受限设备：LAN 组播不可用，广播发现仍可工作
        }
    }

    /// <summary>
    /// 把进程 socket 绑定到最佳已验证网络（Wi-Fi/以太网优先于蜂窝）。
    /// 仅当存在「已通过联网验证的 Wi-Fi/以太网」时才绑定；否则保持系统默认，
    /// 避免绑到一个实际上不通的网络导致打洞注册都发不出去。
    /// 返回绑定描述（写入诊断日志）。
    /// </summary>
    public static string BindToPreferredNetwork()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var cm = context.GetSystemService(Context.ConnectivityService) as global::Android.Net.ConnectivityManager;
            if (cm is null)
            {
                return "connectivity-service-unavailable";
            }

            global::Android.Net.Network? best = null;
            string bestDesc = "-";
            int bestScore = int.MinValue;
            foreach (global::Android.Net.Network network in cm.GetAllNetworks())
            {
                var caps = cm.GetNetworkCapabilities(network);
                if (caps is null || !caps.HasCapability(global::Android.Net.NetCapability.Validated))
                {
                    continue;
                }
                bool wifi = caps.HasTransport(global::Android.Net.TransportType.Wifi);
                bool ethernet = caps.HasTransport(global::Android.Net.TransportType.Ethernet);
                bool cellular = caps.HasTransport(global::Android.Net.TransportType.Cellular);
                bool vpn = caps.HasTransport(global::Android.Net.TransportType.Vpn);// Wi-Fi/以太网 = 2，蜂窝 = 0；VPN 网络跳过（其底层才是真实出口）。
                int score = wifi || ethernet ? 2 : cellular ? 0 : -1;
                if (vpn)
                {
                    continue;
                }
                string desc = $"{(wifi ? "wifi" : ethernet ? "ethernet" : cellular ? "cellular" : "other")}";
                if (score > bestScore)
                {
                    bestScore = score;
                    best = network;
                    bestDesc = desc;
                }
            }

            if (best is null || bestScore < 0)
            {
                DiagnosticLog.Write("controller", "network_bind_skipped", null, null,
                    ("reason", "no_validated_wifi_or_ethernet"));
                return "default(no-validated-wifi)";
            }

            bool bound = cm.BindProcessToNetwork(best);
            DiagnosticLog.Write("controller", "network_bind", null, null,
                ("ok", bound), ("network", bestDesc));
            return bound ? $"wifi-bound({bestDesc})" : "bind-failed";
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("controller", "network_bind_error", null, null,
                ("message", DiagnosticMask.SafeText(ex.Message)));
            return "bind-error";
        }
    }

    public static void Release()
    {
        try
        {
            _multicastLock?.Release();
            _multicastLock?.Dispose();
            _multicastLock = null;
        }
        catch
        {
        }
    }
}
