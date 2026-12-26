using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using System.Windows.Threading;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;

namespace P2PRemote.Host;

/// <summary>
/// 被控端逐条确认弹窗（UI 设计 §6.2 / K4）：
/// - 普通命令单步「允许一次」；危险/管理员命令同一窗口两步二次确认（勾选核对项才启用红色确认按钮，倒计时不重置，可返回上一步）；
/// - 管理员模式请求单步；默认焦点拒绝；Esc（第 2 步返回上一步，第 1 步拒绝）；关闭视为拒绝；超时归零自动拒绝。
/// </summary>
public partial class AgentConfirmWindow : Window
{
    private readonly HostConfirmRequest? _command;
    private readonly HostAdminConfirmRequest? _admin;
    private readonly bool _needsSecond;
    private readonly bool _isAdmin;
    private readonly DateTimeOffset _expiresAt;
    private readonly DateTimeOffset _startedAt;
    private readonly DispatcherTimer _timer;
    private bool _step2;
    private bool _finished;
    private bool _timedOut;

    public AgentConfirmWindow(HostConfirmRequest? command, HostAdminConfirmRequest? admin)
    {
        InitializeComponent();
        System.Windows.Automation.AutomationProperties.SetName(this, admin is not null ? "P2PRemote 被控端管理员模式请求" : "P2PRemote 被控端命令确认");
        System.Windows.Automation.AutomationProperties.SetName(RejectButton, "拒绝执行");
        System.Windows.Automation.AutomationProperties.SetName(AllowButton, "允许一次");
        _command = command;
        _admin = admin;
        _expiresAt = command?.ExpiresAt ?? admin?.ExpiresAt ?? DateTimeOffset.UtcNow.AddSeconds(60);
        _startedAt = DateTimeOffset.UtcNow;
        _needsSecond = command is not null &&
                       (string.Equals(command.RiskLevel, Channel4RiskLevels.Dangerous, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(command.RiskLevel, Channel4RiskLevels.Admin, StringComparison.OrdinalIgnoreCase));
        _isAdmin = command is not null && string.Equals(command.RiskLevel, Channel4RiskLevels.Admin, StringComparison.OrdinalIgnoreCase);

        if (admin is not null)
        {
            Title = "P2PRemote 被控端管理员模式请求";
            TitleText.Text = "管理员模式请求";
            SubtitleText.Text = "来源设备本机确认 · 仅当前会话有效";
            RiskBadgeText.Text = "管理员请求";
            RiskBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
            RiskBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xB2, 0x7B, 0x00));
            RiskIconBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
            RiskIconText.Foreground = new SolidColorBrush(Color.FromRgb(0xB2, 0x7B, 0x00));
            RiskIconText.Text = "A";
            CommandPanel.Visibility = Visibility.Collapsed;
            RiskBanner.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
            RiskBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xE2, 0xA3));
            RiskBannerText.Foreground = new SolidColorBrush(Color.FromRgb(0x7A, 0x52, 0x00));
            RiskBannerText.Text = $"来源设备 {TerminalSanitizer.SanitizeForDisplay(admin.PeerDeviceId)} · 原因(自报)：{TerminalSanitizer.SanitizeForDisplay(admin.Reason ?? "未提供")}";
            AdminRequestPanel.Visibility = Visibility.Visible;
            Step1Buttons.Visibility = Visibility.Collapsed;
            AdminRequestButtons.Visibility = Visibility.Visible;
        }
        else if (command is not null)
        {
            PeerText.Text = TerminalSanitizer.SanitizeForDisplay(command.PeerDeviceId);
            ShellText.Text = TerminalSanitizer.SanitizeForDisplay(command.Shell);
            CwdText.Text = TerminalSanitizer.SanitizeForDisplay(command.Cwd ?? "(默认)");
            CommandText.Text = TerminalSanitizer.SanitizeForDisplay(command.Command);
            if (command.Args is { Length: > 0 })
            {
                ArgsText.Visibility = Visibility.Visible;
                ArgsText.Text = "参数：" + string.Join(" ", command.Args.Select(TerminalSanitizer.SanitizeForDisplay));
            }
            if (!string.IsNullOrEmpty(command.Reason))
            {
                ReasonText.Text = $"原因(自报，仅供参考)：{TerminalSanitizer.SanitizeForDisplay(command.Reason)}";
            }
            if (!string.IsNullOrEmpty(command.Requester?.AgentName) || !string.IsNullOrEmpty(command.Requester?.AgentId))
            {
                RequesterText.Text = $"调用方(自报，仅供参考)：agentId={TerminalSanitizer.SanitizeForDisplay(command.Requester?.AgentId)} agentName={TerminalSanitizer.SanitizeForDisplay(command.Requester?.AgentName)}";
            }
            if (_needsSecond)
            {
                StepBar.Visibility = Visibility.Visible;
                RiskBadgeText.Text = _isAdmin ? "管理员命令" : "危险命令";
                TitleText.Text = _isAdmin ? "Agent 请求执行管理员命令" : "P2PRemote 被控端危险命令确认";
                SubtitleText.Text = "两步二次确认 · 默认拒绝";
                RiskBadge.Background = _isAdmin ? new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE)) : new SolidColorBrush(Color.FromRgb(0xFD, 0xEC, 0xEC));
                RiskBadgeText.Foreground = _isAdmin ? new SolidColorBrush(Color.FromRgb(0xB2, 0x7B, 0x00)) : new SolidColorBrush(Color.FromRgb(0xCC, 0x3B, 0x40));
                RiskIconBorder.Background = RiskBadge.Background;
                RiskIconText.Foreground = RiskBadgeText.Foreground;
                RiskIconText.Text = _isAdmin ? "A" : "!";
                RiskBanner.Background = RiskBadge.Background;
                RiskBanner.BorderBrush = _isAdmin ? new SolidColorBrush(Color.FromRgb(0xFF, 0xE2, 0xA3)) : new SolidColorBrush(Color.FromRgb(0xF6, 0xC4, 0xC6));
                RiskBannerText.Foreground = _isAdmin ? new SolidColorBrush(Color.FromRgb(0x7A, 0x52, 0x00)) : new SolidColorBrush(Color.FromRgb(0xCC, 0x3B, 0x40));
                RiskBannerText.Text = _isAdmin
                    ? "命中管理员规则：该命令将影响系统服务/注册表/账户或系统配置。点击「允许一次…」后还需再次确认。"
                    : "命中危险规则：该命令可能破坏数据或执行下载/编码/脚本内容。点击「允许一次…」后还需再次确认。";
                AllowButton.Content = "允许一次…";
                ConfirmButton.Content = _isAdmin ? "确认执行管理员命令" : "确认执行危险命令";
            }
            else
            {
                RiskBadgeText.Text = "普通命令";
                RiskBannerText.Text = "请核对完整命令、参数与路径后再决定是否允许本次执行。";
            }
        }
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => UpdateCountdown();
        Loaded += (_, _) =>
        {
            UpdateCountdown();
            _timer.Start();
            RejectButton.Focus();
        };
        Closed += (_, _) => _timer.Stop();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (_step2)
                {
                    Back_Click(this, new RoutedEventArgs());
                }
                else
                {
                    Finish(HostConfirmDecision.Rejected);
                }
            }
        };
        Closing += (_, e) =>
        {
            if (_finished)
            {
                return;
            }
            // 关闭按钮 / Alt+F4 / 其他关闭：默认拒绝（超时/取消已先设置 _timedOut）
            _finished = true;
            Decision = _timedOut ? HostConfirmDecision.TimedOut : HostConfirmDecision.Rejected;
        };
    }

    public HostConfirmDecision Decision { get; private set; } = HostConfirmDecision.Rejected;

    public void MarkTimedOut()
    {
        if (_finished)
        {
            return;
        }
        _timedOut = true;
        Finish(HostConfirmDecision.TimedOut);
    }

    private void UpdateCountdown()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        double remaining = (_expiresAt - now).TotalSeconds;
        if (remaining <= 0)
        {
            MarkTimedOut();
            return;
        }
        double total = Math.Max(1, (_expiresAt - _startedAt).TotalSeconds);
        CountdownText.Text = $"{(int)Math.Ceiling(remaining)} 秒";
        CountdownBar.Value = Math.Clamp(remaining / total * 100, 0, 100);
    }

    private void Finish(HostConfirmDecision decision)
    {
        if (_finished)
        {
            return;
        }
        _finished = true;
        Decision = decision;
        _timer.Stop();
        Close();
    }

    private void Reject_Click(object sender, RoutedEventArgs e) => Finish(HostConfirmDecision.Rejected);

    private void Allow_Click(object sender, RoutedEventArgs e)
    {
        if (_needsSecond && !_step2)
        {
            EnterStep2();
            return;
        }
        Finish(HostConfirmDecision.Allowed);
    }

    private void EnterStep2()
    {
        _step2 = true;
        CommandPanel.Visibility = Visibility.Collapsed;
        Step1Buttons.Visibility = Visibility.Collapsed;
        Step2Panel.Visibility = Visibility.Visible;
        Step2Buttons.Visibility = Visibility.Visible;
        Step1Text.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA5, 0xAF));
        Step2Text.Foreground = new SolidColorBrush(Color.FromRgb(0x2C, 0x6B, 0xF2));
        AcknowledgeCheck.IsChecked = false;
        ConfirmButton.IsEnabled = false;
        BackButton.Focus();
        UpdateCountdown();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (!_step2)
        {
            return;
        }
        _step2 = false;
        CommandPanel.Visibility = Visibility.Visible;
        Step1Buttons.Visibility = Visibility.Visible;
        Step2Panel.Visibility = Visibility.Collapsed;
        Step2Buttons.Visibility = Visibility.Collapsed;
        Step1Text.Foreground = new SolidColorBrush(Color.FromRgb(0x2C, 0x6B, 0xF2));
        Step2Text.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA5, 0xAF));
        AcknowledgeCheck.IsChecked = false;
        ConfirmButton.IsEnabled = false;
        RejectButton.Focus();
        UpdateCountdown();
    }

    private void Acknowledge_Changed(object sender, RoutedEventArgs e)
    {
        ConfirmButton.IsEnabled = AcknowledgeCheck.IsChecked == true;
        if (ConfirmButton.IsEnabled)
        {
            ConfirmButton.Focus();
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!_step2 || AcknowledgeCheck.IsChecked != true)
        {
            return;
        }
        Finish(HostConfirmDecision.Allowed);
    }
}
