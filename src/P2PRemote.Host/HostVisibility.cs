using System.IO;
using P2PRemote.Session.Security;

namespace P2PRemote.Host;

/// <summary>
/// 被控端常驻可见指示器抽象（§7.3）：会话期间始终可见，显示来源设备、当前作业摘要、提供一键停止；
/// 禁止静默/隐藏执行。WPF 托盘/悬浮条后续接入；MVP 提供控制台/可记录实现。
/// </summary>
public interface IHostVisibility : IDisposable
{
    void ShowSession(string sessionId, string peerDeviceId, string peerIdentityFingerprint);
    void UpdateJob(string? jobSummary, string? riskLevel);
    void HideSession(string sessionId);

    /// <summary>一键停止令牌：触发后 Host 终止当前会话所有作业并结束会话。</summary>
    CancellationToken StopToken { get; }

    void ResetStop();

    event Action? StopRequested;
}

/// <summary>可见性状态跟踪器（线程安全；测试可断言状态；可派生控制台实现）。</summary>
public class HostVisibilityTracker : IHostVisibility
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _sessions = new();
    private CancellationTokenSource _stopCts = new();
    private string? _currentJobSummary;
    private string? _currentRiskLevel;
    private int _disposed;

    public bool IsVisible
    {
        get { lock (_gate) return _sessions.Count > 0; }
    }

    public int ActiveSessionCount
    {
        get { lock (_gate) return _sessions.Count; }
    }

    public string? CurrentJobSummary
    {
        get { lock (_gate) return _currentJobSummary; }
    }

    public string? CurrentRiskLevel
    {
        get { lock (_gate) return _currentRiskLevel; }
    }

    public string? CurrentPeerDeviceId
    {
        get { lock (_gate) return _sessions.Values.LastOrDefault(); }
    }

    public CancellationToken StopToken
    {
        get { lock (_gate) return _stopCts.Token; }
    }

    public event Action? StopRequested;

    public virtual void ShowSession(string sessionId, string peerDeviceId, string peerIdentityFingerprint)
    {
        lock (_gate)
        {
            _sessions[sessionId] = peerDeviceId;
            _currentJobSummary = null;
            _currentRiskLevel = null;
        }
        OnChanged($"会话可见指示：AI 智能体已连接（来源设备 {peerDeviceId}）");
    }

    public virtual void UpdateJob(string? jobSummary, string? riskLevel)
    {
        lock (_gate)
        {
            _currentJobSummary = jobSummary;
            _currentRiskLevel = riskLevel;
        }
        OnChanged(jobSummary is null
            ? "当前无运行作业"
            : $"当前作业：{jobSummary}（风险 {riskLevel}）");
    }

    public virtual void HideSession(string sessionId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _sessions.Remove(sessionId);
            if (_sessions.Count == 0)
            {
                _currentJobSummary = null;
                _currentRiskLevel = null;
            }
        }
        if (removed)
        {
            OnChanged($"会话结束（来源设备 {sessionId}），可见指示关闭");
        }
    }

    public void RequestStop()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = _stopCts;
        }
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        OnChanged("用户点击「立即停止并断开」");
        StopRequested?.Invoke();
    }

    public void ResetStop()
    {
        lock (_gate)
        {
            if (_stopCts.IsCancellationRequested)
            {
                _stopCts.Dispose();
                _stopCts = new CancellationTokenSource();
            }
        }
    }

    protected virtual void OnChanged(string message)
    {
    }

    public virtual void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        lock (_gate)
        {
            _stopCts.Dispose();
        }
    }
}

/// <summary>控制台可见指示器（无 WPF UI 时的常驻可见输出；不提供任何隐藏模式）。</summary>
public sealed class ConsoleHostVisibility : HostVisibilityTracker
{
    private readonly TextWriter _writer;

    public ConsoleHostVisibility(TextWriter? writer = null)
    {
        _writer = writer ?? Console.Out;
    }

    protected override void OnChanged(string message)
    {
        try
        {
            _writer.WriteLine($"[P2PRemote Host 可见指示] {DateTimeOffset.Now:HH:mm:ss} {TerminalSanitizer.SanitizeForDisplay(message)}");
            _writer.Flush();
        }
        catch
        {
        }
    }
}
