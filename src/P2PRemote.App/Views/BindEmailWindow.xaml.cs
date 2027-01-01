using System.Windows;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;

namespace P2PRemote.App.Views;

/// <summary>
/// 绑定邮箱/手机号（两步，服务端经萝卜芽代发代验，2027-01-01）：
/// 第 1 步输入联系方式发送验证码（POST /api/account/contact/send-code purpose=bind，需登录态）；
/// 第 2 步输入验证码确认绑定（POST /api/account/contact/bind-confirm）。
/// 前提：该邮箱/手机号必须注册过萝卜芽账号，否则服务端返回 LBY_CONTACT_NOT_BOUND，明确提示不伪造成功。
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

    /// <summary>"email"（默认）或 "phone"。</summary>
    public string Kind { get; }

    public BindEmailViewModel(string token, string kind = "email", ApiClient? api = null)
    {
        _token = token;
        Kind = kind == "phone" ? "phone" : "email";
        _api = api ?? new ApiClient();
        SendCodeCommand = new AsyncRelayCommand(SendCodeAsync, () => !_busy);
        ConfirmCommand = new AsyncRelayCommand(ConfirmAsync, () => !_busy);
        CloseCommand = new RelayCommand(() => OnClose?.Invoke());
    }

    public string KindNoun => Kind == "phone" ? "手机号" : "邮箱";
    public string FieldLabel => Kind == "phone" ? "手机号" : "邮箱地址";
    public string ConfirmButtonText => Kind == "phone" ? "确认绑定手机号" : "确认绑定";
    public string ContactInputHint => Kind == "phone" ? "输入要绑定的手机号（需注册过萝卜芽账号，验证码由萝卜芽代发代验）" : "输入要绑定的邮箱；该邮箱需注册过萝卜芽账号（验证码由萝卜芽代发代验）。绑定后可用于找回密码和验证码登录。";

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
        string contact = Email.Trim();
        if (Kind == "phone")
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(contact, @"^1[3-9]\d{9}$"))
            {
                Message = "请输入有效的 11 位手机号";
                return;
            }
        }
        else if (contact.Length == 0 || !contact.Contains('@'))
        {
            Message = "请输入有效的邮箱地址";
            return;
        }
        _busy = true;
        SendCodeCommand.RaiseCanExecuteChanged();
        try
        {
            var result = await _api.ContactSendCodeAsync(_token, contact, "bind").ConfigureAwait(true);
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
            Message = $"验证码已发送至 {contact}";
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
            var result = await _api.ContactBindConfirmAsync(_token, Email.Trim(), code).ConfigureAwait(true);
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
        OnPropertyChanged(nameof(FieldLabel));
        OnPropertyChanged(nameof(ConfirmButtonText));
        OnPropertyChanged(nameof(ContactInputHint));
        OnPropertyChanged(nameof(KindNoun));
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
        Title = viewModel.Kind == "phone" ? "绑定手机号" : "绑定邮箱";
        Owner = Application.Current?.MainWindow;
    }

    public BindEmailViewModel Vm { get; }
}
