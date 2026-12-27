namespace P2PRemote.App.Models;

/// <summary>主窗口尺寸/位置记忆：DIP 单位，位置相对所在显示器工作区左上角。</summary>
public sealed class WindowPlacement
{
    public bool Saved { get; set; }
    public bool Maximized { get; set; }
    public string MonitorDevice { get; set; } = string.Empty;
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double SavedDpi { get; set; } = 96;
}
