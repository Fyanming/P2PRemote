using P2PRemote.Session.Display;
using P2PRemote.Session.Input;
using P2PRemote.Video;

namespace P2PRemote.Session.Host;

/// <summary>被控端桌面能力状态（服务/助手模式，以及本地兼容模式的统一抽象）。</summary>
public enum HostDesktopStateKind
{
    WaitingForLogin = 0,
    NoDesktop = 1,
    HelperUnavailable = 2,
    Switching = 3,
    Active = 4,
    Degraded = 5,
}

public static class HostCapabilities
{
    public const string DesktopState = "desktop_state";
    public const string Sas = "sas";
    public const string Dxgi = "dxgi";
    public const string Gdi = "gdi";
    public const string WaitingDesktop = "waiting_desktop";
    public const string Audio = "audio";
    public const string Mute = "mute";
    public const string InputLock = "input_lock";
    public const string PrivacyScreen = "privacy_screen";

    public static readonly string[] ClientHello = { DesktopState, Sas, WaitingDesktop };
}

/// <summary>跨 HL 的桌面状态模型（映射到协议 desktop_state / hello.desktopState 与 IPC desktop_state）。</summary>
public sealed record HostDesktopState(
    HostDesktopStateKind Kind,
    string? Reason = null,
    string DesktopKind = "none",
    string? DesktopName = null,
    bool SecureDesktop = false,
    string CaptureSource = "none",
    uint HelperGeneration = 0,
    bool InputAvailable = false,
    bool ClipboardAvailable = false,
    int RetryAfterMs = 0,
    long Revision = 0)
{
    public bool IsActive => Kind is HostDesktopStateKind.Active or HostDesktopStateKind.Degraded;

    public string WireState => Kind switch
    {
        HostDesktopStateKind.WaitingForLogin => "waiting_for_login",
        HostDesktopStateKind.NoDesktop => "no_desktop",
        HostDesktopStateKind.HelperUnavailable => "helper_unavailable",
        HostDesktopStateKind.Switching => "switching",
        HostDesktopStateKind.Active => "active",
        HostDesktopStateKind.Degraded => "degraded",
        _ => "no_desktop",
    };

    public DesktopStateWire ToWire() => new()
    {
        State = WireState,
        Reason = Reason,
        DesktopKind = DesktopKind,
        DesktopName = DesktopName,
        SecureDesktop = SecureDesktop,
        CaptureSource = CaptureSource,
        HelperGeneration = HelperGeneration,
        InputAvailable = InputAvailable,
        ClipboardAvailable = ClipboardAvailable,
        RetryAfterMs = RetryAfterMs > 0 ? RetryAfterMs : null,
    };

    public static HostDesktopStateKind ParseKind(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "active" => HostDesktopStateKind.Active,
        "degraded" => HostDesktopStateKind.Degraded,
        "switching" => HostDesktopStateKind.Switching,
        "helper_unavailable" => HostDesktopStateKind.HelperUnavailable,
        "waiting_for_login" => HostDesktopStateKind.WaitingForLogin,
        _ => HostDesktopStateKind.NoDesktop,
    };

    public static HostDesktopState WaitingForLogin(string reason = "no_active_console_session") =>
        new(HostDesktopStateKind.WaitingForLogin, reason, "none", null, false, "none", 0, false, false, 1000);

    public static HostDesktopState HelperUnavailable(string reason, uint generation = 0, int retryAfterMs = 1000) =>
        new(HostDesktopStateKind.HelperUnavailable, reason, "none", null, false, "none", generation, false, false, retryAfterMs);

    public static HostDesktopState NoDesktop(string reason, uint generation = 0, int retryAfterMs = 1000, long revision = 0) =>
        new(HostDesktopStateKind.NoDesktop, reason, "none", null, false, "none", generation, false, false, retryAfterMs, revision);

    public static HostDesktopState Switching(string reason, uint generation = 0) =>
        new(HostDesktopStateKind.Switching, reason, "none", null, false, "none", generation, false, false, 500);
}

public sealed record SasResult(bool Ok, string? Error = null);

