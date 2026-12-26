using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace P2PRemote.Host;

/// <summary>被控端常驻可见悬浮指示条（UI §6.3）：会话期间不可隐藏；一键「立即停止并断开」无需二次确认。</summary>
public partial class AgentIndicatorWindow : Window
{
    private bool _forceClose;

    public AgentIndicatorWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionTopCenter();
        SizeChanged += (_, _) => PositionTopCenter();
        Closing += (_, e) =>
        {
            if (!_forceClose)
            {
                e.Cancel = true;
            }
        };
    }

    public event Action? StopClicked;

    private void PositionTopCenter()
    {
        try
        {
            // P1-12：定位到当前鼠标所在屏幕（多显示器/远程桌面），无法判断时回退主屏
            double left = 0, top = 0, width = SystemParameters.WorkArea.Width;
            try
            {
                var p = System.Windows.Forms.Control.MousePosition;
                System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
                System.Drawing.Rectangle wa = screen.WorkingArea;
                // WinForms 为物理像素；用 PrimaryScreen 与 WPF WorkArea 比例换算到 DIP
                System.Drawing.Rectangle primary = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? wa;
                double scaleX = SystemParameters.WorkArea.Width / Math.Max(1, primary.Width);
                double scaleY = SystemParameters.WorkArea.Height / Math.Max(1, primary.Height);
                left = wa.Left * scaleX + SystemParameters.VirtualScreenLeft * 0;
                top = wa.Top * scaleY;
                width = wa.Width * scaleX;
            }
            catch
            {
                Rect area = SystemParameters.WorkArea;
                left = area.Left;
                top = area.Top;
                width = area.Width;
            }
            Left = left + (width - ActualWidth) / 2;
            Top = top + 16;
        }
        catch
        {
        }
    }

    public void UpdateState(bool stopped, string? peer, string? summary, string? risk, string? message)
    {
        if (stopped)
        {
            StatusText.Text = "已停止并断开";
            SourceText.Text = "";
            SummaryText.Text = message ?? "Agent 会话已结束";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x9A, 0xA5, 0xAF));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF7, 0xFA));
            StopButton.IsEnabled = false;
            StopButton.Content = "已停止";
            return;
        }
        StopButton.IsEnabled = true;
        StopButton.Content = "立即停止并断开";
        SourceText.Text = string.IsNullOrEmpty(peer) ? "" : $"来源设备 {peer}";
        bool running = !string.IsNullOrEmpty(summary) && (summary.Contains("执行中", StringComparison.Ordinal) || summary.Contains("running", StringComparison.OrdinalIgnoreCase));
        bool waiting = !running && !string.IsNullOrEmpty(risk);
        if (waiting && string.Equals(risk, "admin", StringComparison.OrdinalIgnoreCase))
        {
            StatusText.Text = "Agent 操作中 · 管理员命令等待确认";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x00));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
        }
        else if (waiting)
        {
            StatusText.Text = "Agent 操作中 · 等待确认";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x00));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
        }
        else if (running && string.Equals(risk, "admin", StringComparison.OrdinalIgnoreCase))
        {
            StatusText.Text = "Agent 操作中 · 管理员命令执行中";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x2C, 0x6B, 0xF2));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xED, 0xF4, 0xFF));
        }
        else
        {
            StatusText.Text = "AI 智能体已连接 · 执行中";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x2C, 0x6B, 0xF2));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xED, 0xF4, 0xFF));
        }
        SummaryText.Text = string.IsNullOrEmpty(summary) ? "等待命令（逐条确认，默认拒绝）" : $"当前作业：{summary}";
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopClicked?.Invoke();
    }
}
