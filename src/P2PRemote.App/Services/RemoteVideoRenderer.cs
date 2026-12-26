using System.Diagnostics;
using P2PRemote.Media.Windows;
using P2PRemote.Video;

namespace P2PRemote.App.Services;

/// <summary>
/// 远控窗口视频渲染器：首帧到达时在原生子窗口上创建 D3D11 交换链渲染器（NV12 → BGRA Present），
/// 并统计渲染帧率；首帧只在首次 Present 成功后触发一次，后续分辨率变化走独立回调；
/// 渲染设备创建/渲染失败时回调错误，不伪造画面。
/// </summary>
public sealed class RemoteVideoRenderer : IVideoRenderer
{
    private readonly Func<IntPtr> _hwndProvider;
    private readonly Action<int, int> _onFirstFramePresented;
    private readonly Action<int, int> _onFrameSizeChanged;
    private readonly Action<string> _onError;
    private readonly object _gate = new();
    private D3D11VideoRenderer? _inner;
    private bool _failed;
    private int _firstFrameSignaled;
    private int _lastWidth;
    private int _lastHeight;
    private long _frames;
    private long _windowStartTicks = Stopwatch.GetTimestamp();
    private long _windowStartFrames;
    private double _fps;

    public RemoteVideoRenderer(
        Func<IntPtr> hwndProvider,
        Action<int, int> onFirstFramePresented,
        Action<int, int> onFrameSizeChanged,
        Action<string> onError)
    {
        _hwndProvider = hwndProvider;
        _onFirstFramePresented = onFirstFramePresented;
        _onFrameSizeChanged = onFrameSizeChanged;
        _onError = onError;
    }

    public string Name => _inner?.Name ?? "D3D11 SwapChain Renderer (pending)";

    public long FramesRendered => Interlocked.Read(ref _frames);

    public double CurrentFps
    {
        get
        {
            lock (_gate)
            {
                return _fps;
            }
        }
    }

    public void Render(DecodedVideoFrame frame)
    {
        if (_failed)
        {
            return;
        }
        try
        {
            if (_inner is null)
            {
                IntPtr hwnd = _hwndProvider();
                if (hwnd == IntPtr.Zero)
                {
                    throw new InvalidOperationException("视频表面窗口尚未就绪");
                }
                _inner = new D3D11VideoRenderer(hwnd, frame.Width, frame.Height);
            }
            _inner.Render(frame);
            long count = Interlocked.Increment(ref _frames);
            bool firstFrame = Interlocked.Exchange(ref _firstFrameSignaled, 1) == 0;
            bool sizeChanged = frame.Width != _lastWidth || frame.Height != _lastHeight;
            if (sizeChanged)
            {
                _lastWidth = frame.Width;
                _lastHeight = frame.Height;
            }
            // 首帧以解码成功且 D3D11 首次 Present 成功为准；仅在 Present 返回后回调。
            if (firstFrame)
            {
                _onFirstFramePresented(frame.Width, frame.Height);
            }
            if (sizeChanged)
            {
                _onFrameSizeChanged(frame.Width, frame.Height);
            }
            lock (_gate)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _windowStartTicks) / (double)Stopwatch.Frequency;
                if (elapsed >= 0.5)
                {
                    _fps = (count - _windowStartFrames) / elapsed;
                    _windowStartFrames = count;
                    _windowStartTicks = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (Exception ex)
        {
            if (!_failed)
            {
                _failed = true;
                _onError(ex.Message);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _inner?.Dispose();
            _inner = null;
        }
    }
}