/// <summary>助手提供的压缩视频会话（服务侧通过 IPC 接收已编码帧，本地模式由抓屏+编码器适配）。</summary>
public interface IHostVideoSession : IAsyncDisposable
{
    VideoFormat Format { get; }
    string Codec { get; }
    string EncoderName { get; }
    bool IsHardware { get; }
    string? FallbackReason { get; }
    string CaptureSource { get; }
    HostDesktopState DesktopState { get; }

    /// <summary>读取下一帧已编码视频（无帧时返回 null，调用方可短暂等待后重试）。</summary>
    Task<EncodedVideoFrame?> ReadFrameAsync(CancellationToken ct);

    /// <summary>向编码器/助手请求关键帧。</summary>
    Task RequestKeyFrameAsync(CancellationToken ct = default);

    /// <summary>服务在 ARQ 发送完成后归还流控额度（本地模式无操作）。</summary>
    Task FrameSentAsync(EncodedVideoFrame frame, CancellationToken ct = default);
}

/// <summary>单次远控会话对应的桌面能力集合：视频会话 + 输入/剪贴板/显示代理。</summary>
public interface IHostDesktopSession : IAsyncDisposable
{
    HostDesktopState State { get; }
    IInputInjector? InputInjector { get; }
    IHostClipboardBridge? ClipboardBridge { get; }
    IHostDisplayController? DisplayControl { get; }

    Task<IHostVideoSession> StartVideoAsync(VideoPipelineOptions pipeline, CancellationToken ct);
    Task StopVideoAsync(CancellationToken ct = default);
    Task RequestInputReleaseAsync(CancellationToken ct = default);
}

/// <summary>
/// 被控端桌面媒体提供者：本地兼容模式由抓屏/编码器适配；服务模式由 IPC 助手实现。
/// 服务模式下网络栈只依赖此接口，不直接接触桌面 API。
/// </summary>
public interface IHostDesktopMediaProvider : IAsyncDisposable
{
    HostDesktopState CurrentState { get; }
    string[] Capabilities { get; }

    /// <summary>桌面状态变化（等待登录/无桌面/切换/恢复 active）。</summary>
    event Action<HostDesktopState>? DesktopStateChanged;

    /// <summary>打开本次会话的桌面代理集合（即使当前无桌面也返回，状态由 State/事件表达）。</summary>
    Task<IHostDesktopSession> OpenSessionAsync(CancellationToken ct);

    /// <summary>Ctrl+Alt+Del（仅服务模式实现；本地兼容模式返回失败，不伪造成功）。</summary>
    Task<SasResult> SendSasAsync(CancellationToken ct = default);

    /// <summary>释放当前按下的键鼠（切桌面/暂停/切换会话）。</summary>
    Task RequestInputReleaseAsync(CancellationToken ct = default);

    /// <summary>通知桌面媒体提供者当前是否存在已授权远控会话及输入/剪贴板策略（服务模式经 IPC 下发；本地模式无操作）。</summary>
    void SetSessionActive(bool active, bool inputEnabled, bool clipboardEnabled)
    {
    }
}

/// <summary>本地兼容模式适配器：把现有 IVideoCapture/IVideoEncoder 包装为统一桌面媒体接口。</summary>
public sealed class LocalDesktopMediaAdapter : IHostDesktopMediaProvider, IHostDesktopSession
{
    private readonly IVideoCapture _capture;
    private readonly IVideoEncoder _encoder;
    private readonly Func<VideoFormat, IVideoEncoder>? _encoderFactory;
    private readonly IHostDisplayController? _displayControl;
    private readonly Action<string>? _log;
    private readonly string _captureSource;
    private LocalHostVideoSession? _video;
    private int _disposed;

    public LocalDesktopMediaAdapter(
        IVideoCapture capture,
        IVideoEncoder encoder,
        Func<VideoFormat, IVideoEncoder>? encoderFactory = null,
        IHostDisplayController? displayControl = null,
        Action<string>? log = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        _encoderFactory = encoderFactory;
        _displayControl = displayControl;
        _log = log;
        _captureSource = capture.Name.Contains("GDI", StringComparison.OrdinalIgnoreCase) ? HostCapabilities.Gdi : HostCapabilities.Dxgi;
    }

