using System.Diagnostics;
using System.Runtime.InteropServices;
using P2PRemote.Session.Host;
using P2PRemote.Video;

namespace P2PRemote.Media.Windows.Desktop;

/// <summary>
/// 桌面亲和抓屏工作线程：每代输入桌面创建独立线程，SetThreadDesktop 后建立 DXGI Desktop Duplication
/// （失败回退 GDI：OpenInputDesktop+SetThreadDesktop+BitBlt），并建立 MFT 编码器（硬编优先/软编回退）。
/// 桌面切换由上层停止旧 worker 并以新桌面句柄创建新 worker；ACCESS_LOST/分辨率变化时重建编码器并清空旧状态。
/// 本类拒绝在 Session 0 运行。
/// </summary>
public sealed class DesktopCaptureWorker : IAsyncDisposable
{
    private readonly InputDesktopHandle _desktop;
    private readonly VideoPipelineOptions _pipeline;
    private readonly uint _helperGeneration;
    private readonly bool _forceGdi;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _thread;
    private int _started;
    private int _disposed;
    private volatile bool _accessLostPending;
    private volatile IVideoEncoder? _activeEncoder;

    public DesktopCaptureWorker(
        InputDesktopHandle desktop,
        VideoPipelineOptions pipeline,
        uint helperGeneration,
        bool forceGdi,
        Action<string>? log = null)
    {
        if (!desktop.IsValid)
        {
            throw new ArgumentException("输入桌面句柄无效", nameof(desktop));
        }
        if (Process.GetCurrentProcess().SessionId == 0)
        {
            throw new InvalidOperationException("拒绝在 Session 0 创建桌面抓屏线程");
        }
        _desktop = desktop;
        _pipeline = pipeline;
        _helperGeneration = helperGeneration;
        _forceGdi = forceGdi;
        _log = log;
    }

    public string DesktopName => _desktop.Name;
    public InputDesktopKind DesktopKind => _desktop.Kind;
    public bool SecureDesktop => _desktop.SecureDesktop;
    public string CaptureSource { get; private set; } = "none";
    public string? FallbackReason { get; private set; }
    public VideoFormat Format { get; private set; }
    public string Codec { get; private set; } = "H264";
    public string EncoderName { get; private set; } = "未初始化";
    public bool IsHardware { get; private set; }
    public string? EncoderFallbackReason { get; private set; }
    public uint HelperGeneration => _helperGeneration;
    public int RebuildCount { get; private set; }
    public string? LastError { get; private set; }

    public event Action<DesktopCaptureWorker>? Ready;
    public event Action<DesktopCaptureWorker>? MetadataChanged;
    public event Action<DesktopCaptureWorker, EncodedVideoFrame>? FrameEncoded;
    public event Action<DesktopCaptureWorker, HostDesktopState>? StateChanged;
    public event Action<DesktopCaptureWorker, string>? Faulted;

