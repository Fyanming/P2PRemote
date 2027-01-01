using System.Windows;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;

namespace P2PRemote.App.Views;

/// <summary>
/// 找回密码——邮箱验证码流程（服务端经萝卜芽代发代验，2027-01-01）：
/// 第 1 步输入绑定邮箱发送验证码（POST /api/account/password-reset-request {account=email}）；
/// 第 2 步输入验证码换取一次性重置令牌（POST /api/account/password-reset-verify-code）；
/// 第 3 步设置新密码（POST /api/account/password-reset-confirm）。
/// 前提：邮箱已在 P2PRemote 绑定且该邮箱绑定过萝卜芽账号；服务端不可达时明确提示，不伪造成功。
/// </summary>
public sealed class ForgotPasswordViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private int _step;
    private string _email = string.Empty;
    private string _code = string.Empty;
    private string _resolvedAccount = string.Empty;
    private string _resetToken = string.Empty;
    private string _newPassword = string.Empty;
    private string _confirmPassword = string.Empty;
    private string _message = string.Empty;
    private bool _busy;

    public ForgotPasswordViewModel(ApiClient? api = null)
    {
        _api = api ?? new ApiClient();
        RequestCommand = new AsyncRelayCommand(RequestAsync, () => !_busy);
        VerifyCommand = new AsyncRelayCommand(VerifyAsync, () => !_busy);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => !_busy);
        CloseCommand = new RelayCommand(() => OnClose?.Invoke());
        RestartCommand = new RelayCommand(() => { _step = 0; _message = string.Empty; Refresh(); });
    }

    public AsyncRelayCommand RequestCommand { get; }
    public AsyncRelayCommand VerifyCommand { get; }
    public AsyncRelayCommand ConfirmCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand RestartCommand { get; }

    public Action? OnClose { get; set; }

    public bool IsStepEmail => _step == 0;
    public bool IsStepCode => _step == 1;
    public bool IsStepPassword => _step == 2;
    public string StepHint => _step switch
    {
        0 => "第 1 步 / 共 3 步：输入已绑定的邮箱或手机号，验证码将发送到该联系方式（需注册过萝卜芽账号）。",
        1 => $"第 2 步 / 共 3 步：输入邮箱 {_email} 收到的 6 位验证码（10 分钟内有效）。",
        _ => $"第 3 步 / 共 3 步：为账号 {_resolvedAccount} 设置新密码。",
    };

    public string Email
    {
        get => _email;
        set
        {
            if (SetProperty(ref _email, value))
            {
                _message = string.Empty;
                OnPropertyChanged(nameof(Message));
                OnPropertyChanged(nameof(HasMessage));
            }
        }
    }

    public string Code
    {
        get => _code;
        set
        {
            if (SetProperty(ref _code, value))
            {
                _message = string.Empty;
                OnPropertyChanged(nameof(Message));
                OnPropertyChanged(nameof(HasMessage));
            }
        }
    }

    public string NewPassword { get => _newPassword; set => SetProperty(ref _newPassword, value); }
    public string ConfirmPassword { get => _confirmPassword; set => SetProperty(ref _confirmPassword, value); }

    public string Message
    {
        get => _message;
        private set { if (SetProperty(ref _message, value)) { OnPropertyChanged(nameof(HasMessage)); } }
    }

    public bool HasMessage => !string.IsNullOrEmpty(Message);

    private async Task RequestAsync()
    {
        string email = Email.Trim();
        bool isPhone = System.Text.RegularExpressions.Regex.IsMatch(email, @"^1[3-9]\d{9}$");
        if (email.Length == 0 || (!email.Contains('@') && !isPhone))
        {
            Message = "请输入已绑定的邮箱或手机号";
            return;
        }
        _busy = true;
        RequestCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.PasswordResetRequestAsync(email).ConfigureAwait(true);
            if (result.Offline)
            {
                Message = "服务端不可达，无法发送验证码；请检查网络后重试";
                return;
            }
            if (!result.Ok)
            {
                Message = result.Error ?? "验证码发送失败，请稍后重试";
                return;
            }
            Message = $"验证码已发送至 {email}，请查收（约 10 分钟内有效）";
            _step = 1;
            Refresh();
        }
        catch (Exception ex)
        {
            Message = $"发送失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
            RequestCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task VerifyAsync()
    {
        string code = Code.Trim();
        if (code.Length == 0)
        {
            Message = "请输入邮箱收到的验证码";
            return;
        }
        _busy = true;
        VerifyCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.PasswordResetVerifyCodeAsync(Email.Trim(), code).ConfigureAwait(true);
            if (result.Offline)
            {
                Message = "服务端不可达，无法验证；请检查网络后重试";
                return;
            }
            if (!result.Ok)
            {
                Message = result.Error ?? "验证码错误或已过期";
                return;
            }
            _resolvedAccount = result.Account ?? string.Empty;
            _resetToken = result.ResetToken ?? string.Empty;
            Message = string.Empty;
            _step = 2;
            Refresh();
        }
        catch (Exception ex)
        {
            Message = $"验证失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
            VerifyCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task ConfirmAsync()
    {
        if (NewPassword.Length < 6)
        {
            Message = "新密码至少 6 位";
            return;
        }
        if (NewPassword != ConfirmPassword)
        {
            Message = "两次输入的新密码不一致";
            return;
        }
        _busy = true;
        ConfirmCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.PasswordResetConfirmAsync(_resolvedAccount, _resetToken, NewPassword).ConfigureAwait(true);
            if (result.Offline)
            {
                Message = "服务端不可达，无法完成重置；请检查网络后重试";
                return;
            }
            if (!result.Ok)
            {
                Message = result.Error ?? "重置失败：令牌无效或已过期";
                return;
            }
            Message = "密码已重置，请使用新密码登录";
            _step = 0;
            _resetToken = string.Empty;
            _resolvedAccount = string.Empty;
            Code = string.Empty;
            NewPassword = string.Empty;
            ConfirmPassword = string.Empty;
            Refresh();
            OnClose?.Invoke();
        }
        catch (Exception ex)
        {
            Message = $"重置失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
            ConfirmCommand.RaiseCanExecuteChanged();
        }
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(IsStepEmail));
        OnPropertyChanged(nameof(IsStepCode));
        OnPropertyChanged(nameof(IsStepPassword));
        OnPropertyChanged(nameof(StepHint));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
    }
}

public partial class ForgotPasswordWindow : Window
{
    public ForgotPasswordWindow(ForgotPasswordViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Vm = viewModel;
        viewModel.OnClose = Close;
        Owner = Application.Current?.MainWindow;
    }

    public ForgotPasswordViewModel Vm { get; }

    private void OnNewPasswordChanged(object sender, RoutedEventArgs e)
    {
        Vm.NewPassword = NewPasswordBox.Password;
    }

    private void OnConfirmPasswordChanged(object sender, RoutedEventArgs e)
    {
        Vm.ConfirmPassword = ConfirmPasswordBox.Password;
    }
}
