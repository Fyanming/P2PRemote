using Android.App;
using Android.Content.PM;
using Android.Runtime;

namespace P2PRemote.Mobile.Platforms.Android;

[Application(
    Label = "P2P 远控",
    AllowBackup = false,
    HardwareAccelerated = true,
    UsesCleartextTraffic = true)]
public class MainApplication : MauiApplication
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    protected override MauiApp CreateMauiApp()
    {
        AndroidPlatformSupport.Acquire();
        return MauiProgram.CreateMauiApp();
    }
}

// 横竖屏都支持：fullUser 跟随用户/系统设置旋转
[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.ScreenSize
        | ConfigChanges.Orientation
        | ConfigChanges.ScreenLayout
        | ConfigChanges.KeyboardHidden
        | ConfigChanges.UiMode,
    ScreenOrientation = ScreenOrientation.FullUser,
    LaunchMode = LaunchMode.SingleTop)]
public class MainActivity : MauiAppCompatActivity
{
}
