using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using P2PRemote.Mobile.Services;
using P2PRemote.Mobile.Views;

namespace P2PRemote.Mobile;

/// <summary>
/// 登录页（UU 远程手机版风格）：深色底 + 品牌渐变 Logo/按钮。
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
        BackgroundColor = Theme.Bg0;
        NavigationPage.SetHasNavigationBar(this, false);

        var card = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            },
            RowSpacing = 14,
            Padding = 28,
            BackgroundColor = Theme.Bg1,
        };

        // Logo 徽标（品牌渐变圆角块）
        var logoBadge = new Border
        {
            Background = Theme.BrandGradient(),
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(20) },
            WidthRequest = 72,
            HeightRequest = 72,
            HorizontalOptions = LayoutOptions.Center,
        };
        var logoGlyph = new Label
        {
            Text = "P2P",
            FontSize = 20,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.White,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };
        logoBadge.Content = logoGlyph;

        var logo = new Label
        {
            Text = "P2P 远控",
            FontSize = 26,
            FontAttributes = FontAttributes.Bold,
            TextColor = Theme.Text1,
            HorizontalTextAlignment = TextAlignment.Center,
            HorizontalOptions = LayoutOptions.Center,
        };
        var subtitle = new Label
        {
            Text = "手机掌控你的电脑",
            FontSize = 13,
            TextColor = Theme.Text2,
            HorizontalTextAlignment = TextAlignment.Center,
            HorizontalOptions = LayoutOptions.Center,
        };

        _username.Placeholder = "账号 / 手机号";
        _username.PlaceholderColor = Theme.Text3;
        _username.ReturnType = ReturnType.Next;
        _password.Placeholder = "密码";
        _password.PlaceholderColor = Theme.Text3;
        _password.IsPassword = true;
        StyleInput(_username);
        StyleInput(_password);

        var rememberRow = new HorizontalStackLayout { Spacing = 8 };
        var rememberLabel = new Label { Text = "记住账号", FontSize = 14, TextColor = Theme.Text2, VerticalOptions = LayoutOptions.Center };
        _remember.IsChecked = SessionStore.Load().Remember;
        _remember.Color = Theme.Brand500;
        rememberRow.Children.Add(_remember);
        rememberRow.Children.Add(rememberLabel);

        _loginButton = new Button
        {
            Text = "登 录",
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.White,
            BackgroundColor = Colors.Transparent,
            CornerRadius = 14,
            HeightRequest = 50,
        };
        _loginButton.Background = Theme.BrandGradient(vertical: true);
        _loginButton.Clicked += OnLoginClicked;

        _error.TextColor = Theme.Danger;
        _error.FontSize = 13;
        _error.IsVisible = false;

        _status.TextColor = Theme.Text2;
        _status.FontSize = 13;
        _status.IsVisible = false;

        card.Add(logoBadge); Grid.SetRow(logoBadge, 0);
        card.Add(logo); Grid.SetRow(logo, 1);
        card.Add(subtitle); Grid.SetRow(subtitle, 2);
        card.Add(_username); Grid.SetRow(_username, 3);
        card.Add(_password); Grid.SetRow(_password, 4);
        card.Add(rememberRow); Grid.SetRow(rememberRow, 5);
        card.Add(_loginButton); Grid.SetRow(_loginButton, 6);
        card.Add(_error); Grid.SetRow(_error, 7);
        card.Add(_status); Grid.SetRow(_status, 8);

        Content = new Grid
        {
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
            WidthRequest = 420,
            MaximumWidthRequest = 460,
            Padding = 24,
            Children =
            {
                new Border
                {
                    Stroke = Theme.Stroke,
                    StrokeThickness = 1,
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(24) },
                    Content = card,
                },
            },
        };

        if (_auth.HasSession)
        {
            _status.Text = "正在恢复会话…";
            _status.IsVisible = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _auth.RefreshDevicesAsync();
                    MainThread.BeginInvokeOnMainThread(GoDevices);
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
        e.BackgroundColor = Theme.Bg2;
        e.TextColor = Theme.Text1;
        e.HeightRequest = 50;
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