    public HostDesktopState CurrentState => new(
        HostDesktopStateKind.Active,
        null,
        "default",
        "Default",
        false,
        _captureSource,
        0,
        true,
        _displayControl is not null);

    public string[] Capabilities => _captureSource == HostCapabilities.Gdi
        ? new[] { HostCapabilities.Gdi }
        : new[] { HostCapabilities.Dxgi, HostCapabilities.Gdi };

    public event Action<HostDesktopState>? DesktopStateChanged
    {
        add { }
        remove { }
    }

    public IInputInjector? InputInjector => null;
    public IHostClipboardBridge? ClipboardBridge => null;
    public IHostDisplayController? DisplayControl => _displayControl;
    public HostDesktopState State => CurrentState;

    public Task<IHostDesktopSession> OpenSessionAsync(CancellationToken ct) => Task.FromResult<IHostDesktopSession>(this);

    public Task<IHostVideoSession> StartVideoAsync(VideoPipelineOptions pipeline, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var session = new LocalHostVideoSession(_capture, _encoder, _encoderFactory, _log);
        _video = session;
        return Task.FromResult<IHostVideoSession>(session);
    }

    public Task StopVideoAsync(CancellationToken ct = default)
    {
        _video = null;
        return Task.CompletedTask;
    }

    public Task RequestInputReleaseAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<SasResult> SendSasAsync(CancellationToken ct = default) =>
        Task.FromResult(new SasResult(false, "本机兼容模式不支持 Ctrl+Alt+Del（需启用开机自启服务）"));

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}

/// <summary>本地模式视频会话：封装原采集→编码管线（含分辨率变化/帧率重协商重建编码器）。</summary>
internal sealed class LocalHostVideoSession : IHostVideoSession, IVideoSessionRenegotiation
{
    private readonly IVideoCapture _capture;
    private readonly Func<VideoFormat, IVideoEncoder>? _encoderFactory;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Queue<EncodedVideoFrame> _pending = new();
    private IVideoEncoder _encoder;
    private int _encoderWidth;
    private int _encoderHeight;
    private int? _pendingFps;
    private int _disposed;

    public LocalHostVideoSession(
        IVideoCapture capture,
        IVideoEncoder encoder,
        Func<VideoFormat, IVideoEncoder>? encoderFactory,
        Action<string>? log)
    {
        _capture = capture;
        _encoder = encoder;
        _encoderFactory = encoderFactory;
        _log = log;
        _encoderWidth = capture.Format.Width;
        _encoderHeight = capture.Format.Height;
    }

    public VideoFormat Format => _capture.Format;

    public string Codec
    {
        get
        {
            lock (_gate)
            {
                return _encoder.Codec.ToString();
            }
        }
    }

    public string EncoderName
    {
        get
        {
            lock (_gate)
            {
                return _encoder.Name;
            }
        }
    }

    public bool IsHardware
    {
        get
        {
            lock (_gate)
            {
                return _encoder.IsHardware;
            }
        }
    }

    public string? FallbackReason
    {
        get
        {
            lock (_gate)
            {
                return _encoder.FallbackReason;
            }
        }
    }

    public string CaptureSource => _capture.Name.Contains("GDI", StringComparison.OrdinalIgnoreCase)
        ? HostCapabilities.Gdi
        : HostCapabilities.Dxgi;

    public HostDesktopState DesktopState => new(
        HostDesktopStateKind.Active,
        null,
        "default",
        "Default",
        false,
        CaptureSource,
        0,
        true,
        true);

    public async Task<EncodedVideoFrame?> ReadFrameAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        lock (_gate)
        {
            if (_pending.Count > 0)
            {
                return _pending.Dequeue();
            }
        }

