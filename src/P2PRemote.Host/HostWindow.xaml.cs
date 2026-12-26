using System.Windows;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace P2PRemote.Host;

public partial class HostWindow : Window
{
    private WinForms.NotifyIcon? _tray;
    private WinForms.ToolStripMenuItem? _stopAgentMenuItem;
    private WinForms.ToolStripMenuItem? _agentSettingsMenuItem;
    private HostViewModel? _vm;
    private bool _allowClose;
    private bool _exiting;

    public HostWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        // P2-07：系统关机/注销（SessionEnding）时允许窗口正常关闭，不隐藏到托盘阻断关机
        if (System.Windows.Application.Current is { } wpfApp)
        {
            wpfApp.SessionEnding += (_, _) => _allowClose = true;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureTray();
    }

    /// <summary>创建托盘图标并订阅通知；可在窗口未显示（--minimized）时由 App 调用。</summary>
    public void EnsureTray()
    {
        if (_vm is not null)
        {
            return;
        }
        _vm = DataContext as HostViewModel;
        if (_vm is not null)
        {
            _vm.NotifyRequested += OnNotifyRequested;
            _vm.MainHostWindow = this;
            _vm.AgentService.Visibility.Changed += OnAgentVisibilityChanged;
        }
        if (_tray is null)
        {
            CreateTray();
        }
    }

    public bool TrayAvailable => _tray is not null;

    private void CreateTray()
    {
        try
        {
            _tray = new WinForms.NotifyIcon
            {
                Icon = Drawing.SystemIcons.Application,
                Text = "P2PRemote 被控端 Host",
                Visible = true,
            };
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("显示主界面", null, (_, _) => ShowFromTray());
            menu.Items.Add("断开当前会话", null, (_, _) => _vm?.DisconnectSessionCommand.Execute(null));
            _agentSettingsMenuItem = new WinForms.ToolStripMenuItem("Agent 操作设置");
            _agentSettingsMenuItem.Click += (_, _) => _vm?.OpenAgentSettings();
            menu.Items.Add(_agentSettingsMenuItem);
            menu.Items.Add("查看 Agent 审计记录", null, (_, _) => _vm?.OpenAgentAudit());
            _stopAgentMenuItem = new WinForms.ToolStripMenuItem("立即停止并断开 Agent 会话") { Enabled = false };
            _stopAgentMenuItem.Click += (_, _) => _vm?.StopAgentSessionNow();
            menu.Items.Add(_stopAgentMenuItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ExitApp());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => ShowFromTray();
        }
        catch
        {
            _tray = null;
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void OpenAgentSettings_Click(object sender, RoutedEventArgs e)
    {
        _vm?.OpenAgentSettings();
    }

    private void OnAgentVisibilityChanged(string message)
    {
        try
        {
            if (_vm is null)
            {
                return;
            }
            bool active = _vm.AgentService.Visibility.IsVisible;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_tray is not null)
                {
                    _tray.Text = active ? "P2PRemote 被控端 Host · Agent 操作进行中" : "P2PRemote 被控端 Host";
                }
                if (_stopAgentMenuItem is not null)
                {
                    _stopAgentMenuItem.Enabled = active;
                }
            }));
        }
        catch
        {
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.NotifyRequested -= OnNotifyRequested;
            _vm.AgentService.Visibility.Changed -= OnAgentVisibilityChanged;
            _vm.MainHostWindow = null;
        }
        if (_tray is not null)
        {
            try
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
            catch
            {
            }
            _tray = null;
        }
    }

    private void OnNotifyRequested(string title, string text)
    {
        try
        {
            _tray?.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    private async void ExitApp()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        _allowClose = true;
        if (_tray is not null)
        {
            try
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
            catch
            {
            }
            _tray = null;
        }
        if (_vm is not null)
        {
            try
            {
                await _vm.DisposeAsync().ConfigureAwait(true);
            }
            catch
            {
            }
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void SetupPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is HostViewModel vm)
        {
            vm.SetupPassword = SetupPasswordBox.Password;
        }
    }
}
