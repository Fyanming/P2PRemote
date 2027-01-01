using System.Text.RegularExpressions;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;

namespace P2PRemote.App.ViewModels;

public sealed partial class LoginViewModel : ObservableObject
{
    private readonly AuthService _auth;
    private readonly ToastService _toast;
    private readonly Action<AccountSession> _onLoggedIn;
    private readonly Action _onOpenAssistRequested;

    private bool _isRegisterMode;
    private string _username = string.Empty;
    private string _password = string.Empty;
    private string _phone = string.Empty;
    private string _smsCode = string.Empty;
    private bool _isCodeLogin;
    private bool _codeSending;
    private bool _codeSent;
    private string _confirmPassword = string.Empty;
    private bool _rememberMe = true;
    private bool _isPasswordVisible;
    private string _usernameError = string.Empty;
    private string _passwordError = string.Empty;
    private string _confirmPasswordError = string.Empty;
    private string _generalError = string.Empty;
    private bool _isLoading;

    public LoginViewModel(
        AuthService auth,
        ToastService toast,
        Action<AccountSession> onLoggedIn,
        Action onOpenAssistRequested)
    {
        _auth = auth;
        _toast = toast;
        _onLoggedIn = onLoggedIn;
        _onOpenAssistRequested = onOpenAssistRequested;

        SubmitCommand = new AsyncRelayCommand(SubmitAsync, () => !IsLoading);
        ToggleModeCommand = new RelayCommand(ToggleMode);
        SendCodeCommand = new AsyncRelayCommand(SendCodeAsync, () => !IsLoading && !_codeSending);
        ToggleCodeLoginCommand = new RelayCommand(() => IsCodeLogin = !IsCodeLogin);
        TogglePasswordVisibilityCommand = new RelayCommand(() => IsPasswordVisible = !IsPasswordVisible);
        OpenAssistCommand = new RelayCommand(_onOpenAssistRequested);
        ForgotPasswordCommand = new RelayCommand(() =>
        {
            new P2PRemote.App.Views.ForgotPasswordWindow(new P2PRemote.App.Views.ForgotPasswordViewModel()).ShowDialog();
        });
        AgreementCommand = new RelayCommand(() =>
        {
            new P2PRemote.App.Views.AgreementWindow().ShowDialog();
        });
    }

    public AsyncRelayCommand SubmitCommand { get; }
    public AsyncRelayCommand SendCodeCommand { get; }
    public RelayCommand ToggleCodeLoginCommand { get; }
    public RelayCommand ToggleModeCommand { get; }
    public RelayCommand TogglePasswordVisibilityCommand { get; }
    public RelayCommand OpenAssistCommand { get; }
    public RelayCommand ForgotPasswordCommand { get; }
    public RelayCommand AgreementCommand { get; }

