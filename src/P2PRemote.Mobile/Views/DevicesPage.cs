using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using P2PRemote.Mobile.Services;
using DeviceInfo = P2PRemote.Session.Auth.DeviceInfo;

namespace P2PRemote.Mobile.Views;

/// <summary>
/// 设备列表页（对标 UU 远程手机版「我的设备」）：
/// 顶部标题栏 + 两列卡片流；卡片 = 壁纸区（远端画面快照/默认壁纸）
/// + 右上角状态胶囊 + 底部磨砂信息层（名称 / 设备码 / 立即连接按钮）。
/// 动效：进场 8px 上移淡入逐卡错峰；按压缩放 0.97。
/// </summary>
public class DevicesPage : ContentPage
{
    private readonly AuthService _auth;
    private readonly Grid _cardsGrid = new();
    private readonly Label _empty = new();
    private readonly Label _error = new();
    private List<DeviceInfo> _devices = new();

    public DevicesPage(AuthService auth)
    {
        _auth = auth;
        Title = "我的设备";
        BackgroundColor = Theme.Bg0;
        NavigationPage.SetHasNavigationBar(this, false);

        // ===== 顶部标题栏 =====
        var userLabel = new Label
        {
            Text = $"账号：{_auth.State.Username}",
            FontSize = 12,
            TextColor = Theme.Text2,
            VerticalOptions = LayoutOptions.Center,
        };
        var refreshButton = new Button
        {
            Text = "刷新",
            FontSize = 13,
            TextColor = Theme.Text1,
            BackgroundColor = Theme.Bg2,
            CornerRadius = 16,
            Padding = new Thickness(14, 0),
            HeightRequest = 32,
            VerticalOptions = LayoutOptions.Center,
        };
        refreshButton.Clicked += async (_, _) => await LoadDevicesAsync();

        var header = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            Padding = new Thickness(20, 14, 20, 4),
            Children = { userLabel, refreshButton },
        };
        var title = new Label
        {
            Text = "我的设备",
            FontSize = 26,
            FontAttributes = FontAttributes.Bold,
            TextColor = Theme.Text1,
            Padding = new Thickness(20, 8, 20, 12),
        };

        // ===== 卡片流（两列）=====
        _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _cardsGrid.ColumnSpacing = 12;
        _cardsGrid.RowSpacing = 0;
        _cardsGrid.Padding = 16;

        _empty.Text = "账号下暂无设备\n在 Windows 端登录 P2PRemote 后这里会出现你的电脑";
        _empty.TextColor = Theme.Text3;
        _empty.FontSize = 14;
        _empty.HorizontalTextAlignment = TextAlignment.Center;
        _empty.Padding = 40;
        _empty.IsVisible = false;

        _error.TextColor = Theme.Danger;
        _error.FontSize = 13;
        _error.IsVisible = false;
        _error.Padding = new Thickness(20, 0);

        var scroll = new ScrollView
        {
            Content = new StackLayout { Spacing = 0, Children = { _cardsGrid, _empty } },
        };

