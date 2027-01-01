using System.ComponentModel;
using System.Drawing;
using System.Windows;
using P2PRemote.App.Host;
using WinForms = System.Windows.Forms;

namespace P2PRemote.App.Services;

/// <summary>统一托盘：显示主界面 / 被控端状态 / 断开当前被控会话 / 退出；会话事件气泡通知。</summary>
public sealed class TrayService : IDisposable
{
    private readonly Window _window;
    private readonly HostViewModel _host;
    private readonly Action _exit;
    private WinForms.NotifyIcon? _tray;
    private WinForms.ToolStripMenuItem? _statusItem;
    private WinForms.ToolStripMenuItem? _lanItem;
    private WinForms.ToolStripMenuItem? _disconnectItem;
    private bool _hintShown;
    private bool _disposed;

    public TrayService(Window window, HostViewModel host, Action exit)
    {
        _window = window;
        _host = host;
        _exit = exit;
    }

    public bool Available => _tray is not null;

    public void EnsureTray()
    {
        if (_disposed || _tray is not null)
        {
            return;
        }
        try
        {
            var tray = new WinForms.NotifyIcon
            {
                Icon = TryLoadAppIcon() ?? SystemIcons.Application,
                Text = "P2PRemote",
                Visible = true,
            };
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("显示主界面", null, (_, _) => ShowMainWindow());
            menu.Items.Add(new WinForms.ToolStripSeparator());
            _statusItem = new WinForms.ToolStripMenuItem { Enabled = false };
            menu.Items.Add(_statusItem);
            _lanItem = new WinForms.ToolStripMenuItem("LAN 状态", null, (_, _) => ShowMainWindow());
            menu.Items.Add(_lanItem);
            _disconnectItem = new WinForms.ToolStripMenuItem("断开当前被控会话", null, (_, _) => _host.DisconnectSessionCommand.Execute(null));
            menu.Items.Add(_disconnectItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => _exit());
            menu.Opening += (_, _) => UpdateMenu();
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (_, _) => ShowMainWindow();
            tray.BalloonTipClicked += (_, _) => ShowMainWindow();
            _tray = tray;
            _host.PropertyChanged += OnHostPropertyChanged;
            UpdateText();
            UpdateMenu();
        }
        catch
        {
            _tray = null;
        }
    }

    /// <summary>优先取 exe 内嵌的应用图标（Assets/app.ico 编译产物），失败回退系统默认。</summary>
    private static Icon? TryLoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe))
            {
                return Icon.ExtractAssociatedIcon(exe);
            }
        }
        catch
        {
            // 图标提取失败时用系统默认图标
        }
        return null;
    }

    public void ShowMainWindow()    {
        if (_disposed)
        {
            return;
        }
        if (_window.Dispatcher.CheckAccess())
        {
            ShowCore();
        }
        else
        {
            _window.Dispatcher.BeginInvoke(new Action(ShowCore));
        }
    }

    private void ShowCore()
    {
        if (!_window.IsVisible)
        {
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
    }

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _tray?.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public void ShowMinimizedHintOnce()
    {
        if (_hintShown)
        {
            return;
        }
        _hintShown = true;
        ShowBalloon("P2PRemote", "已最小化到托盘，被控端保持在线；右键托盘图标可退出。");
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HostViewModel.StatusText) or nameof(HostViewModel.IsSessionActive) or nameof(HostViewModel.AgentRunning) or nameof(HostViewModel.LanStatusText) or nameof(HostViewModel.HasLanWarning))
        {
            if (_window.Dispatcher.CheckAccess())
            {
                UpdateText();
                UpdateMenu();
            }
            else
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateText();
                    UpdateMenu();
                }));
            }
        }
    }

    private void UpdateText()
    {
        if (_tray is null)
        {
            return;
        }
        try
        {
            string text = "P2PRemote · " + _host.StatusText;
            _tray.Text = text.Length > 63 ? text[..63] : text;
        }
        catch
        {
        }
    }

    private void UpdateMenu()
    {
        if (_statusItem is not null)
        {
            _statusItem.Text = $"被控端：{_host.StatusText}（设备码 {_host.DeviceCodeText}）";
        }
        if (_lanItem is not null)
        {
            _lanItem.Text = _host.LanStatusText;
            _lanItem.ForeColor = _host.HasLanWarning ? Color.FromArgb(0xB4, 0x5F, 0x06) : System.Drawing.SystemColors.ControlText;
        }
        if (_disconnectItem is not null)
        {
            _disconnectItem.Enabled = _host.IsSessionActive;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _host.PropertyChanged -= OnHostPropertyChanged;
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
}
