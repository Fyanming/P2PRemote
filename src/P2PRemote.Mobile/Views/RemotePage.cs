using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using P2PRemote.Mobile.Controls;
using P2PRemote.Mobile.Platforms.Android;
using P2PRemote.Mobile.Services;
using P2PRemote.Session.Input;
using P2PRemote.Video;
using DeviceInfo = P2PRemote.Session.Auth.DeviceInfo;
using DroidMotionEvent = global::Android.Views.MotionEvent;
using DroidSurface = global::Android.Views.Surface;

namespace P2PRemote.Mobile.Views;

/// <summary>
/// 远控页：全屏视频 + 触摸注入 + 悬浮工具条。
/// 触摸手势：单指拖动=移动鼠标 / 单击=左键 / 长按=右键 / 双指拖动=滚轮 / 双击=左键双击。
/// </summary>
public class RemotePage : ContentPage
{
    private readonly AuthService _auth;
    private readonly DeviceInfo _device;
    private readonly VideoSurfaceView _surface = new() { KeepScreenOn = true };
    private readonly ActivityIndicator _spinner = new();
    private readonly Label _stateTitle = new();
    private readonly Label _stateDetail = new();
    private readonly Button _retryButton = new();
    private readonly Grid _overlay = new();
    private readonly Grid _root;
    private readonly Label _fpsLabel = new();
    private readonly Label _diagText = new();
    private readonly Label _diagSummary = new();
    private Button _diagToggleButton = new();
    private Border _diagBorder = new();
    private bool _diagVisible;

    private RemoteConnectionService? _connection;
    private AndroidH264Decoder? _decoder;
    private object? _surfaceHandle;
    private bool _connecting;
    private CancellationTokenSource? _connectCts;

    // 视频几何
    private int _remoteWidth;
    private int _remoteHeight;
    private long _frames;
    private long _lastFrames;
    private DateTime _lastFpsAt = DateTime.MinValue;

    // 触摸手势状态
    private int _gesturePointerCount;
    private float _downX;
    private float _downY;
    private float _lastX;
    private float _lastY;
    private long _downAtMs;
    private bool _movedBeyondClick;
    private bool _longPressFired;
    private bool _twoFingerMode;
    private float _twoFingerBaseY;
    private DateTime _lastTapAt = DateTime.MinValue;
    private float _lastTapX;
    private float _lastTapY;

    private const double ClickTimeoutMs = 260;
    private const double LongPressMs = 620;
    private const float ClickSlopPx = 18;
    private const float WheelStepPx = 36;

