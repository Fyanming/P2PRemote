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

/// <summary>
/// 输入注入抽象（mux 信道 2）。注入本体由并行输入注入任务实现（Win32 SendInput 等）；
/// Host 仅负责接收/解码并调用该接口，不在此重复实现注入逻辑。
/// </summary>
public interface IInputInjector
{
    string Name { get; }
    bool IsAvailable { get; }
    void Inject(InputEvent evt);
}

/// <summary>未接入注入后端时的占位实现：明确标记不可用，Host 只统计/记录丢弃事件，不伪造注入。</summary>
public sealed class NullInputInjector : IInputInjector
{
    public string Name => "未接入（依赖并行输入注入任务）";
    public bool IsAvailable => false;
    public void Inject(InputEvent evt)
    {
    }
}

/// <summary>测试/联调用的记录型注入器：只记录事件，不触碰真实键鼠。</summary>
public sealed class RecordingInputInjector : IInputInjector
{
    private readonly List<InputEvent> _events = new();
    private readonly object _gate = new();
    private readonly Action<InputEvent>? _onEvent;

    public RecordingInputInjector(Action<InputEvent>? onEvent = null)
    {
        _onEvent = onEvent;
    }

    public string Name => "RecordingInputInjector（测试，不注入真实键鼠）";
    public bool IsAvailable => true;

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

    public void Inject(InputEvent evt)
    {
        lock (_gate)
        {
            _events.Add(evt);
        }
        _onEvent?.Invoke(evt);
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
