using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using P2PRemote.Mobile.Services;
using DeviceInfo = P2PRemote.Session.Auth.DeviceInfo;

namespace P2PRemote.Mobile.Views;

/// <summary>
/// 设备列表页：拉取账号下设备，点击目标设备发起远控（同账号免密，跨账号需设备连接密码）。
/// </summary>
public class DevicesPage : ContentPage
{
    private readonly AuthService _auth;
    private readonly CollectionView _list;
    private readonly Label _error = new();
    private readonly ActivityIndicator _loading = new();
    private List<DeviceInfo> _devices = new();

    public DevicesPage(AuthService auth)
    {
        _auth = auth;
        Title = "我的设备";
        BackgroundColor = Theme.BgWindow;

        var refreshButton = new Button
        {
            Text = "刷新",
            FontSize = 14,
            TextColor = Theme.Brand500,
            BackgroundColor = Colors.Transparent,
            BorderColor = Theme.Brand200,
            BorderWidth = 1,
            CornerRadius = 8,
            Padding = new Thickness(14, 6),
            HeightRequest = 36,
        };
        refreshButton.Clicked += async (_, _) => await LoadDevicesAsync();

        var userLabel = new Label
        {
            Text = $"账号：{auth.State.Username}",
            FontSize = 14,
            TextColor = Theme.Text2,
            VerticalOptions = LayoutOptions.Center,
        };

        _error.TextColor = Theme.Danger;
        _error.FontSize = 13;
        _error.IsVisible = false;

        _loading.IsRunning = true;
        _loading.IsVisible = false;
        _loading.HorizontalOptions = LayoutOptions.Center;

        _list = new CollectionView
        {
            ItemTemplate = BuildDeviceTemplate(),
            SelectionMode = SelectionMode.Single,
            Margin = new Thickness(0, 8, 0, 0),
        };
        _list.SelectionChanged += OnDeviceSelected;

        Content = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
            Padding = 16,
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
                    Children = { userLabel, refreshButton },
                },
                _error,
                _list,
            },
        };
        Grid.SetRow(_error, 1);
        Grid.SetRow(_list, 2);

        _ = LoadDevicesAsync();
    }

    private DataTemplate BuildDeviceTemplate()
    {
        return new DataTemplate(() =>
        {
            var name = new Label { FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = Theme.Text1 };
            name.SetBinding(Label.TextProperty, "Name");

            var deviceId = new Label { FontSize = 12, TextColor = Theme.Text3, Margin = new Thickness(0, 2, 0, 0) };
            deviceId.SetBinding(Label.TextProperty, "DisplayId");

            var inner = new VerticalStackLayout { Spacing = 0, Children = { name, deviceId } };

            var arrow = new Label
            {
                Text = "›",
                FontSize = 22,
                TextColor = Theme.Text4,
                VerticalOptions = LayoutOptions.Center,
            };

            var card = new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
                Padding = 18,
                BackgroundColor = Theme.BgCard,
                Children = { inner, arrow },
            };

            var wrap = new Border
            {
                Content = card,
                Stroke = Theme.Line,
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(12) },
                Margin = new Thickness(0, 0, 0, 10),
                Padding = 0,
            };
            return wrap;
        });
    }

    private class DeviceRow
    {
        public string Name { get; init; } = string.Empty;
        public string DisplayId { get; init; } = string.Empty;
        public DeviceInfo Device { get; init; } = null!;
    }

    private async Task LoadDevicesAsync()
    {
        _error.IsVisible = false;
        _loading.IsVisible = true;
        try
        {
            var devices = await _auth.RefreshDevicesAsync();
            _devices = devices.ToList();
            _list.ItemsSource = _devices.Select(d => new DeviceRow
            {
                Device = d,
                Name = string.IsNullOrWhiteSpace(d.Name) ? $"设备 {MaskId(d.DeviceId)}" : d.Name,
                DisplayId = $"设备号 {MaskId(d.DeviceId)}",
            }).ToList();
            if (_devices.Count == 0)
            {
                ShowError("账号下暂无设备，请先在 Windows 端登录被控设备");
            }
        }
        catch (Exception ex)
        {
            ShowError($"获取设备列表失败：{ex.Message}");
        }
        finally
        {
            _loading.IsVisible = false;
        }
    }

    private static string MaskId(string id) =>
        id.Length <= 8 ? id : $"{id[..4]}····{id[^4..]}";

    private void OnDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not DeviceRow row)
        {
            return;
        }
        _list.SelectedItem = null;
        Navigation.PushAsync(new RemotePage(_auth, row.Device));
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }
}
