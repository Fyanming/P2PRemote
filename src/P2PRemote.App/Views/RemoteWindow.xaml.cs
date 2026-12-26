using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class RemoteWindow : Window
{
    private const int WsChild = 0x40000000;
    private const int WsClipSiblings = 0x04000000;
    private const int SsBlackRect = 0x00000004;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int SwShow = 5;
    private const int SwHide = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct point);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private RemoteViewModel? _vm;
    private IntPtr _videoHwnd;
    private bool _videoShown;
    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;

    public RemoteWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
        SizeChanged += (_, _) => UpdateLayoutDepended();
        Root.SizeChanged += (_, _) => UpdateLayoutDepended();
        VideoArea.SizeChanged += (_, _) => UpdateVideoBounds();
        _cursorTimer.Tick += (_, _) => OnCursorTick();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as RemoteViewModel;
        if (_vm is null)
        {
            return;
        }

        var windowHandle = new WindowInteropHelper(this).Handle;
        _videoHwnd = CreateWindowExW(
            0,
            "static",
            string.Empty,
            WsChild | WsClipSiblings | SsBlackRect,
            0, 0, 1, 1,
            windowHandle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        _vm.VideoHwnd = _videoHwnd;
        _vm.RequestClose = Close;
        _vm.RequestMinimize = () => WindowState = WindowState.Minimized;
        _vm.RequestToggleFullscreen = fullscreen =>
        {
            if (fullscreen)
            {
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = WindowState.Normal;
            }
        };
        _vm.PropertyChanged += OnVmPropertyChanged;

        TopRow.Height = new GridLength(_vm.IsChromeVisible ? 48 : 0);
        UpdateLayoutDepended();
        UpdateVideoBounds();
        _cursorTimer.Start();
        if (!_vm.SuppressAutoStart)
        {
            await _vm.StartAsync();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _cursorTimer.Stop();
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        if (_videoHwnd != IntPtr.Zero)
        {
            ShowWindow(_videoHwnd, SwHide);
            DestroyWindow(_videoHwnd);
            _videoHwnd = IntPtr.Zero;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }
        if (e.PropertyName == nameof(RemoteViewModel.ShowVideoSurface))
        {
            if (_vm.ShowVideoSurface)
            {
                UpdateVideoBounds();
                if (_videoHwnd != IntPtr.Zero)
                {
                    ShowWindow(_videoHwnd, SwShow);
                    _videoShown = true;
                }
            }
            else if (_videoShown && _videoHwnd != IntPtr.Zero)
            {
                ShowWindow(_videoHwnd, SwHide);
                _videoShown = false;
            }
        }
        else if (e.PropertyName == nameof(RemoteViewModel.IsPlaceholderOpen))
        {
            UpdatePopupOffsets();
        }
        else if (e.PropertyName == nameof(RemoteViewModel.IsChromeVisible))
        {
            TopRow.Height = new GridLength(_vm.IsChromeVisible ? 48 : 0);
            UpdateVideoBounds();
        }
        else if (e.PropertyName == nameof(RemoteViewModel.ScaleFactor))
        {
            UpdateVideoBounds();
        }
    }

    private void UpdateLayoutDepended()
    {
        UpdatePopupOffsets();
        UpdateVideoBounds();
    }

    private void UpdatePopupOffsets()
    {
        double width = Root.ActualWidth;
        double height = Root.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }
        CcPopup.HorizontalOffset = Math.Max(8, width / 2 - 151);
        CcPopup.VerticalOffset = 54;
        NetworkPopup.VerticalOffset = Math.Max(60, height - 84);
        SessionPopup.VerticalOffset = 60;
        PlaceholderPopup.HorizontalOffset = Math.Max(8, (width - 480) / 2);
        PlaceholderPopup.VerticalOffset = Math.Max(76, (height - 320) / 2);
        FileTransferPopup.HorizontalOffset = Math.Max(8, (width - 580) / 2);
        FileTransferPopup.VerticalOffset = Math.Max(70, (height - 520) / 2);
        PortMapPopup.HorizontalOffset = Math.Max(8, (width - 620) / 2);
        PortMapPopup.VerticalOffset = Math.Max(70, (height - 520) / 2);
        ToastRootHost.Width = Math.Max(1, width);
        ToastPopup.VerticalOffset = Math.Max(60, height - 92);
    }

    private void UpdateVideoBounds()
    {
        if (_videoHwnd == IntPtr.Zero || !IsLoaded)
        {
            return;
        }
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double widthDip = VideoArea.ActualWidth;
            double heightDip = VideoArea.ActualHeight;
            if (widthDip < 1 || heightDip < 1)
            {
                return;
            }
            Point areaTopLeft = VideoArea.PointToScreen(new Point(0, 0));
            Point windowTopLeft = this.PointToScreen(new Point(0, 0));
            int x = (int)Math.Round(areaTopLeft.X - windowTopLeft.X);
            int y = (int)Math.Round(areaTopLeft.Y - windowTopLeft.Y);
            int areaW = Math.Max(1, (int)Math.Round(widthDip * dpi.DpiScaleX));
            int areaH = Math.Max(1, (int)Math.Round(heightDip * dpi.DpiScaleY));
            double factor = _vm?.ScaleFactor ?? 1.0;
            int w = Math.Max(1, (int)Math.Round(areaW * factor));
            int h = Math.Max(1, (int)Math.Round(areaH * factor));
            int vx = x + (areaW - w) / 2;
            int vy = y + (areaH - h) / 2;
            SetWindowPos(_videoHwnd, IntPtr.Zero, vx, vy, w, h, SwpNoZOrder | SwpNoActivate);
            // 本机缩放 >100% 时把原生视频子窗口裁剪在视频区域内，避免遮挡工具栏。
            if (w != areaW || h != areaH)
            {
                IntPtr region = CreateRectRgn(x - vx, y - vy, x + areaW - vx, y + areaH - vy);
                if (region != IntPtr.Zero)
                {
                    if (SetWindowRgn(_videoHwnd, region, true) == 0)
                    {
                        DeleteObject(region);
                    }
                }
            }
            else
            {
                SetWindowRgn(_videoHwnd, IntPtr.Zero, true);
            }
        }
        catch
        {
        }
    }

    private void OnCursorTick()
    {
        if (_vm is null || !IsVisible)
        {
            return;
        }
        if (!GetCursorPos(out PointStruct p))
        {
            return;
        }
        bool moved = p.X != _lastCursorX || p.Y != _lastCursorY;
        _lastCursorX = p.X;
        _lastCursorY = p.Y;

        if (_vm.IsChromeVisible)
        {
            if (moved)
            {
                _vm.KeepChromeAlive();
            }
            return;
        }

        // 工具栏隐藏时：鼠标进入窗口顶部 28px 唤出（即使光标位于原生视频子窗口上也能检测）
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            Point topLeft = this.PointToScreen(new Point(0, 0));
            double relY = (p.Y - topLeft.Y) / dpi.DpiScaleY;
            double relX = (p.X - topLeft.X) / dpi.DpiScaleX;
            if (relY >= 0 && relY <= 28 && relX >= 0 && relX <= ActualWidth)
            {
                _vm.ShowChrome();
            }
        }
        catch
        {
        }
    }

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }
        var position = e.GetPosition(Root);
        if (position.Y <= 28)
        {
            _vm.ShowChrome();
        }
        else if (_vm.IsChromeVisible)
        {
            _vm.KeepChromeAlive();
        }
    }

    private void Root_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _vm?.ShowChrome();
    }

    private void Hotspot_MouseEnter(object sender, MouseEventArgs e)
    {
        _vm?.ShowChrome();
    }

    private void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedFileEntry is not null)
        {
            _vm.FileOpenEntryCommand.Execute(_vm.SelectedFileEntry);
        }
    }

    private void TopBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _vm?.ToggleFullscreenCommand.Execute(null);
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
            }
        }
    }
}
