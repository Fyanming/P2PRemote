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

        if (!valid)
        {
            return;
        }

        IsLoading = true;
        try
        {
            if (IsRegisterMode)
            {
                var register = await _auth.RegisterAsync(username, Password).ConfigureAwait(true);
                if (!register.Ok)
                {
                    GeneralError = register.Error ?? "注册失败";
                    return;
                }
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
