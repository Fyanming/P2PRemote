using Microsoft.Maui.Graphics;

namespace P2PRemote.Mobile;

/// <summary>
/// UI 设计基线（对标 UU 远程手机版）：深色底 + 品牌蓝/青蓝渐变，
/// 设备卡片壁纸区 + 底部磨砂信息层 + 状态胶囊。
/// </summary>
public static class Theme
{
    // 品牌（UU 色板）
    public static readonly Color Brand500 = Color.FromArgb("#0B6BFF");
    public static readonly Color Brand600 = Color.FromArgb("#0A5CE0");
    public static readonly Color Brand400 = Color.FromArgb("#0FA8FF");
    public static readonly Color Cyan400 = Color.FromArgb("#00D2F7");
    public static readonly Color BrandDeep = Color.FromArgb("#1B5FEF");

    // 中性深色
    public static readonly Color Bg0 = Color.FromArgb("#0E131B");   // 页面底
    public static readonly Color Bg1 = Color.FromArgb("#161D28");   // 卡片容器
    public static readonly Color Bg2 = Color.FromArgb("#1E2733");   // 输入框/次级容器
    public static readonly Color Stroke = Color.FromArgb("#FFFFFF14");

    // 文本
    public static readonly Color Text1 = Color.FromArgb("#F2F5FA");
    public static readonly Color Text2 = Color.FromArgb("#9AA7B8");
    public static readonly Color Text3 = Color.FromArgb("#5F6B7C");

    // 状态
    public static readonly Color Online = Color.FromArgb("#26C76A");
    public static readonly Color Connecting = Color.FromArgb("#FFB020");
    public static readonly Color Offline = Color.FromArgb("#5F6B7C");
    public static readonly Color Danger = Color.FromArgb("#FF5A5F");

    /// <summary>品牌渐变（蓝→青），用于主按钮/Logo/默认壁纸。</summary>
    public static LinearGradientBrush BrandGradient(bool vertical = false)
    {
        return new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Brand500, 0.0f),
                new GradientStop(Cyan400, 1.0f),
            },
            vertical ? new Point(0, 0) : new Point(0, 0),
            vertical ? new Point(0, 1) : new Point(1, 1));
    }

    /// <summary>默认设备壁纸（无真实壁纸时的占位）：深蓝渐变。</summary>
    public static LinearGradientBrush DefaultWallpaperBrush()
    {
        return new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb("#16233D"), 0.0f),
                new GradientStop(Color.FromArgb("#0E2C50"), 0.55f),
                new GradientStop(Color.FromArgb("#123B66"), 1.0f),
            },
            new Point(0, 0),
            new Point(1, 1));
    }
}