    public RemotePage(AuthService auth, DeviceInfo device)
    {
        _auth = auth;
        _device = device;
        Title = device.Name;
        BackgroundColor = Theme.Bg0;

        // 悬浮工具条
        var disconnectButton = MakeToolButton("断开", Theme.Danger, OnDisconnectClicked);
        var textButton = MakeToolButton("键盘", Theme.Brand500, OnTextInputClicked);
        var sasButton = MakeToolButton("Ctrl+Alt+Del", Theme.Brand500, OnSasClicked);
        var fpsLabel = new Label
        {
            Text = "",
            FontSize = 11,
            TextColor = Color.FromRgba(1, 1, 1, 0.75),
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        _fpsLabel = fpsLabel;

        var toolbar = new HorizontalStackLayout
        {
            Spacing = 8,
            Padding = new Thickness(10, 8),
            HorizontalOptions = LayoutOptions.End,
            VerticalOptions = LayoutOptions.Start,
            Children = { fpsLabel, sasButton, textButton, disconnectButton },
        };

        // 状态遮罩
        _spinner.IsRunning = true;
        _spinner.Color = Theme.Brand500;
        _spinner.HorizontalOptions = LayoutOptions.Center;
        _stateTitle.FontSize = 18;
        _stateTitle.FontAttributes = FontAttributes.Bold;
        _stateTitle.TextColor = Colors.White;
        _stateTitle.HorizontalTextAlignment = TextAlignment.Center;
        _stateTitle.HorizontalOptions = LayoutOptions.Center;
        _stateDetail.FontSize = 13;
        _stateDetail.TextColor = Theme.Text3;
        _stateDetail.HorizontalTextAlignment = TextAlignment.Center;
        _stateDetail.HorizontalOptions = LayoutOptions.Center;
        _retryButton.Text = "重试";
        _retryButton.IsVisible = false;
        _retryButton.BackgroundColor = Theme.Brand500;
        _retryButton.TextColor = Colors.White;
        _retryButton.CornerRadius = 10;
        _retryButton.HeightRequest = 44;
        _retryButton.WidthRequest = 140;
        _retryButton.Clicked += async (_, _) => await ConnectAsync();
        _retryButton.HorizontalOptions = LayoutOptions.Center;

        _diagText.FontSize = 10;
        _diagText.TextColor = Theme.Text3;
        _diagText.LineBreakMode = LineBreakMode.NoWrap;
        _diagSummary.FontSize = 12;
        _diagSummary.TextColor = Theme.Text1;
        _diagSummary.LineBreakMode = LineBreakMode.WordWrap;
        var diagCopy = new Button
        {
            Text = "复制诊断",
            FontSize = 12,
            TextColor = Colors.White,
            BackgroundColor = Theme.Bg2,
            CornerRadius = 8,
            HeightRequest = 32,
            Padding = new Thickness(12, 0),
        };
        diagCopy.Clicked += async (_, _) =>
        {
            await Clipboard.SetTextAsync((_diagSummary.Text ?? "") + "\n----\n" + (_diagText.Text ?? ""));
            await DisplayAlert("已复制", "诊断信息已复制到剪贴板", "好");
        };
        var diagScroll = new ScrollView
        {
            Content = new VerticalStackLayout { Children = { _diagSummary, _diagText } },
            MaximumHeightRequest = 300,
        };
        var diagBorder = new Border
        {
            Content = diagScroll,
            BackgroundColor = Color.FromRgba(0, 0, 0, 0.45f),
            Stroke = Theme.Stroke,
            StrokeThickness = 1,
            Padding = new Thickness(8, 6),
            MaximumWidthRequest = 660,
            IsVisible = false,
        };
        _diagBorder = diagBorder;
        _diagToggleButton = new Button
        {
            Text = "查看诊断 ▸",
            FontSize = 12,
            TextColor = Theme.Text3,
            BackgroundColor = Colors.Transparent,
            BorderWidth = 0,
            HeightRequest = 30,
            Padding = new Thickness(8, 0),
        };
        _diagToggleButton.Clicked += (_, _) =>
        {
            _diagVisible = !_diagVisible;
            diagBorder.IsVisible = _diagVisible;
            _diagToggleButton.Text = _diagVisible ? "隐藏诊断 ▾" : "查看诊断 ▸";
        };

        _overlay.VerticalOptions = LayoutOptions.Center;
        _overlay.HorizontalOptions = LayoutOptions.Center;
        _overlay.RowSpacing = 12;
        _overlay.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _overlay.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _overlay.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _overlay.Children.Add(_spinner);
        _overlay.Children.Add(_stateTitle);
        var detailStack = new VerticalStackLayout { Spacing = 12, Children = { _stateDetail, _retryButton, diagCopy, _diagToggleButton } };
        _overlay.Children.Add(detailStack);
        Grid.SetRow(_spinner, 0);
        Grid.SetRow(_stateTitle, 1);
        Grid.SetRow(detailStack, 2);
        _overlay.Children.Add(diagBorder);
        Grid.SetRow(diagBorder, 3);
        _overlay.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        _root = new Grid { Children = { _surface, toolbar, _overlay } };

        Content = _root;

        _surface.TouchReceived += OnTouch;
        _surface.SurfaceCreated += OnSurfaceCreated;
        _surface.SurfaceDestroyed += OnSurfaceDestroyed;
    }

    private static Button MakeToolButton(string text, Color bg, EventHandler clicked)
    {
        var b = new Button
        {
            Text = text,
            FontSize = 13,
            TextColor = Colors.White,
            BackgroundColor = bg.WithAlpha(0.85f),
            CornerRadius = 18,
            Padding = new Thickness(14, 5),
            HeightRequest = 36,
        };
        b.Clicked += clicked;
        return b;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = ConnectAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        SaveWallpaper();
        _ = ShutdownAsync();
    }

    /// <summary>把当前远端画面截图存为设备卡片壁纸（PixelCopy，主线程）。</summary>
    private void SaveWallpaper()
    {
        var platformView = _surface.PlatformViewRef;
        if (platformView is null || _remoteWidth <= 0)
        {
            return;
        }
        MainThread.BeginInvokeOnMainThread(() =>
            DeviceWallpaperStore.SaveFromSurface(_device.DeviceId, platformView));
    }

    // ===== 连接 =====

    private async Task ConnectAsync()
    {
        if (_connecting)
        {
            return;
        }
        _connecting = true;
        _connectCts ??= new CancellationTokenSource();
        var ct = _connectCts.Token;

        // 关键：酒店/公共 Wi-Fi 若被系统判为"无互联网"，Android 会把默认网络切到蜂窝
        // （蜂窝 CGNAT 多为对称型，打洞无法会合）。连接前显式绑定到已验证的 Wi-Fi。
        string bindResult = AndroidPlatformSupport.BindToPreferredNetwork();
        OnLog($"[mobile] 网络绑定：{bindResult}");

        ShowOverlay(connected: false, "正在连接…", $"目标设备：{_device.DeviceId}", showRetry: false);
        UpdateSpinner(true);

        var service = new RemoteConnectionService(OnLog);
        _connection = service;
        try
        {
            var progress = new Progress<MobileConnectProgress>(p =>
                MainThread.BeginInvokeOnMainThread(() => _stateDetail.Text = p.Step));
            await service.ConnectAsync(
                _auth.State.DeviceId,
                _auth.State.DeviceSecret,
                _device.DeviceId,
                connectionPassword: null,
                accountToken: _auth.State.Token,
                progress,
                ct).ConfigureAwait(false);
            OnLog($"[mobile] 连接建立 path={service.LastPath} sameAccount={service.SameAccount}");

            // 等待 Surface 就绪
            object? surface = _surfaceHandle;
            for (int i = 0; i < 100 && surface is null; i++)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                surface = _surfaceHandle;
            }
            if (surface is null)
            {
                throw new InvalidOperationException("视频画面未就绪（Surface 未创建）");
            }

            var decoder = new AndroidH264Decoder((DroidSurface)surface, OnLog);
            decoder.FirstFrameRendered += OnFirstFrame;
            _decoder = decoder;
            var renderer = new SurfacePassthroughRenderer((w, h) =>
            {
                if (w > 0)
                {
                    _remoteWidth = w;
                    _remoteHeight = h;
                }
            });

            service.Controller!.HostHelloReceived += hello =>
            {
                if (hello.Width is int w && hello.Height is int h && w > 0 && h > 0)
                {
                    _remoteWidth = w;
                    _remoteHeight = h;
                }
            };

            await service.StartSessionAsync(decoder, renderer, _auth.State.DeviceId, ct).ConfigureAwait(false);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                ShowOverlay(connected: true, "", "", false);
                _stateDetail.Text = "等待首帧…";
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            OnLog($"[mobile] 连接失败: {ex.GetType().Name}: {ex.Message}");
            string summary = await Task.Run(() => DiagTail.Summarize()).ConfigureAwait(false);
            string diag = await Task.Run(() => DiagTail.LoadTail(60)).ConfigureAwait(false);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                ShowOverlay(connected: false, "连接失败", ex.Message, showRetry: true);
                _diagSummary.Text = summary;
                _diagText.Text = diag;
                _diagVisible = true;
                _diagBorder.IsVisible = true;
                _diagToggleButton.Text = "隐藏诊断 ▾";
                UpdateSpinner(false);
            });
        }
        finally
        {
            _connecting = false;
        }
    }

    private async Task ShutdownAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
        if (_decoder is not null)
        {
            await _decoder.DisposeAsync();
            _decoder = null;
        }
    }

    private async void OnDisconnectClicked(object? sender, EventArgs e)
    {
        var confirmed = await DisplayAlert("断开连接", $"确定断开与 {_device.Name} 的远控会话？", "断开", "取消");
        if (!confirmed)
        {
            return;
        }
        SaveWallpaper();
        await ShutdownAsync();
        await Navigation.PopAsync();
    }

    private void OnSasClicked(object? sender, EventArgs e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _connection?.Controller!.SendSasAsync()!;
            }
            catch (Exception ex)
            {
                OnLog($"[mobile] SAS 发送失败: {ex.Message}");
            }
        });
    }

    private async void OnTextInputClicked(object? sender, EventArgs e)
    {
        string? text = await DisplayPromptAsync("发送文本", "将逐键发送到远端（支持字母/数字/空格/回车）", "发送", "取消");
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        await Task.Run(() => SendText(text));
    }

    private void SendText(string text)
    {
        var input = _connection?.Input;
        if (input is null)
        {
            return;
        }
        foreach (char c in text)
        {
            ushort? vk = ToVirtualKey(c);
            if (vk is null)
            {
                continue;
            }
            input.SendKey(true, vk.Value, 0, false);
            input.SendKey(false, vk.Value, 0, false);
        }
    }

    private static ushort? ToVirtualKey(char c)
    {
        return c switch
        {
            >= 'a' and <= 'z' => (ushort)(c - 'a' + 0x41),
            >= 'A' and <= 'Z' => (ushort)(c - 'A' + 0x41),
            >= '0' and <= '9' => (ushort)c,
            ' ' => 0x20,
            '\r' or '\n' => 0x0D,
            (char)8 => 0x08,
            '.' => 0xBE,
            ',' => 0xBC,
            '-' => 0xBD,
            '=' => 0xBB,
            '/' => 0xBF,
            ';' => 0xBA,
            _ => null,
        };
    }

    // ===== Surface 生命周期 =====

    private void OnSurfaceCreated(object surface)
    {
        _surfaceHandle = surface;
        OnLog("[mobile] Surface 已创建");
    }

    private void OnSurfaceDestroyed()
    {
        _surfaceHandle = null;
        OnLog("[mobile] Surface 已销毁");
    }

    private void OnFirstFrame(int w, int h)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _remoteWidth = w;
            _remoteHeight = h;
            ShowOverlay(connected: true, "", "", false);
        });
        OnLog($"[mobile] 首帧渲染 {w}x{h}");
    }

    private void OnLog(string message)
    {
        System.Diagnostics.Debug.WriteLine(message);
        // 不落盘：移动端日志经 DiagnosticLog 由 Session 层自行记录
    }

    // ===== 触摸手势 =====

    private void OnTouch(object rawEvent)
    {
        var e = (DroidMotionEvent)rawEvent;
        var input = _connection?.Input;
        if (input is null || _remoteWidth <= 0)
        {
            return;
        }

        int viewW = _surface.Width > 0 ? (int)_surface.Width : 1;
        int viewH = _surface.Height > 0 ? (int)_surface.Height : 1;
        double scale = Math.Min((double)viewW / _remoteWidth, (double)viewH / _remoteHeight);
        double offsetX = (viewW - _remoteWidth * scale) / 2;
        double offsetY = (viewH - _remoteHeight * scale) / 2;

        void MoveTo(float x, float y)
        {
            int vx = ClampCoord((x - offsetX) / scale / _remoteWidth * 65535.0);
            int vy = ClampCoord((y - offsetY) / scale / _remoteHeight * 65535.0);
            input.SendMouseMove(vx, vy);
        }
        void Click(MouseButton button, int x, int y)
        {
            int vx = ClampCoord((x - offsetX) / scale / _remoteWidth * 65535.0);
            int vy = ClampCoord((y - offsetY) / scale / _remoteHeight * 65535.0);
            input.SendMouseButton(button, true, vx, vy);
            input.SendMouseButton(button, false, vx, vy);
        }

        switch (e.ActionMasked)
        {
            case global::Android.Views.MotionEventActions.Down:
                _gesturePointerCount = 1;
                _downX = _lastX = e.GetX();
                _downY = _lastY = e.GetY();
                _downAtMs = Environment.TickCount64;
                _movedBeyondClick = false;
                _longPressFired = false;
                _twoFingerMode = false;
                MoveTo(_lastX, _lastY);
                break;

            case global::Android.Views.MotionEventActions.PointerDown:
                _gesturePointerCount++;
                if (_gesturePointerCount >= 2)
                {
                    _twoFingerMode = true;
                    _twoFingerBaseY = e.GetY(1);
                }
                break;

            case global::Android.Views.MotionEventActions.Move:
                if (_twoFingerMode && e.PointerCount >= 2)
                {
                    // 双指纵向滑动 → 滚轮
                    float dy = _twoFingerBaseY - e.GetY(1);
                    int steps = (int)(dy / WheelStepPx);
                    if (steps != 0)
                    {
                        _twoFingerBaseY -= steps * WheelStepPx;
                        int delta = Math.Clamp(steps * 120, -InputEvent.MaxWheelDelta, InputEvent.MaxWheelDelta);
                        MoveTo(e.GetX(), e.GetY());
                        input.SendMouseWheel(delta, ClampCoord((e.GetX() - offsetX) / scale / _remoteWidth * 65535.0),
                            ClampCoord((e.GetY() - offsetY) / scale / _remoteHeight * 65535.0));
                    }
                }
                else if (_gesturePointerCount == 1)
                {
                    float x = e.GetX();
                    float y = e.GetY();
                    MoveTo(x, y);
                    if (Math.Abs(x - _downX) > ClickSlopPx || Math.Abs(y - _downY) > ClickSlopPx)
                    {
                        _movedBeyondClick = true;
                    }
                    _lastX = x;
                    _lastY = y;
                }
                break;

            case global::Android.Views.MotionEventActions.Up:
            case global::Android.Views.MotionEventActions.PointerUp:
                _gesturePointerCount = Math.Max(0, _gesturePointerCount - 1);
                if (_twoFingerMode)
                {
                    if (_gesturePointerCount <= 1)
                    {
                        _twoFingerMode = false;
                    }
                    break;
                }
                if (_gesturePointerCount == 0)
                {
                    long elapsed = Environment.TickCount64 - _downAtMs;
                    float dx = Math.Abs(e.GetX() - _downX);
                    float dy2 = Math.Abs(e.GetY() - _downY);
                    if (!_movedBeyondClick && elapsed < LongPressMs && dx < ClickSlopPx && dy2 < ClickSlopPx)
                    {
                        // 双击检测（快速两次 tap）
                        DateTime now = DateTime.UtcNow;
                        if ((now - _lastTapAt).TotalMilliseconds < 300 &&
                            Math.Abs(e.GetX() - _lastTapX) < ClickSlopPx &&
                            Math.Abs(e.GetY() - _lastTapY) < ClickSlopPx)
                        {
                            Click(MouseButton.Left, (int)e.GetX(), (int)e.GetY());
                            Click(MouseButton.Left, (int)e.GetX(), (int)e.GetY());
                            _lastTapAt = DateTime.MinValue;
                        }
                        else
                        {
                            Click(MouseButton.Left, (int)e.GetX(), (int)e.GetY());
                            _lastTapAt = now;
                            _lastTapX = e.GetX();
                            _lastTapY = e.GetY();
                        }
                    }
                    else if (_movedBeyondClick)
                    {
                        // 拖动结束：确保鼠标位置同步（不需要额外事件）
                    }
                }
                break;

            case global::Android.Views.MotionEventActions.Cancel:
                _gesturePointerCount = 0;
                _twoFingerMode = false;
                break;
        }

        UpdateFpsLabel();
    }

    private static int ClampCoord(double v) =>
        (int)Math.Clamp(Math.Round(v), InputEvent.MinCoordinate, InputEvent.MaxCoordinate);

    private void UpdateFpsLabel()
    {
        _frames++;
        DateTime now = DateTime.UtcNow;
        if (_lastFpsAt == DateTime.MinValue)
        {
            _lastFpsAt = now;
            return;
        }
        if ((now - _lastFpsAt).TotalSeconds >= 2)
        {
            double fps = (_frames - _lastFrames) / (now - _lastFpsAt).TotalSeconds;
            _lastFpsAt = now;
            _lastFrames = _frames;
            MainThread.BeginInvokeOnMainThread(() =>
                _fpsLabel.Text = _remoteWidth > 0 ? $"{_remoteWidth}x{_remoteHeight} · {fps:F0}fps" : "");
        }
    }

    private void ShowOverlay(bool connected, string title, string detail, bool showRetry)
    {
        _overlay.IsVisible = !connected;
        _stateTitle.Text = title;
        _stateDetail.Text = detail;
        _retryButton.IsVisible = showRetry;
        if (!connected && string.IsNullOrEmpty(detail))
        {
            _stateDetail.Text = "";
        }
    }

    private void UpdateSpinner(bool running) => _spinner.IsRunning = running;
}
