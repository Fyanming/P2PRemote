using System.Net;
using System.Net.Sockets;
using Android.Content;
using P2PRemote.Session;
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
    /// 把进程 socket 绑定到最佳 Wi-Fi/以太网。
    /// 关键教训（2027-01-02 实锤）：酒店 Wi-Fi 有强制门户或 Android 联网检测被拦时，
    /// 系统不会给 Wi-Fi 打 Validated 标记并把默认网络切到蜂窝（蜂窝 CGNAT 对称型，
    /// UDP 打洞永远无法会合）——而 Windows 版不做联网校验直接走 Wi-Fi 能打通。
    /// 因此：Wi-Fi/以太网永远优先于蜂窝（不管是否 Validated），并且绑定后用实测
    /// UDP 探测 punch 服务器验证连通性，不通再降级试下一个候选。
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

            var candidates = new List<(global::Android.Net.Network Network, string Desc, int Score)>();
            bool hasCellular = false;
            foreach (global::Android.Net.Network network in cm.GetAllNetworks())
            {
                var caps = cm.GetNetworkCapabilities(network);
                if (caps is null)
                {
                    continue;
                }
                bool wifi = caps.HasTransport(global::Android.Net.TransportType.Wifi);
                bool ethernet = caps.HasTransport(global::Android.Net.TransportType.Ethernet);
                bool cellular = caps.HasTransport(global::Android.Net.TransportType.Cellular);
                if (caps.HasTransport(global::Android.Net.TransportType.Vpn))
                {
                    continue; // VPN 网络跳过（其底层才是真实出口）
                }
                if (cellular && !wifi && !ethernet)
                {
                    hasCellular = true;
                    continue;
                }
                if (!wifi && !ethernet)
                {
                    continue;
                }
                bool validated = caps.HasCapability(global::Android.Net.NetCapability.Validated);
                // Validated 的 Wi-Fi 优先；未验证的 Wi-Fi 仍然优先于任何蜂窝。
                candidates.Add((network, wifi ? "wifi" : "ethernet", validated ? 2 : 1));
            }
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));

            foreach (var candidate in candidates)
            {
                try
                {
                    if (!cm.BindProcessToNetwork(candidate.Network))
                    {
                        DiagnosticLog.Write("controller", "network_bind_candidate", null, null,
                            ("network", candidate.Desc), ("validated", candidate.Score == 2), ("ok", false), ("reason", "bind-failed"));
                        continue;
                    }
                    // 绑定后创建的 socket 走该网络：实测到 punch 服务器可达才认定可用。
                    bool reachable = VerifyPunchReachable();
                    DiagnosticLog.Write("controller", "network_bind_candidate", null, null,
                        ("network", candidate.Desc), ("validated", candidate.Score == 2), ("ok", reachable));
                    if (reachable)
                    {
                        DiagnosticLog.Write("controller", "network_bind", null, null,
                            ("ok", true), ("network", candidate.Desc), ("validated", candidate.Score == 2));
                        return $"bound({candidate.Desc}{(candidate.Score == 2 ? "" : ",unvalidated")},verified)";
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("controller", "network_bind_candidate", null, DiagnosticCodes.FromException(ex),
                        ("network", candidate.Desc), ("ok", false), ("message", DiagnosticMask.SafeText(ex.Message)));
                }
            }

            // 没有 Wi-Fi 候选或全部验证失败：保持系统默认（多半是蜂窝）。
            string fallback = hasCellular ? "default(cellular,no-usable-wifi)" : "default(no-wifi)";
            DiagnosticLog.Write("controller", "network_bind_skipped", null, null,
                ("reason", hasCellular ? "wifi_candidates_failed_verification" : "no_wifi_networks"));
            return fallback;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("controller", "network_bind_error", null, null,
                ("message", DiagnosticMask.SafeText(ex.Message)));
            return "bind-error";
        }
    }

    /// <summary>用当前绑定网络实测 UDP 到 punch 服务器可达（无效凭证也会收到错误响应，能收到即链路通）。</summary>
    private static bool VerifyPunchReachable()
    {
        try
        {
            var punch = ServerEndpoints.Default.PunchEndPoint;
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ReceiveTimeout = 3000;
            socket.SendTimeout = 3000;
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(
                "{\"type\":\"register\",\"device_id\":\"net-verify\",\"device_secret\":\"probe\"}");
            socket.SendTo(payload, punch);
            var buffer = new byte[512];
            socket.Receive(buffer); // 任意响应（含"凭证校验失败"）都说明该网络可达服务器
            return true;
        }
        catch
        {
            return false;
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
