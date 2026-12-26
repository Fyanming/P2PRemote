using P2PRemote.Transport;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

/// <summary>
/// 被控端剪贴板桥：把 ClipboardSession 与操作系统剪贴板连接起来。
/// Attach 后监听远端内容应用到本机并轮询本机变化发送到远端；Detach 解除订阅并停止轮询。
/// 仅内存处理，不落盘、不记录内容。
/// </summary>
public interface IHostClipboardBridge : IAsyncDisposable
{
    void Attach(ClipboardSession session);
    void Detach();
}

/// <summary>测试/联调用的记录型输入注入器：只记录事件计数，不触碰真实键鼠。</summary>
public sealed class RecordingInputInjector : IInputInjector
{
    private readonly List<InputEvent> _events = new();
    private readonly object _gate = new();

    public string Name => "RecordingInputInjector（测试，不注入真实键鼠）";
    public bool IsAvailable => true;
    public string? UnavailableReason => null;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _events.Count;
            }
        }
    }

    public IReadOnlyList<InputEvent> Snapshot()
    {
        lock (_gate)
        {
            return _events.ToList();
        }
    }

    public bool TryInject(in InputEvent inputEvent, out string? error)
    {
        lock (_gate)
        {
            _events.Add(inputEvent);
        }
        error = null;
        return true;
    }

    public void Dispose()
    {
    }
}

/// <summary>未配置注入器时的兜底实现：明确不可用并拒绝注入。</summary>
public sealed class UnavailableInputInjector : IInputInjector
{
    public UnavailableInputInjector(string reason = "未配置输入注入器")
    {
        UnavailableReason = reason;
    }

    public string Name => "不可用输入注入器";
    public bool IsAvailable => false;
    public string? UnavailableReason { get; }

    public bool TryInject(in InputEvent inputEvent, out string? error)
    {
        error = UnavailableReason;
        return false;
    }

    public void Dispose()
    {
    }
}

/// <summary>平台媒体/输入/剪贴板工厂；Windows 实现见 P2PRemote.Media.Windows.WindowsHostMediaFactory。</summary>
public interface IHostMediaFactory
{
    IVideoCapture CreateCapture(VideoPipelineOptions pipeline, out string? fallbackReason);
    IVideoEncoder CreateEncoder(VideoPipelineOptions pipeline, IVideoCapture capture, Action<string>? log);
    IHostDisplayController? CreateDisplayController(IVideoCapture capture);
    IHostClipboardBridge? CreateClipboardBridge();
    IInputInjector? CreateInputInjector();
}


/// <summary>信道 4（Terminal/AgentExec）会话上下文：由 Host 连接层传入已验证的同账号/E2E 信息。</summary>
public sealed record HostChannel4Context(
    string ConnectionSessionId,
    string ControllerDeviceId,
    string? PeerIdentity,
    bool SameOwner,
    bool E2e,
    string Path,
    string AuthMode);

/// <summary>由 Host 应用层（P2PRemote.Host）提供的信道 4 处理器；Session 层不直接依赖 Host 库。</summary>
public interface IHostChannel4Handler
{
    Task RunAsync(ArqConnection connection, HostChannel4Context context, CancellationToken ct);
}