        while (!ct.IsCancellationRequested)
        {
            RawVideoFrame? raw = await _capture.CaptureAsync(ct).ConfigureAwait(false);
            if (raw is null)
            {
                return null;
            }

            bool rebuild = false;
            List<IVideoEncoder> retired = new();
            // 帧率重新协商：下一帧前按新帧率重建编码器（工厂必需）。
            int? desiredFps = null;
            lock (_gate)
            {
                if (_pendingFps is int pending && pending != _capture.Format.FrameRate)
                {
                    desiredFps = pending;
                    if (_encoderFactory is null)
                    {
                        _pendingFps = null;
                        desiredFps = null;
                    }
                }
                else
                {
                    _pendingFps = null;
                }
            }
            if (desiredFps is int rebuildFps && _encoderFactory is not null)
            {
                try
                {
                    IVideoEncoder replacement = _encoderFactory(new VideoFormat(raw.Width, raw.Height, rebuildFps));
                    lock (_gate)
                    {
                        retired.Add(_encoder);
                        _encoder = replacement;
                        _pendingFps = null;
                    }
                    _log?.Invoke($"[host] 帧率重新协商为 {rebuildFps} fps，已重建编码器 {replacement.Name}（硬件={replacement.IsHardware}）");
                    rebuild = true;
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        _pendingFps = null;
                    }
                    _log?.Invoke($"[host] 帧率重配后重建编码器失败，保持原编码器: {ex.Message}");
                }
            }
            if (_encoderFactory is not null && (raw.Width != _encoderWidth || raw.Height != _encoderHeight))
            {
                try
                {
                    IVideoEncoder replacement = _encoderFactory(new VideoFormat(raw.Width, raw.Height, _capture.Format.FrameRate));
                    lock (_gate)
                    {
                        retired.Add(_encoder);
                        _encoder = replacement;
                        _encoderWidth = raw.Width;
                        _encoderHeight = raw.Height;
                    }
                    _log?.Invoke($"[host] 显示分辨率变化为 {raw.Width}x{raw.Height}，已重建编码器 {replacement.Name}（硬件={replacement.IsHardware}）");
                    rebuild = true;
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[host] 分辨率变化后重建编码器失败: {ex.Message}");
                }
            }
            if (rebuild)
            {
                foreach (IVideoEncoder oldEncoder in retired)
                {
                    try
                    {
                        await oldEncoder.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }

            IReadOnlyList<EncodedVideoFrame> frames;
            IVideoEncoder current;
            lock (_gate)
            {
                current = _encoder;
            }
            frames = await current.EncodeAsync(raw, ct).ConfigureAwait(false);
            if (frames.Count == 0)
            {
                continue;
            }
            lock (_gate)
            {
                for (int i = 1; i < frames.Count; i++)
                {
                    _pending.Enqueue(frames[i]);
                }
            }
            return frames[0];
        }
        return null;
    }

    public Task RequestKeyFrameAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            _encoder.RequestKeyFrame();
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 编码参数重新协商（video.renegotiate）：码率经 ICodecAPI 即时热重配（回读为准）；
    /// 帧率不支持流中修改，加入待重建队列，ReadFrameAsync 在下一帧前按新帧率重建编码器生效。
    /// 失败时返回 Ok=false 且不改变任何参数（回退保持原值）。
    /// </summary>
    public async Task<VideoRenegotiateResult> RenegotiateAsync(VideoRenegotiateRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        int? appliedFps = null;
        int? appliedBitrateKbps = null;
        string? error = null;
        IVideoEncoder current;
        lock (_gate)
        {
            current = _encoder;
        }

        if (request.BitrateKbps is int kb && kb > 0)
        {
            if (current is IVideoEncoderHotReconfig hot && hot.TrySetBitRate(kb * 1000, out int appliedBps))
            {
                appliedBitrateKbps = Math.Max(1, appliedBps / 1000);
            }
            else
            {
                error = "当前编码器不支持码率热重配，已保持原码率";
            }
        }

        if (error is null && request.Fps is int fps)
        {
            if (fps is < 1 or > 240)
            {
                error = $"帧率无效（{fps}，支持 1-240）";
            }
            else
            {
                lock (_gate)
                {
                    _pendingFps = fps;
                }
                appliedFps = fps;
            }
        }

        if (error is not null)
        {
            return new VideoRenegotiateResult(false, error, appliedFps, appliedBitrateKbps);
        }
        try
        {
            await RequestKeyFrameAsync(ct).ConfigureAwait(false);
        }
        catch
        {
        }
        return new VideoRenegotiateResult(true, null, appliedFps, appliedBitrateKbps);
    }

    public Task FrameSentAsync(EncodedVideoFrame frame, CancellationToken ct = default) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}