    public HostDesktopState CurrentState { get; private set; } = HostDesktopState.WaitingForLogin();

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("DesktopCaptureWorker 已启动");
        }
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = $"P2PRemote.Capture.{_desktop.Name}.{_helperGeneration}",
        };
        _thread.Start();
    }

    private void ThreadMain()
    {
        IVideoCapture? capture = null;
        IVideoEncoder? encoder = null;
        try
        {
            if (!ThreadDesktopNative.SetThreadDesktop(_desktop.Handle))
            {
                int err = Marshal.GetLastWin32Error();
                LastError = $"SetThreadDesktop({_desktop.Name}) 失败 Win32={err}";
                ReportFault(LastError);
                return;
            }

            string? dxgiError = null;
            if (!_forceGdi)
            {
                try
                {
                    capture = new DxgiDesktopCapture(new DxgiCaptureOptions
                    {
                        OutputIndex = -1,
                        AcquireTimeoutMs = 2,
                        RepeatLastFrameOnTimeout = true,
                        FrameRate = Math.Clamp(_pipeline.FrameRate <= 0 ? 60 : _pipeline.FrameRate, 1, 240),
                    });
                    CaptureSource = HostCapabilities.Dxgi;
                }
                catch (Exception ex)
                {
                    dxgiError = ex.Message;
                    capture = null;
                    _log?.Invoke($"[helper] DXGI 抓屏不可用（{_desktop.Name}），回退 GDI: {ex.Message}");
                }
            }
            if (capture is null)
            {
                capture = new GdiDesktopCapture();
                CaptureSource = HostCapabilities.Gdi;
                FallbackReason = _forceGdi ? "DXGI 连续失败，切换 GDI" : dxgiError;
            }
            if (capture is DxgiDesktopCapture dxgi)
            {
                dxgi.DuplicationLost += OnDuplicationLost;
            }

            Format = capture.Format;
            encoder = CreateEncoder(capture, Format);
            CurrentState = new HostDesktopState(
                HostDesktopStateKind.Active,
                null,
                InputDesktopTracker.KindToWire(DesktopKind),
                DesktopName,
                SecureDesktop,
                CaptureSource,
                _helperGeneration,
                true,
                true);
            _log?.Invoke($"[helper] 抓屏就绪: 桌面={DesktopName} kind={DesktopKind} secure={SecureDesktop} 源={CaptureSource} 格式={Format} 编码器={EncoderName} 硬件={IsHardware} 回退={EncoderFallbackReason ?? FallbackReason ?? "无"}");
            try
            {
                StateChanged?.Invoke(this, CurrentState);
                Ready?.Invoke(this);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[helper] Ready 回调异常: {ex.Message}");
            }

            double frameIntervalTicks = Stopwatch.Frequency / (double)Math.Max(1, Format.FrameRate);
            while (!_cts.IsCancellationRequested)
            {
                long frameStart = Stopwatch.GetTimestamp();
                RawVideoFrame? raw;
                try
                {
                    raw = capture.CaptureAsync(_cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (raw is null)
                {
                    continue;
                }

                if (_accessLostPending || raw.Width != Format.Width || raw.Height != Format.Height)
                {
                    _accessLostPending = false;
                    try
                    {
                        VideoFormat newFormat = raw.Width > 0 && raw.Height > 0
                            ? new VideoFormat(raw.Width & ~1, raw.Height & ~1, Math.Clamp(_pipeline.FrameRate <= 0 ? 60 : _pipeline.FrameRate, 1, 240))
                            : Format;
                        IVideoEncoder replacement = CreateEncoder(capture, newFormat);
                        IVideoEncoder? previous = encoder;
                        encoder = replacement;
                        Format = newFormat;
                        RebuildCount++;
                        if (previous is not null)
                        {
                            try
                            {
                                previous.DisposeAsync().AsTask().GetAwaiter().GetResult();
                            }
                            catch
                            {
                            }
                        }
                        _log?.Invoke($"[helper] 重建编码器: 格式={Format} 编码器={EncoderName} 硬件={IsHardware} reason=ACCESS_LOST/尺寸变化");
                        try
                        {
                            MetadataChanged?.Invoke(this);
                        }
                        catch
                        {
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[helper] 编码器重建失败: {ex.Message}");
                    }
                }

                IReadOnlyList<EncodedVideoFrame> frames;
                try
                {
                    frames = encoder.EncodeAsync(raw, _cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LastError = $"编码失败: {ex.Message}";
                    ReportFault(LastError);
                    break;
                }
                foreach (EncodedVideoFrame frame in frames)
                {
                    try
                    {
                        FrameEncoded?.Invoke(this, frame);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[helper] 帧回调异常: {ex.Message}");
                    }
                }

                // 按目标帧率节流（专用线程，不影响服务/管道线程）。
                long target = frameStart + (long)frameIntervalTicks;
                while (!_cts.IsCancellationRequested)
                {
                    long remain = target - Stopwatch.GetTimestamp();
                    if (remain <= 0)
                    {
                        break;
                    }
                    double remainMs = remain * 1000.0 / Stopwatch.Frequency;
                    if (remainMs > 1.5)
                    {
                        Thread.Sleep(1);
                    }
                    else
                    {
                        Thread.SpinWait(150);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            ReportFault(LastError);
        }
        finally
        {
            if (capture is DxgiDesktopCapture dxgi)
            {
                dxgi.DuplicationLost -= OnDuplicationLost;
            }
            if (encoder is not null)
            {
                try
                {
                    encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch
                {
                }
            }
            if (capture is not null)
            {
                try
                {
                    capture.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch
                {
                }
            }
            _stopped.TrySetResult();
        }
    }

    private void OnDuplicationLost()
    {
        _accessLostPending = true;
    }

    public void RequestKeyFrame()
    {
        try
        {
            _activeEncoder?.RequestKeyFrame();
        }
        catch
        {
        }
    }

    private IVideoEncoder CreateEncoder(IVideoCapture capture, VideoFormat format)
    {
        var options = new VideoPipelineOptions
        {
            Width = format.Width,
            Height = format.Height,
            FrameRate = format.FrameRate,
            BitRate = _pipeline.BitRate,
            KeyFrameInterval = _pipeline.KeyFrameInterval,
            PreferHardwareEncode = _pipeline.PreferHardwareEncode,
            PreferHardwareDecode = _pipeline.PreferHardwareDecode,
        };
        D3D11VideoResources? shared = capture is DxgiDesktopCapture dxgi
            ? dxgi.VideoResources
            : capture is GdiDesktopCapture gdi ? gdi.VideoResources : null;
        var encoder = new MftH264Encoder(options, _log, shared);
        Codec = encoder.Codec.ToString();
        EncoderName = encoder.Name;
        IsHardware = encoder.IsHardware;
        EncoderFallbackReason = encoder.FallbackReason;
        _activeEncoder = encoder;
        return encoder;
    }

    private void ReportFault(string reason)
    {
        CurrentState = new HostDesktopState(
            HostDesktopStateKind.NoDesktop,
            reason,
            InputDesktopTracker.KindToWire(DesktopKind),
            DesktopName,
            SecureDesktop,
            CaptureSource,
            _helperGeneration,
            false,
            false,
            1000);
        try
        {
            Faulted?.Invoke(this, reason);
        }
        catch
        {
        }
        try
        {
            StateChanged?.Invoke(this, CurrentState);
        }
        catch
        {
        }
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        try
        {
            await _stopped.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log?.Invoke($"[helper] 抓屏线程停止超时（{_desktop.Name}），后台线程将自行退出");
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        await StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        _cts.Dispose();
    }
}
