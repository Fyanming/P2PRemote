using System.Windows;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;

namespace P2PRemote.App.Views;

/// <summary>
/// 找回密码两步流程（服务端 POST /api/account/password-reset-request → /confirm）：
/// 第 1 步提交账号申请重置令牌；第 2 步输入令牌与新密码完成重置。
/// 服务端不可达时明确提示离线，不伪造发送/重置成功。
/// </summary>
public sealed class ForgotPasswordViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private int _step;
    private string _account = string.Empty;
    private string _resetToken = string.Empty;
    private string _newPassword = string.Empty;
    private string _confirmPassword = string.Empty;
    private string _message = string.Empty;
    private bool _busy;

    public ForgotPasswordViewModel(ApiClient? api = null)
    {
        _api = api ?? new ApiClient();
        RequestCommand = new AsyncRelayCommand(RequestAsync, () => !_busy);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => !_busy);
        CloseCommand = new RelayCommand(() => OnClose?.Invoke());
        RestartCommand = new RelayCommand(() => { _step = 0; _message = string.Empty; Refresh(); });
    }

    public AsyncRelayCommand RequestCommand { get; }
    public AsyncRelayCommand ConfirmCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand RestartCommand { get; }

    public Action? OnClose { get; set; }

    public bool IsStepRequest => _step == 0;
    public bool IsStepConfirm => _step == 1;
    public string StepHint => _step == 0
        ? "第 1 步 / 共 2 步：输入账号申请密码重置，重置令牌将按服务端配置的渠道发送给您。"
        : "第 2 步 / 共 2 步：输入收到的重置令牌并设置新密码。";

    public string Account
    {
        get => _account;
        set
        {
            if (SetProperty(ref _account, value))
            {
                _message = string.Empty;
                OnPropertyChanged(nameof(Message));
                OnPropertyChanged(nameof(HasMessage));
            }
        }
    }

    public string ResetToken
    {
        get => _resetToken;
        set
        {
            if (SetProperty(ref _resetToken, value))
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
        string account = Account.Trim();
        if (account.Length == 0)
        {
            Message = "请输入注册时使用的账号";
            return;
        }
        _busy = true;
        RequestCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.PasswordResetRequestAsync(account).ConfigureAwait(true);
            if (result.Offline)
            {
                Message = "服务端不可达，无法申请重置令牌；请检查网络后重试";
                return;
            }
            if (!result.Ok)
            {
                Message = result.Error ?? "申请失败，请稍后重试";
                return;
            }
            if (!result.ResetTokenSent)
            {
                Message = "服务端未确认发送重置令牌；请确认账号存在或稍后重试";
                return;
            }
            Message = $"重置令牌已发送给账号 {account}（若未收到请检查账号归属与接收渠道）";
            _step = 1;
            Refresh();
        }
        catch (Exception ex)
        {
            Message = $"申请失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
            RequestCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task ConfirmAsync()
    {
        string account = Account.Trim();
        if (string.IsNullOrWhiteSpace(ResetToken))
        {
            Message = "请输入重置令牌";
            return;
        }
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
            var result = await _api.PasswordResetConfirmAsync(account, ResetToken.Trim(), NewPassword).ConfigureAwait(true);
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
            ResetToken = string.Empty;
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
        OnPropertyChanged(nameof(IsStepRequest));
        OnPropertyChanged(nameof(IsStepConfirm));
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