    public bool IsRegisterMode
    {
        get => _isRegisterMode;
        private set
        {
            if (SetProperty(ref _isRegisterMode, value))
            {
                OnPropertyChanged(nameof(IsLoginMode));
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(SubmitText));
                OnPropertyChanged(nameof(SwitchPrompt));
                OnPropertyChanged(nameof(SwitchAction));
            }
        }
    }

    public bool IsLoginMode => !IsRegisterMode;

    /// <summary>登录模式下使用短信/邮箱验证码登录（萝卜芽代验）。</summary>
    public bool IsCodeLogin
    {
        get => _isCodeLogin;
        set
        {
            if (SetProperty(ref _isCodeLogin, value))
            {
                UsernameError = string.Empty;
                PasswordError = string.Empty;
                SmsCodeError = string.Empty;
                GeneralError = string.Empty;
                OnPropertyChanged(nameof(IsPasswordLoginMode));
                OnPropertyChanged(nameof(IsCodeLoginMode));
                OnPropertyChanged(nameof(LoginSwitchText));
                OnPropertyChanged(nameof(SubmitText));
                OnPropertyChanged(nameof(UsernamePlaceholder));
            }
        }
    }

    public bool IsCodeLoginMode => IsLoginMode && IsCodeLogin;
    public bool IsPasswordLoginMode => IsLoginMode && !IsCodeLogin;
    public string LoginSwitchText => IsCodeLogin ? "密码登录" : "短信验证码登录";
    public string Title => IsRegisterMode ? "创建账号" : "欢迎回来";
    public string Subtitle => IsRegisterMode
        ? "注册 P2PRemote 账号，登录后自动发现同账号设备。"
        : "登录后自动发现同账号设备，免密发起远控。";
    public string SubmitText => IsLoading ? "处理中…" : IsRegisterMode ? "注册并登录  →" : "登录  →";
    public string SwitchPrompt => IsRegisterMode ? "已有账号？" : "还没有账号？";
    public string SwitchAction => IsRegisterMode ? "立即登录" : "立即注册";

    public string Username
    {
        get => _username;
        set
        {
            if (SetProperty(ref _username, value))
            {
                UsernameError = string.Empty;
                GeneralError = string.Empty;
            }
        }
    }

    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                PasswordError = string.Empty;
                GeneralError = string.Empty;
                OnPropertyChanged(nameof(IsPasswordEmpty));
            }
        }
    }

    public string Phone
    {
        get => _phone;
        set
        {
            if (SetProperty(ref _phone, value))
            {
                PhoneError = string.Empty;
            }
        }
    }

    public string SmsCode
    {
        get => _smsCode;
        set
        {
            if (SetProperty(ref _smsCode, value))
            {
                SmsCodeError = string.Empty;
            }
        }
    }

    private string _phoneError = string.Empty;
    public string PhoneError
    {
        get => _phoneError;
        private set { if (SetProperty(ref _phoneError, value)) OnPropertyChanged(nameof(HasPhoneError)); }
    }
    public bool HasPhoneError => !string.IsNullOrEmpty(PhoneError);

    private string _smsCodeError = string.Empty;
    public string SmsCodeError
    {
        get => _smsCodeError;
        private set { if (SetProperty(ref _smsCodeError, value)) OnPropertyChanged(nameof(HasSmsCodeError)); }
    }
    public bool HasSmsCodeError => !string.IsNullOrEmpty(SmsCodeError);

    public string SendCodeButtonText => _codeSending ? "发送中…" : _codeSent ? "重新发送" : "发送验证码";

    public string UsernamePlaceholder => IsCodeLoginMode ? "输入注册萝卜芽的手机号 / 邮箱" : "输入账号（3-32 位字母/数字/下划线/横线）";

    /// <summary>发送验证码：注册模式发手机号；验证码登录模式发 Username 中的手机号/邮箱。</summary>
    private async Task SendCodeAsync()
    {
        string contact = IsRegisterMode ? Phone.Trim() : Username.Trim();
        bool isPhone = System.Text.RegularExpressions.Regex.IsMatch(contact, @"^1[3-9]\d{9}$");
        if (IsRegisterMode)
        {
            if (!isPhone)
            {
                PhoneError = "请输入 11 位中国大陆手机号";
                return;
            }
        }
        else if (!isPhone && !contact.Contains('@'))
        {
            SmsCodeError = "请输入手机号或邮箱";
            return;
        }
        _codeSending = true;
        OnPropertyChanged(nameof(SendCodeButtonText));
        SendCodeCommand.RaiseCanExecuteChanged();
        try
        {
            var (ok, error) = await _auth.SendCodeAsync(contact, IsRegisterMode ? "register" : "login").ConfigureAwait(true);
            if (!ok)
            {
                GeneralError = error ?? "验证码发送失败";
                return;
            }
            _codeSent = true;
            OnPropertyChanged(nameof(SendCodeButtonText));
            GeneralError = $"验证码已发送至 {contact}（5 分钟内有效，60 秒后可重发）";
        }
        catch (Exception ex)
        {
            GeneralError = $"发送失败：{ex.Message}";
        }
        finally
        {
            _codeSending = false;
            OnPropertyChanged(nameof(SendCodeButtonText));
            SendCodeCommand.RaiseCanExecuteChanged();
        }
    }

    public string ConfirmPassword
    {
        get => _confirmPassword;
        set
        {
            if (SetProperty(ref _confirmPassword, value))
            {
                ConfirmPasswordError = string.Empty;
                GeneralError = string.Empty;
                OnPropertyChanged(nameof(IsConfirmPasswordEmpty));
            }
        }
    }

    public bool IsPasswordEmpty => string.IsNullOrEmpty(Password);
    public bool IsPasswordHidden => !IsPasswordVisible;
    public bool IsConfirmPasswordEmpty => string.IsNullOrEmpty(ConfirmPassword);

    public bool RememberMe
    {
        get => _rememberMe;
        set => SetProperty(ref _rememberMe, value);
    }

    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set
        {
            if (SetProperty(ref _isPasswordVisible, value))
            {
                OnPropertyChanged(nameof(IsPasswordHidden));
            }
        }
    }

    public string UsernameError
    {
        get => _usernameError;
        private set
        {
            if (SetProperty(ref _usernameError, value))
            {
                OnPropertyChanged(nameof(HasUsernameError));
            }
        }
    }

    public string PasswordError
    {
        get => _passwordError;
        private set
        {
            if (SetProperty(ref _passwordError, value))
            {
                OnPropertyChanged(nameof(HasPasswordError));
            }
        }
    }


    public string ConfirmPasswordError
    {
        get => _confirmPasswordError;
        private set
        {
            if (SetProperty(ref _confirmPasswordError, value))
            {
                OnPropertyChanged(nameof(HasConfirmPasswordError));
            }
        }
    }

    public string GeneralError
    {
        get => _generalError;
        private set
        {
            if (SetProperty(ref _generalError, value))
            {
                OnPropertyChanged(nameof(HasGeneralError));
            }
        }
    }

    public bool HasUsernameError => !string.IsNullOrEmpty(UsernameError);
    public bool HasPasswordError => !string.IsNullOrEmpty(PasswordError);
    public bool HasConfirmPasswordError => !string.IsNullOrEmpty(ConfirmPasswordError);
    public bool HasGeneralError => !string.IsNullOrEmpty(GeneralError);

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(SubmitText));
                SubmitCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private void ToggleMode()
    {
        IsRegisterMode = !IsRegisterMode;
        IsCodeLogin = false;
        Phone = string.Empty;
        SmsCode = string.Empty;
        UsernameError = string.Empty;
        PasswordError = string.Empty;
        ConfirmPasswordError = string.Empty;
        GeneralError = string.Empty;
    }

    private async Task SubmitAsync()
    {
        if (IsLoading)
        {
            return;
        }
        UsernameError = string.Empty;
        PasswordError = string.Empty;
        ConfirmPasswordError = string.Empty;
        GeneralError = string.Empty;

        string username = Username.Trim();
        bool valid = true;
        if (string.IsNullOrEmpty(username))
        {
            UsernameError = "请输入账号";
            valid = false;
        }
        else if (IsRegisterMode && !UsernamePattern().IsMatch(username))
        {
            UsernameError = "用户名只能是 3-32 位字母/数字/下划线/横线";
            valid = false;
        }

        if (string.IsNullOrEmpty(Password))
        {
            PasswordError = "请输入密码";
            valid = false;
        }
        else if (Password.Length < 6)
        {
            PasswordError = "密码至少 6 位，请重新输入";
            valid = false;
        }

        if (IsRegisterMode && !string.IsNullOrEmpty(Password) && !string.IsNullOrEmpty(ConfirmPassword) && ConfirmPassword != Password)
        {
            ConfirmPasswordError = "两次输入的密码不一致";
            valid = false;
        }

        // 注册模式：手机号 + 短信验证码（萝卜芽代验）
        if (IsRegisterMode)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(Phone.Trim(), @"^1[3-9]\d{9}$"))
            {
                PhoneError = "请输入 11 位中国大陆手机号";
                valid = false;
            }
            if (string.IsNullOrWhiteSpace(SmsCode))
            {
                SmsCodeError = "请输入短信验证码";
                valid = false;
            }
        }

        // 验证码登录模式：账号框作为手机号/邮箱
        if (IsCodeLoginMode)
        {
            if (string.IsNullOrWhiteSpace(SmsCode))
            {
                SmsCodeError = "请输入验证码";
                valid = false;
            }
        }

        if (!valid)
        {
            return;
        }

        IsLoading = true;
        try
        {
            if (IsRegisterMode)
            {
                var register = await _auth.RegisterAsync(username, Password, Phone.Trim(), SmsCode.Trim()).ConfigureAwait(true);
                if (!register.Ok)
                {
                    GeneralError = register.Error ?? "注册失败";
                    return;
                }
            }

            if (IsCodeLoginMode)
            {
                var codeLogin = await _auth.LoginCodeAsync(username, SmsCode.Trim(), RememberMe).ConfigureAwait(true);
                if (!codeLogin.Ok || _auth.Session is null)
                {
                    GeneralError = codeLogin.Error ?? "验证码登录失败";
                    return;
                }
                _onLoggedIn(_auth.Session);
                return;
            }

            var login = await _auth.LoginAsync(username, Password, RememberMe).ConfigureAwait(true);
            if (!login.Ok || _auth.Session is null)
            {
                GeneralError = login.Error ?? "登录失败";
                return;
            }
            _onLoggedIn(_auth.Session);
        }
        catch (Exception ex)
        {
            GeneralError = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{3,32}$")]
    private static partial Regex UsernamePattern();
}
