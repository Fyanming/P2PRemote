using P2PRemote.Mobile.Views;

namespace P2PRemote.Mobile;

/// <summary>
/// 应用入口：启动即进入登录/设备页（控制端专用，不含被控功能）。
/// </summary>
public class App : Microsoft.Maui.Controls.Application
{
    public App()
    {
        MainPage = new NavigationPage(new LoginPage())
        {
            BarBackgroundColor = Theme.BgPanel,
            BarTextColor = Theme.Text1,
        };
    }
}
