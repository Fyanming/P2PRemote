using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using P2PRemote.App.ViewModels;
using P2PRemote.Session.Input;
using InputMouseButton = P2PRemote.Session.Input.MouseButton;

namespace P2PRemote.App.Views;

public partial class RemoteWindow : Window
{
    private const int WsChild = 0x40000000;
    private const int WsClipSiblings = 0x04000000;
    private const int SsBlackRect = 0x00000004;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int SwShowNoActivate = 4;
    private const int SwHide = 0;
    private const int GwlWndProc = -4;

    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;
    private const uint WmKillFocus = 0x0008;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLeftButtonDown = 0x0201;
    private const uint WmLeftButtonUp = 0x0202;
    private const uint WmRightButtonDown = 0x0204;
    private const uint WmRightButtonUp = 0x0205;
    private const uint WmMiddleButtonDown = 0x0207;
    private const uint WmMiddleButtonUp = 0x0208;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmXButtonDown = 0x020B;
    private const uint WmXButtonUp = 0x020C;

    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkF = 0x46;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate IntPtr ChildWndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newLong);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CallWindowProcW(IntPtr prevWndFunc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RectStruct rect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref PointStruct point);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private RemoteViewModel? _vm;
    private IntPtr _videoHwnd;
    private bool _videoShown;
    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;
    private ChildWndProcDelegate? _childWndProc;
    private IntPtr _oldChildWndProc;
    private bool _inputHooked;
    private FirstFrameWaitOverlayWindow? _waitOverlay;
    private int _waitFadeAttemptId = -1;
    private bool _windowClosed;
    private bool _pendingTimeoutFocus;
    private bool _lastTimedOut;
    private bool _wasFailed;
    private bool _focusWaitDefaultOnShow;

    public RemoteWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        Closed += OnClosed;
        Activated += (_, _) => OnWindowActivated();
        Deactivated += (_, _) => _vm?.ReleaseInput();
        SizeChanged += (_, _) => UpdateLayoutDepended();
        Root.SizeChanged += (_, _) => UpdateLayoutDepended();
        VideoArea.SizeChanged += (_, _) =>
        {
            UpdateVideoBounds();
            UpdateWaitOverlayBounds();
        };
        LocationChanged += (_, _) => UpdateWaitOverlayBounds();
        StateChanged += (_, _) => OnWindowStateChanged();
        PreviewKeyDown += OnRemotePreviewKeyDown;
        DpiChanged += (_, _) =>
        {
            UpdateVideoBounds();
            UpdateWaitOverlayBounds();
        };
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
        InstallInputHook();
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
        _vm.Wait.PropertyChanged += OnWaitPropertyChanged;

        TopRow.Height = new GridLength(_vm.IsChromeVisible ? 48 : 0);
        UpdateLayoutDepended();
        UpdateVideoBounds();
        _cursorTimer.Start();
        if (!_vm.SuppressAutoStart)
        {
            await _vm.StartAsync();
            if (!_windowClosed && _vm.Wait.IsVisible)
            {
                if (_vm.Wait.IsFading)
                {
                    StartWaitOverlayFade(_vm.Wait.AttemptId);
                }
                else
                {
                    ShowOrUpdateWaitOverlay();
                }
            }
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        // owner 主动关闭：允许覆盖层随 owner 级联关闭（不把它当作外部 Alt+F4 转发）。
        if (_waitOverlay is not null)
        {
            _waitOverlay.AllowClose = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _windowClosed = true;
        _pendingTimeoutFocus = false;
        _cursorTimer.Stop();
        _vm?.ReleaseInput();
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Wait.PropertyChanged -= OnWaitPropertyChanged;
        }
        CloseWaitOverlay();
        if (_videoHwnd != IntPtr.Zero)
        {
            if (_inputHooked && _oldChildWndProc != IntPtr.Zero)
            {
                SetWindowLongPtr(_videoHwnd, GwlWndProc, _oldChildWndProc);
                _inputHooked = false;
            }
            ShowWindow(_videoHwnd, SwHide);
            DestroyWindow(_videoHwnd);
            _videoHwnd = IntPtr.Zero;
        }
        _childWndProc = null;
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
                    // 预显示于不透明覆盖窗口之下；不激活、不抢焦点，首帧淡出后再由输入门控聚焦。
                    ShowWindow(_videoHwnd, SwShowNoActivate);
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
            UpdateWaitOverlayBounds();
        }
        else if (e.PropertyName == nameof(RemoteViewModel.ScaleFactor))
        {
            UpdateVideoBounds();
        }
        else if (e.PropertyName == nameof(RemoteViewModel.IsShortcutsOpen))
        {
            UpdatePopupOffsets();
        }
        else if (e.PropertyName == nameof(RemoteViewModel.IsFailed))
        {
            bool wasFailed = _wasFailed;
            _wasFailed = _vm.IsFailed;
            if (_vm.IsFailed)
            {
                FocusFailureRetryButton();
                AnnounceFailure();
            }
            else if (wasFailed)
            {
                // 失败后重试：错误卡片按钮即将消失，新等待层显示后把焦点迁移到可见默认按钮（FFW-06）。
                _focusWaitDefaultOnShow = true;
            }
            if (!_vm.CanSendInput)
            {
                _vm.ReleaseInput();
            }
        }
        else if (e.PropertyName is nameof(RemoteViewModel.IsViewOnly)
                     or nameof(RemoteViewModel.IsInputPaused)
                     or nameof(RemoteViewModel.IsConnected)
                     or nameof(RemoteViewModel.IsStreaming)
                     or nameof(RemoteViewModel.CanSendInput))
        {
            if (_vm.CanSendInput)
            {
                FocusVideoSurface();
            }
            else
            {
                _vm.ReleaseInput();
            }
        }
    }

    private void FocusVideoSurface()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm is not null && !_windowClosed && _vm.CanSendInput && _videoHwnd != IntPtr.Zero)
            {
                SetFocus(_videoHwnd);
            }
        }), DispatcherPriority.Input);
    }

    private void FocusFailureRetryButton()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm is null || _windowClosed || !_vm.IsFailed)
            {
                return;
            }
            if (!string.IsNullOrEmpty(_vm.RenderErrorText) && RenderErrorRetryButton.IsVisible)
            {
                RenderErrorRetryButton.Focus();
                Keyboard.Focus(RenderErrorRetryButton);
            }
            else if (FailureRetryButton.IsVisible)
            {
                FailureRetryButton.Focus();
                Keyboard.Focus(FailureRetryButton);
            }
        }), DispatcherPriority.Input);
    }

    private void AnnounceFailure()
    {
        // 失败/渲染错误标题向屏幕阅读器播报一次，延后到布局与 ErrorTitle 绑定更新之后（FFW-11）。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm is null || _windowClosed || !_vm.IsFailed || !IsVisible)
            {
                return;
            }
            if (!string.IsNullOrEmpty(_vm.RenderErrorText) && RenderErrorTitleText.IsVisible)
            {
                RaiseLiveRegion(RenderErrorTitleText);
            }
            else if (FailureErrorTitleText.IsVisible)
            {
                RaiseLiveRegion(FailureErrorTitleText);
            }
        }), DispatcherPriority.Loaded);
    }

    private static void RaiseLiveRegion(UIElement element)
    {
        var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnWaitPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null || _windowClosed)
        {
            return;
        }
        var wait = _vm.Wait;
        if (e.PropertyName == nameof(FirstFrameWaitViewModel.IsVisible))
        {
            if (wait.IsVisible)
            {
                ShowOrUpdateWaitOverlay();
            }
            else
            {
                _focusWaitDefaultOnShow = false;
                CloseWaitOverlay();
            }
        }
        else if (e.PropertyName == nameof(FirstFrameWaitViewModel.IsFading) && wait.IsFading)
        {
            StartWaitOverlayFade(wait.AttemptId);
        }
        else if (e.PropertyName == nameof(FirstFrameWaitViewModel.IsTimedOut))
        {
            if (wait.IsTimedOut == _lastTimedOut)
            {
                return;
            }
            _lastTimedOut = wait.IsTimedOut;
            if (wait.IsTimedOut)
            {
                RequestTimeoutFocus();
            }
            else
            {
                _pendingTimeoutFocus = false;
                // 继续等待/断开重试后原按钮折叠：把焦点迁移到当前可见默认按钮（FFW-06）。
                FocusWaitDefaultButtonIfActive();
            }
        }
    }

    private void OnRemotePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is null || _windowClosed)
        {
            return;
        }
        var wait = _vm.Wait;
        if (!wait.IsVisible || wait.IsFading)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (wait.CancelCommand.CanExecute(null))
            {
                e.Handled = true;
                wait.CancelCommand.Execute(null);
            }
            return;
        }
        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            ShowOrUpdateWaitOverlay();
            var overlay = _waitOverlay;
            if (overlay is null || overlay.IsClosed)
            {
                return;
            }
            overlay.Activate();
            overlay.FocusDefaultButton();
        }
    }

    private void OnWindowActivated()
    {
        if (_windowClosed || _vm is null)
        {
            return;
        }
        if (_pendingTimeoutFocus && _vm.Wait.IsTimedOut)
        {
            FocusTimeoutDefault();
        }
    }

    private void OnWindowStateChanged()
    {
        if (_vm is null || _windowClosed)
        {
            return;
        }
        if (WindowState == WindowState.Minimized)
        {
            if (_waitOverlay is { IsClosed: false } overlay)
            {
                try
                {
                    overlay.Hide();
                }
                catch (Exception ex)
                {
                    _vm.HandleLog($"[ui] 隐藏等待覆盖层失败已忽略: {ex.Message}");
                }
            }
            return;
        }
        if (!_vm.Wait.IsVisible)
        {
            if (_vm.CanSendInput)
            {
                FocusVideoSurface();
            }
            return;
        }
        if (_vm.Wait.IsFading)
        {
            // 最小化/恢复期间仍处于 Fading：直接视为淡出完成，不重现可交互等待层（FFW-02）。
            int attemptId = _vm.Wait.AttemptId;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm is not null && !_windowClosed)
                {
                    _vm.CompleteWaitFade(attemptId);
                }
            }), DispatcherPriority.Normal);
            return;
        }
        ShowOrUpdateWaitOverlay();
        if (_vm.Wait.IsTimedOut)
        {
            RequestTimeoutFocus();
        }
        else if (_vm.CanSendInput)
        {
            FocusVideoSurface();
        }
    }

    private bool IsRemoteWindowForeground => IsActive || _waitOverlay is { IsClosed: false, IsActive: true };

    private void RequestTimeoutFocus()
    {
        if (_vm is null || _windowClosed || !_vm.Wait.IsTimedOut)
        {
            return;
        }
        if (WindowState == WindowState.Minimized || !IsVisible || !IsRemoteWindowForeground)
        {
            // 应用在后台/最小化时不抢前台焦点，等主窗口 Activated 或恢复后再聚焦（FFW-10）。
            _pendingTimeoutFocus = true;
            return;
        }
        FocusTimeoutDefault();
    }

    private void FocusTimeoutDefault()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm is null || _windowClosed || !_vm.Wait.IsTimedOut)
            {
                return;
            }
            if (WindowState == WindowState.Minimized || !IsVisible || !IsRemoteWindowForeground)
            {
                _pendingTimeoutFocus = true;
                return;
            }
            if (_waitOverlay is null || _waitOverlay.IsClosed)
            {
                ShowOrUpdateWaitOverlay();
            }
            var overlay = _waitOverlay;
            if (overlay is null || overlay.IsClosed)
            {
                return;
            }
            _pendingTimeoutFocus = false;
            if (!overlay.IsActive)
            {
                overlay.Activate();
            }
            overlay.FocusDefaultButton();
        }), DispatcherPriority.Input);
    }

    private void FocusWaitDefaultButtonIfActive()
    {
        if (_vm is null || _windowClosed)
        {
            return;
        }
        if (!_vm.Wait.IsVisible || _vm.Wait.IsFading)
        {
            return;
        }
        if (WindowState == WindowState.Minimized || !IsVisible || !IsRemoteWindowForeground)
        {
            return;
        }
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm is null || _windowClosed || !_vm.Wait.IsVisible || _vm.Wait.IsFading)
            {
                return;
            }
            if (WindowState == WindowState.Minimized || !IsVisible || !IsRemoteWindowForeground)
            {
                return;
            }
            if (_waitOverlay is null || _waitOverlay.IsClosed)
            {
                ShowOrUpdateWaitOverlay();
            }
            var overlay = _waitOverlay;
            if (overlay is null || overlay.IsClosed)
            {
                return;
            }
            if (!overlay.IsActive)
            {
                overlay.Activate();
            }
            overlay.FocusDefaultButton();
        }), DispatcherPriority.Input);
    }

    private FirstFrameWaitOverlayWindow EnsureWaitOverlay()
    {
        if (_waitOverlay is { IsClosed: false } existing)
        {
            return existing;
        }
        if (_waitOverlay is not null)
        {
            _waitOverlay.Closed -= OnWaitOverlayClosed;
            _waitOverlay = null;
        }
        var overlay = new FirstFrameWaitOverlayWindow
        {
            Owner = this,
            DataContext = _vm?.Wait,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        overlay.Closed += OnWaitOverlayClosed;
        _waitOverlay = overlay;
        return overlay;
    }

    private void OnWaitOverlayClosed(object? sender, EventArgs e)
    {
        if (sender is not FirstFrameWaitOverlayWindow overlay)
        {
            return;
        }
        overlay.Closed -= OnWaitOverlayClosed;
        if (!ReferenceEquals(_waitOverlay, overlay))
        {
            return;
        }
        _waitOverlay = null;
        _waitFadeAttemptId = -1;
        if (_windowClosed || _vm is null)
        {
            return;
        }
        if (_vm.Wait.IsFading)
        {
            // 淡出中覆盖层被外部关闭：立即完成淡出进入 Streaming，避免状态机卡死（FFW-01）。
            int attemptId = _vm.Wait.AttemptId;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm is not null && !_windowClosed)
                {
                    _vm.CompleteWaitFade(attemptId);
                }
            }), DispatcherPriority.Normal);
        }
        else if (_vm.Wait.IsVisible)
        {
            // 等待/超时态覆盖层被外部关闭：重建等待层，不暴露黑窗（FFW-01）。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm is null || _windowClosed || !_vm.Wait.IsVisible)
                {
                    return;
                }
                if (_vm.Wait.IsFading)
                {
                    int attemptId = _vm.Wait.AttemptId;
                    _vm.CompleteWaitFade(attemptId);
                    return;
                }
                ShowOrUpdateWaitOverlay();
            }), DispatcherPriority.Normal);
        }
    }

    private void ShowOrUpdateWaitOverlay()
    {
        if (_windowClosed || _vm is null || !_vm.Wait.IsVisible)
        {
            return;
        }
        var wait = _vm.Wait;
        if (wait.IsFading)
        {
            // Fading 保持淡出中的覆盖层状态：绝不重置为 Opaque/可交互（FFW-02）。
            if (_waitOverlay is { IsClosed: false } fadingOverlay)
            {
                fadingOverlay.IsHitTestVisible = false;
            }
            return;
        }
        if (WindowState == WindowState.Minimized)
        {
            if (_waitOverlay is { IsClosed: false } hiddenOverlay)
            {
                try
                {
                    hiddenOverlay.Hide();
                }
                catch (Exception ex)
                {
                    _vm.HandleLog($"[ui] 隐藏等待覆盖层失败已忽略: {ex.Message}");
                }
            }
            return;
        }
        var overlay = EnsureWaitOverlay();
        UpdateWaitOverlayBounds();
        if (!overlay.IsVisible)
        {
            overlay.Opacity = 1;
            overlay.IsHitTestVisible = true;
            try
            {
                overlay.Show();
            }
            catch (Exception ex)
            {
                _vm.HandleLog($"[ui] 显示等待覆盖层失败，已丢弃重建: {ex.Message}");
                if (ReferenceEquals(_waitOverlay, overlay))
                {
                    _waitOverlay = null;
                }
                overlay.Closed -= OnWaitOverlayClosed;
                return;
            }
            UpdateWaitOverlayBounds();
            AfterWaitOverlayShown();
        }
    }

    private void AfterWaitOverlayShown()
    {
        if (_vm is null || _windowClosed)
        {
            return;
        }
        if (_vm.Wait.IsTimedOut)
        {
            RequestTimeoutFocus();
        }
        else if (_focusWaitDefaultOnShow)
        {
            _focusWaitDefaultOnShow = false;
            FocusWaitDefaultButtonIfActive();
        }
    }

    private void StartWaitOverlayFade(int attemptId)
    {
        if (_waitFadeAttemptId == attemptId)
        {
            return;
        }
        _waitFadeAttemptId = attemptId;
        var overlay = _waitOverlay;
        // 最小化/隐藏窗口上不做淡出动画：直接视为淡出完成，恢复后直接显示视频（FFW-02）。
        if (WindowState == WindowState.Minimized || !IsVisible || overlay is null || overlay.IsClosed)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm is not null && !_windowClosed)
                {
                    _vm.CompleteWaitFade(attemptId);
                }
            }), DispatcherPriority.Normal);
            return;
        }
        overlay.BeginFade(() =>
        {
            if (_vm is null || _windowClosed)
            {
                return;
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm is not null && !_windowClosed)
                {
                    _vm.CompleteWaitFade(attemptId);
                }
            }), DispatcherPriority.Normal);
        });
    }

    private void CloseWaitOverlay()
    {
        var overlay = _waitOverlay;
        _waitOverlay = null;
        _waitFadeAttemptId = -1;
        if (overlay is null)
        {
            return;
        }
        try
        {
            overlay.Closed -= OnWaitOverlayClosed;
            overlay.AllowClose = true;
            if (!overlay.IsClosed)
            {
                overlay.Close();
            }
        }
        catch
        {
        }
    }

    private void UpdateWaitOverlayBounds()
    {
        if (_waitOverlay is null || !IsLoaded || _windowClosed)
        {
            return;
        }
        try
        {
            double widthDip = VideoArea.ActualWidth;
            double heightDip = VideoArea.ActualHeight;
            if (widthDip < 1 || heightDip < 1)
            {
                return;
            }
            var dpi = VisualTreeHelper.GetDpi(this);
            Point areaTopLeft = VideoArea.PointToScreen(new Point(0, 0));
            int x = (int)Math.Round(areaTopLeft.X);
            int y = (int)Math.Round(areaTopLeft.Y);
            int w = Math.Max(1, (int)Math.Round(widthDip * dpi.DpiScaleX));
            int h = Math.Max(1, (int)Math.Round(heightDip * dpi.DpiScaleY));
            _waitOverlay.Left = x / dpi.DpiScaleX;
            _waitOverlay.Top = y / dpi.DpiScaleY;
            _waitOverlay.Width = widthDip;
            _waitOverlay.Height = heightDip;
            IntPtr hwnd = new WindowInteropHelper(_waitOverlay).Handle;
            if (hwnd != IntPtr.Zero && _waitOverlay.IsVisible)
            {
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SwpNoZOrder | SwpNoActivate);
            }
        }
        catch
        {
        }
    }

    private void UpdateLayoutDepended()
    {
        UpdatePopupOffsets();
        UpdateVideoBounds();
        UpdateWaitOverlayBounds();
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
        ShortcutsPopup.HorizontalOffset = Math.Max(8, (width - 520) / 2);
        ShortcutsPopup.VerticalOffset = Math.Max(70, (height - 430) / 2);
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

    // ===== 原生视频子窗口输入捕获（信道 2） =====

    private void InstallInputHook()
    {
        if (_videoHwnd == IntPtr.Zero || _inputHooked)
        {
            return;
        }
        _childWndProc = VideoChildWndProc;
        IntPtr old = SetWindowLongPtr(_videoHwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_childWndProc));
        if (old != IntPtr.Zero)
        {
            _oldChildWndProc = old;
            _inputHooked = true;
        }
    }

    private IntPtr VideoChildWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        RemoteViewModel? vm = _vm;
        switch (msg)
        {
            case WmMouseMove:
                if (vm is not null && vm.CanSendInput && TryGetNormalizedPoint(hWnd, lParam, out int moveX, out int moveY))
                {
                    vm.OnRemoteMouseMove(moveX, moveY);
                    return IntPtr.Zero;
                }
                break;

            case WmLeftButtonDown:
            case WmRightButtonDown:
            case WmMiddleButtonDown:
            case WmXButtonDown:
                SetFocus(hWnd);
                if (vm is not null && vm.CanSendInput && TryGetNormalizedPoint(hWnd, lParam, out int downX, out int downY))
                {
                    InputMouseButton button = ResolveMouseButton(msg, wParam);
                    SetCapture(hWnd);
                    vm.OnRemoteMouseButton(button, down: true, downX, downY);
                    return IntPtr.Zero;
                }
                break;

            case WmLeftButtonUp:
            case WmRightButtonUp:
            case WmMiddleButtonUp:
            case WmXButtonUp:
                if (vm is not null && vm.CanSendInput && TryGetNormalizedPoint(hWnd, lParam, out int upX, out int upY))
                {
                    InputMouseButton button = ResolveMouseButton(msg, wParam);
                    vm.OnRemoteMouseButton(button, down: false, upX, upY);
                }
                ReleaseCapture();
                if (vm is not null && vm.CanSendInput)
                {
                    return IntPtr.Zero;
                }
                break;

            case WmMouseWheel:
                if (vm is not null && vm.CanSendInput && TryGetNormalizedWheelPoint(hWnd, lParam, out int wheelX, out int wheelY))
                {
                    int delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                    vm.OnRemoteMouseWheel(delta, wheelX, wheelY);
                    return IntPtr.Zero;
                }
                break;

            case WmKeyDown:
            case WmSysKeyDown:
            case WmKeyUp:
            case WmSysKeyUp:
                if (vm is not null)
                {
                    bool down = msg is WmKeyDown or WmSysKeyDown;
                    ushort vk = (ushort)(wParam.ToInt64() & 0xFFFF);
                    // 本机全屏快捷键 Ctrl+Alt+F（不转发到被控端）。
                    if (down && vk == VkF && IsKeyDown(VkControl) && IsKeyDown(VkMenu))
                    {
                        vm.ToggleFullscreenCommand.Execute(null);
                        return IntPtr.Zero;
                    }
                    if (vm.CanSendInput)
                    {
                        long lp = lParam.ToInt64();
                        ushort scan = (ushort)((lp >> 16) & 0xFF);
                        bool extended = ((lp >> 24) & 1) != 0 || InputKeyMap.IsExtendedVirtualKey(vk);
                        vm.OnRemoteKey(down, vk, scan, extended);
                        return IntPtr.Zero;
                    }
                }
                break;

            case WmKillFocus:
                vm?.ReleaseInput();
                ReleaseCapture();
                break;
        }
        return CallWindowProcW(_oldChildWndProc, hWnd, msg, wParam, lParam);
    }

    private static InputMouseButton ResolveMouseButton(uint msg, IntPtr wParam)
    {
        return msg switch
        {
            WmLeftButtonDown or WmLeftButtonUp => InputMouseButton.Left,
            WmRightButtonDown or WmRightButtonUp => InputMouseButton.Right,
            WmMiddleButtonDown or WmMiddleButtonUp => InputMouseButton.Middle,
            _ => ((wParam.ToInt64() >> 16) & 0xFFFF) == 2 ? InputMouseButton.X2 : InputMouseButton.X1,
        };
    }

    private static bool TryGetNormalizedPoint(IntPtr hwnd, IntPtr lParam, out int nx, out int ny)
    {
        nx = ny = 0;
        if (!GetClientRect(hwnd, out RectStruct rect))
        {
            return false;
        }
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }
        long lp = lParam.ToInt64();
        int x = unchecked((short)(lp & 0xFFFF));
        int y = unchecked((short)((lp >> 16) & 0xFFFF));
        nx = NormalizeTo65535(x, width);
        ny = NormalizeTo65535(y, height);
        return true;
    }

    private static bool TryGetNormalizedWheelPoint(IntPtr hwnd, IntPtr lParam, out int nx, out int ny)
    {
        nx = ny = 0;
        long lp = lParam.ToInt64();
        var point = new PointStruct
        {
            X = unchecked((short)(lp & 0xFFFF)),
            Y = unchecked((short)((lp >> 16) & 0xFFFF)),
        };
        if (!ScreenToClient(hwnd, ref point))
        {
            return false;
        }
        if (!GetClientRect(hwnd, out RectStruct rect))
        {
            return false;
        }
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }
        nx = NormalizeTo65535(point.X, width);
        ny = NormalizeTo65535(point.Y, height);
        return true;
    }

    private static int NormalizeTo65535(int value, int size)
    {
        if (size <= 1)
        {
            return 0;
        }
        double clamped = Math.Clamp(value, 0, size - 1);
        return (int)Math.Round(clamped * 65535.0 / (size - 1));
    }

    private static bool IsKeyDown(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0;
}
