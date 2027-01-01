using Microsoft.Maui.Graphics;

namespace P2PRemote.Mobile;

/// <summary>
/// 与 Windows 客户端 design/tokens.css（Resources/Tokens.xaml）一致的设计基线，
/// 保持两端视觉统一：品牌蓝 + 浅色画布 + 墨色文本。
/// </summary>
public static class Theme
{
    // 品牌蓝
    public static readonly Color Brand700 = Color.FromArgb("#0B55CC");
    public static readonly Color Brand600 = Color.FromArgb("#2C6BF2");
    public static readonly Color Brand500 = Color.FromArgb("#3A7BFC");
    public static readonly Color Brand400 = Color.FromArgb("#5D93FF");
    public static readonly Color Brand200 = Color.FromArgb("#B9D2FF");
    public static readonly Color Brand100 = Color.FromArgb("#DCE9FF");
    public static readonly Color Brand50 = Color.FromArgb("#EDF4FF");

    // 文本
    public static readonly Color Ink950 = Color.FromArgb("#0D1014");
    public static readonly Color Text1 = Color.FromArgb("#18181A");
    public static readonly Color Text2 = Color.FromArgb("#5A6672");
    public static readonly Color Text3 = Color.FromArgb("#6E7A86");
    public static readonly Color Text4 = Color.FromArgb("#9AA5AF");

    // 画布
    public static readonly Color Canvas = Color.FromArgb("#E8EDF2");
    public static readonly Color BgWindow = Color.FromArgb("#F0F5F8");
    public static readonly Color BgPanel = Color.FromArgb("#F8FBFD");
    public static readonly Color BgCard = Color.FromArgb("#FFFFFF");
    public static readonly Color BgSubtle = Color.FromArgb("#F3F7FA");
    public static readonly Color Line = Color.FromArgb("#E4EBF0");
    public static readonly Color Line2 = Color.FromArgb("#D8E0E7");

    // 语义色
    public static readonly Color Online = Color.FromArgb("#2ED63B");
    public static readonly Color Online600 = Color.FromArgb("#18B92A");
    public static readonly Color OnlineSoft = Color.FromArgb("#E8FAEB");
    public static readonly Color Warn = Color.FromArgb("#FFB200");
    public static readonly Color Danger = Color.FromArgb("#E5484D");
    public static readonly Color Danger600 = Color.FromArgb("#CC3B40");
    public static readonly Color DangerSoft = Color.FromArgb("#FDECEC");

    // 远控页深色
    public static readonly Color RemoteBg = Color.FromArgb("#0D1014");
    public static readonly Color RemoteBarBg = Color.FromArgb("#CC18181A");
}
