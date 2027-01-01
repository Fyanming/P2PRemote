using System.Windows;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;

namespace P2PRemote.App.Views;

/// <summary>
/// 绑定邮箱（两步，服务端经萝卜芽代发代验，2027-01-01）：
/// 第 1 步输入邮箱发送验证码（POST /api/account/email/send-code purpose=bind，需登录态）；
/// 第 2 步输入验证码确认绑定（POST /api/account/email/bind-confirm）。
/// 前提：该邮箱必须绑定过萝卜芽账号，否则服务端返回 LBY_EMAIL_NOT_BOUND，明确提示不伪造成功。
/// </summary>
public sealed class BindEmailViewModel : ObservableObject
{
    private readonly ApiClient _api;
    private readonly string _token;
    private int _step;
    private string _email = string.Empty;
    private string _code = string.Empty;
    private string _message = string.Empty;
    private bool _busy;

    public BindEmailViewModel(string token, ApiClient? api = null)
    {
        _token = token;
        _api = api ?? new ApiClient();
        SendCodeCommand = new AsyncRelayCommand(SendCodeAsync, () => !_busy);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => !_busy);
        CloseCommand = new RelayCommand(() => OnClose?.Invoke());
    }

    public AsyncRelayCommand SendCodeCommand { get; }
    public AsyncRelayCommand ConfirmCommand { get; }
    public RelayCommand CloseCommand { get; }

    public Action? OnClose { get; set; }

    /// <summary>绑定成功回调（供调用方刷新设置页展示）。</summary>
    public Action<string>? OnBound { get; set; }

    public bool IsStepEmail => _step == 0;
    public bool IsStepCode => _step == 1;
    public string StepHint => _step == 0
        ? "输入要绑定的邮箱；该邮箱需已绑定萝卜芽账号（验证码由萝卜芽代发代验）。绑定后可用于找回密码。"
        : $"输入 {_email} 收到的验证码完成绑定（约 10 分钟内有效）。";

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

    public string Message
    {
        get => _message;
        private set { if (SetProperty(ref _message, value)) { OnPropertyChanged(nameof(HasMessage)); } }
    }

    public bool HasMessage => !string.IsNullOrEmpty(Message);

    private async Task SendCodeAsync()
    {
        string email = Email.Trim();
        if (email.Length == 0 || !email.Contains('@'))
        {
            Message = "请输入有效的邮箱地址";
            return;
        }
        _busy = true;
        SendCodeCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.EmailSendCodeAsync(_token, email, "bind").ConfigureAwait(true);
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
            Message = $"验证码已发送至 {email}";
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
            SendCodeCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task ConfirmAsync()
    {
        string code = Code.Trim();
        if (code.Length == 0)
        {
            Message = "请输入邮箱收到的验证码";
            return;
        }
        _busy = true;
        ConfirmCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.EmailBindConfirmAsync(_token, Email.Trim(), code).ConfigureAwait(true);
            if (result.Offline)
            {
                Message = "服务端不可达，无法完成绑定；请检查网络后重试";
                return;
            }
            if (!result.Ok)
            {
                Message = result.Error ?? "绑定失败：验证码错误或已过期";
                return;
            }
            OnBound?.Invoke(Email.Trim());
            OnClose?.Invoke();
        }
        catch (Exception ex)
        {
            Message = $"绑定失败：{ex.Message}";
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
        OnPropertyChanged(nameof(StepHint));
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(HasMessage));
    }
}

public partial class BindEmailWindow : Window
{
    public BindEmailWindow(BindEmailViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Vm = viewModel;
        viewModel.OnClose = Close;
        Owner = Application.Current?.MainWindow;
    }

    public BindEmailViewModel Vm { get; }
}
