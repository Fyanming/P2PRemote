using P2PRemote.Mobile.Platforms.Android;

namespace P2PRemote.Mobile.Services;

/// <summary>设备壁纸（远端桌面快照）存取：卡片壁纸区显示，未连接时展示最近一次画面。</summary>
public static class DeviceWallpaperStore
{
    /// <summary>壁纸保存事件（保存后刷新列表可触发）。</summary>
    public static event Action<string>? WallpaperSaved;

    public static string Dir
    {
        get
        {
            string dir = Path.Combine(FileSystem.AppDataDirectory, "device_wallpapers");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string PathFor(string deviceId) => Path.Combine(Dir, $"{deviceId}.jpg");

    public static bool Exists(string deviceId) => File.Exists(PathFor(deviceId));

    /// <summary>从 Android SurfaceView 截图保存（PixelCopy，主线程调用）。</summary>
    public static void SaveFromSurface(string deviceId, object platformView)
    {
        try
        {
            AndroidSurfaceCapture.Capture(
                platformView,
                PathFor(deviceId),
                () => WallpaperSaved?.Invoke(deviceId));
        }
        catch
        {
            // 截图失败静默（保持旧壁纸）
        }
    }

    public static ImageSource? Load(string deviceId)
    {
        try
        {
            string path = PathFor(deviceId);
            return File.Exists(path) ? ImageSource.FromFile(path) : null;
        }
        catch
        {
            return null;
        }
    }
}
