using Android.Content;

namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>
/// Android 平台运行时支持：
/// - MulticastLock：Wi-Fi 组播接收（LAN 发现 UDP 239.255.42.99 必需，应用启动即持有）。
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
