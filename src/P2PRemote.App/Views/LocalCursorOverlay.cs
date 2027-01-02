using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace P2PRemote.App.Views;

/// <summary>
/// 本地鼠标指针叠加层（控制端）：一个无边框、点击穿透、置顶的小型分层窗口，
/// 自绘标准箭头光标，跟随本地鼠标位置即时更新（零延迟，不等远端画面回传）。
/// 用于解决"视频流里的远端光标有延迟"的观感：控制时隐藏系统光标，由本层接管显示。
/// </summary>
public sealed class LocalCursorOverlay : Window
{
    private const double SizeDip = 26;
    // 标准箭头热点在左上角 (0,0)，箭头图形即从 (0,0) 起画。
    private double _offsetX;
    private double _offsetY;

    public LocalCursorOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Manual;
        Width = SizeDip;
        Height = SizeDip;

        var arrow = new Path
        {
            // 与 Windows 标准箭头一致的白底黑边（与视频里远端光标同款，避免"本地黑色大箭头"的观感割裂）。
            Data = Geometry.Parse("M 0,0 L 0,19 L 4.6,14.8 L 7.6,21.8 L 10.4,20.5 L 7.4,13.6 L 13.6,13.6 Z"),
            Fill = Brushes.White,
            Stroke = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round,
            SnapsToDevicePixels = true,
        };
        var canvas = new Canvas { IsHitTestVisible = false, ClipToBounds = false };
        canvas.Children.Add(arrow);
        Content = canvas;

        SourceInitialized += (_, _) => MakeClickThrough();
    }

    private void MakeClickThrough()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        long ex = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        ex |= WsExTransparent | WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(ex));
    }

    /// <summary>把指针图形的热点放到屏幕坐标 (screenX, screenY)。</summary>
    public void MoveToScreenPixel(int screenX, int screenY)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        SetWindowPos(hwnd, HwndTopmost, (int)Math.Round(screenX - _offsetX), (int)Math.Round(screenY - _offsetY), 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
