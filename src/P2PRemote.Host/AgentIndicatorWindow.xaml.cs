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
            Rect area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top + 16;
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
        if (!string.IsNullOrEmpty(risk) && string.Equals(risk, "admin", StringComparison.OrdinalIgnoreCase))
        {
            StatusText.Text = "Agent 操作中 · 管理员命令";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x00));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
        }
        else if (!string.IsNullOrEmpty(risk))
        {
            StatusText.Text = "Agent 操作中 · 等待确认";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x00));
            DotBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF6, 0xDE));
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