        Content = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
            Children = { header, title, _error, scroll },
        };
        Grid.SetRow(_error, 2);
        Grid.SetRow(scroll, 3);

        DeviceWallpaperStore.WallpaperSaved += OnWallpaperSaved;
        _ = LoadDevicesAsync();
    }

    private void OnWallpaperSaved(string deviceId)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var card = _cardsGrid.Children.OfType<DeviceCard>().FirstOrDefault(c => c.Device.DeviceId == deviceId);
            card?.RefreshWallpaper();
        });
    }

    private async Task LoadDevicesAsync()
    {
        _error.IsVisible = false;
        try
        {
            var devices = await _auth.RefreshDevicesAsync();
            _devices = devices.ToList();
            RebuildCards();
            _empty.IsVisible = _devices.Count == 0;
        }
        catch (Exception ex)
        {
            ShowError($"获取设备列表失败：{ex.Message}");
        }
    }

    private void RebuildCards()
    {
        _cardsGrid.Children.Clear();
        int index = 0;
        foreach (var device in _devices)
        {
            var card = new DeviceCard(device, OnConnectClicked);
            _cardsGrid.Children.Add(card);
            Grid.SetRow(card, index / 2);
            Grid.SetColumn(card, index % 2);
            // 进场动效：8px 上移 + 淡入，逐卡错峰 40ms
            card.Opacity = 0;
            card.TranslationY = 8;
            _ = AnimateCardIn(card, index * 40);
            index++;
        }
    }

    private static async Task AnimateCardIn(VisualElement card, int delayMs)
    {
        if (delayMs > 0)
        {
            await Task.Delay(delayMs);
        }
        await card.FadeTo(1, 240, Easing.CubicOut);
        await card.TranslateTo(0, 0, 240, Easing.CubicOut);
    }

    private void OnConnectClicked(DeviceInfo device)
    {
        Navigation.PushAsync(new RemotePage(_auth, device));
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = !string.IsNullOrEmpty(message);
    }

    /// <summary>
    /// 设备卡片（UU 风格）：壁纸区 + 状态胶囊 + 磨砂信息层 + 立即连接按钮。
    /// </summary>
    private sealed class DeviceCard : Border
    {
        public DeviceInfo Device { get; }
        private readonly Action<DeviceInfo> _onConnect;
        private readonly Image? _wallpaper;
        private readonly Label _statusText;

        public DeviceCard(DeviceInfo device, Action<DeviceInfo> onConnect)
        {
            Device = device;
            _onConnect = onConnect;

            string name = string.IsNullOrWhiteSpace(device.Name) ? $"设备 {MaskId(device.DeviceId)}" : device.Name;

            // ---- 壁纸区 ----
            _wallpaper = new Image
            {
                Aspect = Aspect.AspectFill,
                Source = DeviceWallpaperStore.Load(device.DeviceId),
                IsVisible = DeviceWallpaperStore.Exists(device.DeviceId),
            };
            var defaultWallpaper = new Border
            {
                Background = Theme.DefaultWallpaperBrush(),
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(12) },
            };
            var wallpaperGlyph = new Label
            {
                Text = "🖥️",
                FontSize = 30,
                Opacity = 0.5,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
            };
            defaultWallpaper.Content = wallpaperGlyph;

            _statusText = new Label { Text = "在线", FontSize = 11, TextColor = Colors.White, VerticalOptions = LayoutOptions.Center };
            var statusDot = new BoxView { Color = Theme.Online, WidthRequest = 6, HeightRequest = 6, CornerRadius = 3, VerticalOptions = LayoutOptions.Center };
            var statusPill = new HorizontalStackLayout { Spacing = 5, Padding = new Thickness(8, 4), Children = { statusDot, _statusText } };
            var statusBorder = new Border
            {
                Content = statusPill,
                BackgroundColor = Color.FromRgba(0, 0, 0, 0.45),
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(10) },
                Padding = 0,
                HorizontalOptions = LayoutOptions.End,
                VerticalOptions = LayoutOptions.Start,
                Margin = new Thickness(0, 8, 8, 0),
            };

            var wallpaperHost = new Grid
            {
                HeightRequest = 110,
                Children = { defaultWallpaper, _wallpaper, statusBorder },
            };

            // ---- 信息层（磨砂底）----
            var nameLabel = new Label
            {
                Text = name,
                FontSize = 15,
                FontAttributes = FontAttributes.Bold,
                TextColor = Theme.Text1,
                LineBreakMode = LineBreakMode.TailTruncation,
                MaxLines = 1,
            };
            var idLabel = new Label
            {
                Text = $"Windows · {MaskId(device.DeviceId)}",
                FontSize = 12,
                TextColor = Theme.Text3,
            };
            var connectButton = new Button
            {
                Text = "立即连接",
                FontSize = 13.5,
                FontAttributes = FontAttributes.Bold,
                TextColor = Colors.White,
                BackgroundColor = Colors.Transparent,
                CornerRadius = 12,
                HeightRequest = 40,
            };
            connectButton.Background = Theme.BrandGradient(vertical: true);
            connectButton.Clicked += (_, _) => _ = PressThenConnect();

            var info = new VerticalStackLayout
            {
                Spacing = 6,
                Padding = new Thickness(12, 10, 12, 12),
                BackgroundColor = Color.FromRgba(0.09, 0.11, 0.16, 0.92),
                Children = { nameLabel, idLabel, connectButton },
            };

            var root = new Grid
            {
                RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) },
            };
            root.Add(wallpaperHost); Grid.SetRow(wallpaperHost, 0);
            root.Add(info); Grid.SetRow(info, 1);

            Stroke = Theme.Stroke;
            StrokeThickness = 1;
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(16) };
            BackgroundColor = Theme.Bg1;
            Content = root;

            var tap = new TapGestureRecognizer
            {
                Command = new Command(() => _ = PressThenConnect()),
                NumberOfTapsRequired = 1,
            };
            GestureRecognizers.Add(tap);
        }

        private async Task PressThenConnect()
        {
            try
            {
                await this.ScaleTo(0.97, 110, Easing.CubicOut);
                await this.ScaleTo(1.0, 180, Easing.CubicOut);
            }
            catch
            {
            }
            _onConnect(Device);
        }

        public void RefreshWallpaper()
        {
            if (DeviceWallpaperStore.Exists(Device.DeviceId) && _wallpaper is not null)
            {
                _wallpaper.Source = DeviceWallpaperStore.Load(Device.DeviceId);
                _wallpaper.IsVisible = true;
            }
        }

        private static string MaskId(string id) =>
            id.Length <= 8 ? id : $"{id[..4]}····{id[^4..]}";
    }
}
