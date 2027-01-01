using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using P2PRemote.Mobile.Services;
using P2PRemote.Mobile.Views;

namespace P2PRemote.Mobile;

/// <summary>
/// 登录页：账号/密码登录（与 Windows 端同一认证体系），成功后进入设备列表。
/// </summary>
public class LoginPage : ContentPage
{
    private readonly AuthService _auth = new();
    private readonly Entry _username = new();
    private readonly Entry _password = new();
    private readonly CheckBox _remember = new();
    private readonly Button _loginButton;
    private readonly Label _error = new();
    private readonly Label _status = new();

    public LoginPage()
    {
        Title = "登录";
        BackgroundColor = Theme.BgWindow;

        var card = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) },
            RowSpacing = 14,
            Padding = 28,
            BackgroundColor = Theme.BgCard,
        };

        var logo = new Label
        {
            Text = "P2P 远控",
            FontSize = 30,
            FontAttributes = FontAttributes.Bold,
            TextColor = Theme.Text1,
            HorizontalTextAlignment = TextAlignment.Center,
            HorizontalOptions = LayoutOptions.Center,
        };
        var subtitle = new Label
        {
            Text = "Android 控制端 · 与桌面端同一账号体系",
            FontSize = 13,
            TextColor = Theme.Text3,
            HorizontalTextAlignment = TextAlignment.Center,
            HorizontalOptions = LayoutOptions.Center,
        };

        _username.Placeholder = "账号 / 手机号";
        _username.ReturnType = ReturnType.Next;
        _password.Placeholder = "密码";
        _password.IsPassword = true;
        StyleInput(_username);
        StyleInput(_password);

        var rememberRow = new HorizontalStackLayout { Spacing = 8, VerticalOptions = LayoutOptions.Center };
        var rememberLabel = new Label { Text = "记住账号", FontSize = 14, TextColor = Theme.Text2, VerticalOptions = LayoutOptions.Center };
        _remember.IsChecked = SessionStore.Load().Remember;
        rememberRow.Children.Add(_remember);
        rememberRow.Children.Add(rememberLabel);

        _loginButton = new Button
        {
            Text = "登 录",
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.White,
            BackgroundColor = Theme.Brand500,
            CornerRadius = 10,
            HeightRequest = 48,
        };
        _loginButton.Clicked += OnLoginClicked;

        _error.TextColor = Theme.Danger;
        _error.FontSize = 13;
        _error.IsVisible = false;

        _status.TextColor = Theme.Text3;
        _status.FontSize = 13;
        _status.IsVisible = false;

        card.Add(logo);
        Grid.SetRow(logo, 0);
        card.Add(subtitle);
        Grid.SetRow(subtitle, 1);
        card.Add(_username);
        Grid.SetRow(_username, 2);
        card.Add(_password);
        Grid.SetRow(_password, 3);
        card.Add(rememberRow);
        Grid.SetRow(rememberRow, 4);
        card.Add(_loginButton);
        Grid.SetRow(_loginButton, 5);
        card.Add(_error);
        Grid.SetRow(_error, 6);
        card.Add(_status);
        Grid.SetRow(_status, 7);

        // 居中卡片
        Content = new Grid
        {
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
            WidthRequest = 420,
            MaximumWidthRequest = 460,
            Children = { card },
        };

        if (_auth.HasSession)
        {
            // 已有会话 → 验证后直接进设备列表
            _status.Text = "正在恢复会话…";
            _status.IsVisible = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _auth.RefreshDevicesAsync();
                    MainThread.BeginInvokeOnMainThread(() => GoDevices());
                }
                catch
                {
                    MainThread.BeginInvokeOnMainThread(() => _status.IsVisible = false);
                }
            });
        }
    }

    private static void StyleInput(Entry e)
    {
        e.BackgroundColor = Theme.BgSubtle;
        e.TextColor = Theme.Text1;
        e.HeightRequest = 46;
        e.FontSize = 15;
        e.Margin = new Thickness(0);
    }

    private async void OnLoginClicked(object? sender, EventArgs e)
    {
        string user = _username.Text?.Trim() ?? string.Empty;
        string pass = _password.Text ?? string.Empty;
        if (user.Length == 0 || pass.Length == 0)
        {
            ShowError("请输入账号和密码");
            return;
        }
        _loginButton.IsEnabled = false;
        _loginButton.Text = "登录中…";
        _error.IsVisible = false;
        try
        {
            string? err = await _auth.LoginAsync(user, pass, _remember.IsChecked);
            if (err is not null)
            {
                ShowError(err);
                return;
            }
            GoDevices();
        }
        finally
        {
            _loginButton.IsEnabled = true;
            _loginButton.Text = "登 录";
        }
    }

    private void GoDevices()
    {
        Navigation.PushAsync(new DevicesPage(_auth));
        Navigation.RemovePage(this);
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }
}
