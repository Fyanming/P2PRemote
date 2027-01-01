using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace P2PRemote.App.Services;

/// <summary>
/// 应用图标统一入口：优先提取 exe 内嵌图标（ApplicationIcon 编译产物 Assets/app.ico），
/// 提供托盘（System.Drawing.Icon）与 WPF 窗口（ImageSource）两种形态，均带缓存；
/// 提取失败回退 <see cref="SystemIcons.Application"/>，保证 exe/标题栏/任务栏/托盘四处一致。
/// </summary>
public static class AppIcon
{
    private static Icon? _drawingIcon;
    private static ImageSource? _imageSource;
    private static readonly object _lock = new();

    /// <summary>托盘用 System.Drawing.Icon（32px 提取）。</summary>
    public static Icon? DrawingIcon
    {
        get
        {
            lock (_lock)
            {
                if (_drawingIcon is null)
                {
                    _drawingIcon = TryExtract();
                }
                return _drawingIcon;
            }
        }
    }

    /// <summary>WPF 窗口/任务栏用 ImageSource（优先 ico 内高分辨率帧）。</summary>
    public static ImageSource? WindowIconSource
    {
        get
        {
            lock (_lock)
            {
                if (_imageSource is null)
                {
                    _imageSource = TryLoadImageSource();
                }
                return _imageSource;
            }
        }
    }

    public static void ApplyToWindow(Window window)
    {
        if (window is null)
        {
            return;
        }
        try
        {
            window.Icon = WindowIconSource;
        }
        catch
        {
            // 图标设置失败不影响窗口功能（框架默认仍会取 exe 图标）
        }
    }

    private static Icon? TryExtract()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                return Icon.ExtractAssociatedIcon(exe);
            }
        }
        catch
        {
            // 回退系统默认
        }
        return null;
    }

    private static ImageSource? TryLoadImageSource()
    {
        // 优先直接读打包资源里的完整 ico（含 256px 高清帧）
        try
        {
            var exeDir = AppContext.BaseDirectory;
            var icoPath = Path.Combine(exeDir, "Assets", "app.ico");
            if (!File.Exists(icoPath))
            {
                icoPath = Path.Combine(exeDir, "app.ico");
            }
            if (File.Exists(icoPath))
            {
                var source = new IconBitmapDecoder(
                    new Uri(icoPath, UriKind.Absolute),
                    BitmapCreateOptions.None,
                    BitmapCacheOption.OnLoad);
                return source.Frames[0];
            }
        }
        catch
        {
            // 资源读取失败则退回 exe 提取
        }
        try
        {
            var icon = DrawingIcon;
            if (icon is not null)
            {
                return System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
            }
        }
        catch
        {
            // 全部失败时返回 null，窗口用框架默认（仍取 exe 图标）
        }
        return null;
    }
}
