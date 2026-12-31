using P2PRemote.Video;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>
/// H.264 编码器：优先 Media Foundation 硬件编码 MFT（NV12 DXGI 表面输入，零拷贝），
/// 初始化或运行失败时自动回退软件 H.264 MFT（NV12 系统内存输入）。
/// 严格规避编码器踩坑：先设输出类型再设输入类型；异步 MFT 用专用线程阻塞 GetEvent；
/// 事件计数缓存；ProcessOutput 对提供样本的 MFT 传 pSample=NULL；输出统一 Annex-B。
/// </summary>
public sealed class MftH264Encoder : IVideoEncoder, IVideoEncoderHotReconfig
{
    private readonly VideoPipelineOptions _options;
    private readonly Action<string>? _log;
    private readonly D3D11VideoResources? _sharedResources;
    private MftEncoderCore? _core;
    private string? _fallbackReason;
    private bool _softwareFallback;
    private int _hardwareMode; // 0 = 硬件编码 + DXGI 表面输入；1 = 硬件编码 + 系统内存输入
    private bool _forceKeyFrame;
    private int _disposed;

    public MftH264Encoder(VideoPipelineOptions options, Action<string>? log = null, D3D11VideoResources? sharedResources = null)
    {
        _options = options;
        _log = log;
        _sharedResources = sharedResources;

        if (options.PreferHardwareEncode)
        {
            try
            {
                _core = new MftEncoderCore(options, hardware: true, log, sharedResources, preferDxgiInput: true);
            }
            catch (Exception ex)
            {
                _softwareFallback = true;
                _fallbackReason = $"硬件编码器不可用: {ex.Message}";
                _log?.Invoke("[encoder] " + _fallbackReason + "，自动回退软件编码");
            }
        }

        _core ??= new MftEncoderCore(options, hardware: false, log, sharedResources, preferDxgiInput: false);
    }

    public string Name => _core?.Name ?? "uninitialized";
    public VideoCodec Codec => VideoCodec.H264;
    public bool IsHardware => _core?.IsHardware ?? false;
    public string? FallbackReason => _fallbackReason;

    public void RequestKeyFrame() => _forceKeyFrame = true;

    /// <summary>热重配码率（ICodecAPI 即时生效；调用方应避免与 EncodeAsync 并发，Host 侧经会话串行化）。</summary>
    public bool TrySetBitRate(int bitsPerSecond, out int appliedBitsPerSecond)
    {
        MftEncoderCore? core = _core;
        if (core is null)
        {
            appliedBitsPerSecond = 0;
            return false;
        }
        return core.TrySetBitRate(bitsPerSecond, out appliedBitsPerSecond);
    }

    public ValueTask<IReadOnlyList<EncodedVideoFrame>> EncodeAsync(RawVideoFrame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(MftH264Encoder));
        }

        while (true)
        {
            try
            {
                return ValueTask.FromResult(_core!.Encode(frame, ref _forceKeyFrame, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_core!.IsHardware && _options.PreferHardwareEncode && _hardwareMode == 0)
                {
                    _hardwareMode = 1;
                    _log?.Invoke($"[encoder] 硬件编码（DXGI 表面输入）失败: {ex.Message}，改用系统内存输入重试硬件编码");
                    _core.Dispose();
                    _core = new MftEncoderCore(_options, hardware: true, _log, _sharedResources, preferDxgiInput: false);
                    _core.ForceKeyFrame();
                    continue;
                }
                if (_core.IsHardware && _options.PreferHardwareEncode && !_softwareFallback)
                {
                    _softwareFallback = true;
                    _fallbackReason = $"硬件编码运行失败: {ex.Message}";
                    _log?.Invoke("[encoder] " + _fallbackReason + "，运行时回退软件编码");
                    _core.Dispose();
                    _core = new MftEncoderCore(_options, hardware: false, _log, _sharedResources, preferDxgiInput: false);
                    _core.ForceKeyFrame();
                    continue;
                }
                throw;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        _core?.Dispose();
        _core = null;
        return ValueTask.CompletedTask;
    }
}

internal sealed class MftEncoderCore : IDisposable
{
    private readonly VideoPipelineOptions _options;
    private readonly Action<string>? _log;
    private readonly bool _hardware;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _durationHns;
    private readonly D3D11VideoResources? _sharedResources;

    private D3D11VideoResources? _resources;
    private bool _ownsResources;
    private MftTransformSession? _session;
    private VideoProcessorConverter? _converter;
    private readonly ID3D11Texture2D?[] _nv12Textures = new ID3D11Texture2D?[2];
    private ID3D11Texture2D? _nv12Staging;
    private int _frameIndex;
    private byte[] _sequenceHeader = Array.Empty<byte>();
    private string _name = "uninitialized";
    private bool _useDxgiInput;
    private bool _dxgiInputFailed;
    private bool _forceKeyFrameOnce;
    private bool _producedOutput;
    private bool _loggedInputStats;
    private bool _codecApiKeyFrameFailed;
    private IMFSample? _pendingInputSample;
    private int _disposed;

    public bool IsHardware => _hardware;
    public string Name => _name;

    /// <summary>热重配平均码率：ICodecAPI 设置 + 回读校验（流中生效，硬件/软件 MFT 支持度不同，失败返回 false 保持原参数）。</summary>
    public bool TrySetBitRate(int bitsPerSecond, out int appliedBitsPerSecond)
    {
        appliedBitsPerSecond = 0;
        if (_disposed != 0 || _session is null || bitsPerSecond <= 0)
        {
            return false;
        }
        IntPtr ptr = _session.Transform.NativePointer;
        uint target = (uint)Math.Clamp(bitsPerSecond, 100_000, 500_000_000);
        if (!CodecApi.TrySetUInt32(ptr, CodecApi.CommonMeanBitRate, target, out string? err))
        {
            _log?.Invoke($"[encoder] 热重配码率失败: {err}");
            return false;
        }
        if (CodecApi.TryGetUInt32(ptr, CodecApi.CommonMeanBitRate, out uint readBack, out _))
        {
            appliedBitsPerSecond = (int)readBack;
        }
        else
        {
            appliedBitsPerSecond = (int)target;
        }
        _log?.Invoke($"[encoder] 热重配码率成功 target={target} bps 回读={appliedBitsPerSecond} bps");
        return true;
    }

    /// <summary>热重配帧率：多数 MFT 不支持流中修改（返回 false，由上层按下一帧重建编码器）。</summary>
    public bool TrySetFrameRate(int fps, out int appliedFps)
    {
        appliedFps = 0;
        return false;
    }

    private readonly bool _preferDxgiInput;

    public MftEncoderCore(VideoPipelineOptions options, bool hardware, Action<string>? log, D3D11VideoResources? sharedResources = null, bool preferDxgiInput = true)
    {
        _options = options;
        _log = log;
        _sharedResources = sharedResources;
        _hardware = hardware;
        _preferDxgiInput = preferDxgiInput;
        _width = Math.Max(2, options.Width & ~1);
        _height = Math.Max(2, options.Height & ~1);
        _fps = Math.Max(1, options.FrameRate);
        _durationHns = 10_000_000L / _fps;

        MediaFoundationRuntime.EnsureStarted();

        try
        {
            Initialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void ForceKeyFrame() => _forceKeyFrameOnce = true;

    private void Initialize()
    {
        _resources = _sharedResources ?? new D3D11VideoResources();
        _ownsResources = _sharedResources is null;
        if (_hardware && _resources.DeviceManager is null)
        {
            throw new InvalidOperationException("无法创建 DXGI Device Manager，硬件编码不可用");
        }

        Guid nv12 = VideoFormatGuids.NV12;
        Guid h264 = VideoFormatGuids.H264;
        Exception? lastError;

        if (_hardware)
        {
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagHardware, nv12, h264, excludeHardware: false);
        }
        else
        {
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagSyncMft, nv12, h264, excludeHardware: true)
                        ?? TryEnumerateAndActivate(MftEnumerator.EnumFlagSortAndFilter, nv12, h264, excludeHardware: true)
                        ?? TryEnumerateAndActivate(0, nv12, h264, excludeHardware: true);
        }

        if (_session is null)
        {
            throw new InvalidOperationException($"未找到可用的 H.264 {(_hardware ? "硬件" : "软件")}编码器 MFT: {lastError?.Message ?? "无候选"}");
        }

        _name = _session.Name;
        _log?.Invoke($"[encoder] 使用 MFT: {_name} (hardware={_hardware}, async={_session.IsAsync}, providesSamples={_session.ProvidesSamples})");

        _converter = new VideoProcessorConverter(_resources!, _width, _height, Vortice.DXGI.Format.B8G8R8A8_UNorm, _width, _height, Vortice.DXGI.Format.NV12, _fps);
        // 双缓冲 NV12 输入纹理：避免异步硬件编码器尚未读完上一帧时被下一帧覆盖。
        _nv12Textures[0] = _resources!.CreateNv12Texture(_width, _height);
        _nv12Textures[1] = _resources.CreateNv12Texture(_width, _height);
        _nv12Staging = _resources.CreateStagingTexture(_width, _height, Vortice.DXGI.Format.NV12, CpuAccessFlags.Read);
        _useDxgiInput = _hardware && _preferDxgiInput && _resources.DeviceManager is not null;

        ConfigureCodecApi();

        _session.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _session.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
    }

    /// <summary>通过 ICodecAPI 设置码率控制参数（部分编码器 MFT 仅靠 MF_MT_AVG_BITRATE 不生效）。</summary>
    private void ConfigureCodecApi()
    {
        IntPtr ptr = _session!.Transform.NativePointer;
        uint targetBitRate = (uint)Math.Max(100_000, _options.BitRate);
        if (CodecApi.TryIsSupported(ptr, CodecApi.CommonRateControlMode, out bool supported, out string? err))
        {
            _log?.Invoke($"[encoder] ICodecAPI 码率控制支持={supported}" + (err is null ? "" : $", err={err}"));
        }
        else
        {
            _log?.Invoke($"[encoder] ICodecAPI 查询失败（继续使用媒体类型属性）: {err}");
        }

        if (CodecApi.TrySetUInt32(ptr, CodecApi.CommonMeanBitRate, targetBitRate, out string? e2))
        {
            _log?.Invoke($"[encoder] ICodecAPI 设置平均码率={targetBitRate} bps");
        }
        else
        {
            _log?.Invoke($"[encoder] ICodecAPI 设置平均码率失败: {e2}");
        }

        // 依次尝试 CBR(0) / PeakConstrainedVBR(1) / UnconstrainedVBR(2) / Quality(3) / LowDelayVBR(4)，
        // 选择编码器接受的第一种模式（各类硬件 MFT 支持的模式不同）。
        (uint mode, string name)[] rateModes =
        {
            (0u, "CBR"),
            (1u, "PeakConstrainedVBR"),
            (2u, "UnconstrainedVBR"),
            (3u, "Quality"),
            (4u, "LowDelayVBR"),
        };
        if (CodecApi.TryIsModifiable(ptr, CodecApi.CommonRateControlMode, out bool modifiable, out string? eMod))
        {
            _log?.Invoke($"[encoder] ICodecAPI 码率控制模式可修改={modifiable}");
        }
        else
        {
            _log?.Invoke($"[encoder] ICodecAPI 查询码率控制模式可修改性失败: {eMod}");
        }
        if (CodecApi.TryGetUInt32(ptr, CodecApi.CommonRateControlMode, out uint currentMode, out string? eGetMode))
        {
            _log?.Invoke($"[encoder] ICodecAPI 当前码率控制模式={currentMode}");
        }
        else
        {
            _log?.Invoke($"[encoder] ICodecAPI 回读码率控制模式失败: {eGetMode}");
        }
        string? lastModeError = null;
        bool modeSet = false;
        foreach (var (modeValue, modeName) in rateModes)
        {
            if (CodecApi.TrySetUInt32(ptr, CodecApi.CommonRateControlMode, modeValue, out string? modeErr)
                || CodecApi.TrySetInt32(ptr, CodecApi.CommonRateControlMode, (int)modeValue, out modeErr))
            {
                _log?.Invoke($"[encoder] ICodecAPI 设置码率控制模式={modeName}({modeValue})");
                modeSet = true;
                break;
            }
            lastModeError ??= modeErr;
        }
        if (!modeSet)
        {
            _log?.Invoke($"[encoder] ICodecAPI 设置码率控制模式失败: {lastModeError}");
        }
        if (_options.KeyFrameInterval > 0)
        {
            if (CodecApi.TrySetUInt32(ptr, CodecApi.MpegGopSize, (uint)_options.KeyFrameInterval, out string? e3))
            {
                _log?.Invoke($"[encoder] ICodecAPI 设置 GOP={_options.KeyFrameInterval}");
            }
            else
            {
                _log?.Invoke($"[encoder] ICodecAPI 设置 GOP 失败: {e3}");
            }
        }
        if (CodecApi.TryGetUInt32(ptr, CodecApi.CommonMeanBitRate, out uint readBack, out _))
        {
            _log?.Invoke($"[encoder] ICodecAPI 回读平均码率={readBack} bps");
        }
    }

    private Exception? TryEnumerateAndActivate(uint flags, Guid inputSubtype, Guid outputSubtype, bool excludeHardware)
    {
        Exception? lastError = null;
        List<IMFActivate> candidates;
        try
        {
            candidates = MftEnumerator.Enumerate(TransformCategoryGuids.VideoEncoder, flags, inputSubtype, outputSubtype);
        }
        catch (Exception ex)
        {
            return ex;
        }

        var consumed = new HashSet<IMFActivate>();
        IMFActivate? selected = null;
        foreach (var activate in candidates)
        {
            if (excludeHardware && MftEnumerator.IsHardware(activate))
            {
                consumed.Add(activate);
                activate.Dispose();
                continue;
            }

            string candidateName = MftEnumerator.GetFriendlyName(activate);
            MftTransformSession? session = null;
            try
            {
                session = MftTransformSession.ActivateTransform(activate, candidateName);
                consumed.Add(activate);
                if (_hardware)
                {
                    // 踩坑：MFT_MESSAGE_SET_D3D_MANAGER 必须在 SetInputType / SetOutputType 之前发送。
                    session.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_resources!.DeviceManager!.NativePointer);
                }
                try
                {
                    session.Transform.Attributes.Set(MftConstants.LowLatency, 1u);
                }
                catch
                {
                }

                // 踩坑：编码器必须先设置输出类型，再设置输入类型。
                ConfigureOutputType(session);
                ConfigureInputType(session);

                _session = session;
                selected = activate;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log?.Invoke($"[encoder] 候选 MFT \"{candidateName}\" 配置失败: {ex.Message}");
                if (session is not null)
                {
                    session.Dispose();
                }
                else
                {
                    consumed.Add(activate);
                    try
                    {
                        activate.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        foreach (var activate in candidates)
        {
            if (!ReferenceEquals(activate, selected) && !consumed.Contains(activate))
            {
                try
                {
                    activate.Dispose();
                }
                catch
                {
                }
            }
        }
        return _session is null ? lastError : null;
    }

    private IMFMediaType CreateH264OutputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        try
        {
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            ApplyVideoParams(type, _width, _height, _fps);
            type.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)Math.Max(100_000, _options.BitRate));
            if (_options.KeyFrameInterval > 0)
            {
                type.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)_options.KeyFrameInterval);
            }
            return type;
        }
        catch
        {
            type.Dispose();
            throw;
        }
    }

    private IMFMediaType CreateNv12InputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        try
        {
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
            ApplyVideoParams(type, _width, _height, _fps);
            return type;
        }
        catch
        {
            type.Dispose();
            throw;
        }
    }

    private void ConfigureOutputType(MftTransformSession session)
    {
        Exception? firstError = null;
        using (var preferred = CreateH264OutputType())
        {
            try
            {
                session.Transform.SetOutputType(0, preferred, 0);
                return;
            }
            catch (Exception ex)
            {
                firstError = ex;
            }
        }

        var available = session.GetAvailableOutputTypes();
        Exception? lastError = firstError;
        try
        {
            foreach (var type in available)
            {
                try
                {
                    if (!IsSubtype(type, VideoFormatGuids.H264))
                    {
                        continue;
                    }
                    ApplyVideoParams(type, _width, _height, _fps);
                    type.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)Math.Max(100_000, _options.BitRate));
                    if (_options.KeyFrameInterval > 0)
                    {
                        type.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)_options.KeyFrameInterval);
                    }
                    session.Transform.SetOutputType(0, type, 0);
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }
        finally
        {
            foreach (var type in available)
            {
                type.Dispose();
            }
        }
        throw new InvalidOperationException($"无法设置 H.264 输出类型: {lastError?.Message}", lastError);
    }

    private void ConfigureInputType(MftTransformSession session)
    {
        Exception? firstError = null;
        using (var preferred = CreateNv12InputType())
        {
            try
            {
                session.Transform.SetInputType(0, preferred, 0);
                session.RefreshStreamInfo();
                return;
            }
            catch (Exception ex)
            {
                firstError = ex;
            }
        }

        var available = session.GetAvailableInputTypes();
        Exception? lastError = firstError;
        try
        {
            foreach (var type in available)
            {
                try
                {
                    if (!IsSubtype(type, VideoFormatGuids.NV12))
                    {
                        continue;
                    }
                    ApplyVideoParams(type, _width, _height, _fps);
                    session.Transform.SetInputType(0, type, 0);
                    session.RefreshStreamInfo();
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }
        finally
        {
            foreach (var type in available)
            {
                type.Dispose();
            }
        }
        throw new InvalidOperationException($"无法设置 NV12 输入类型: {lastError?.Message}", lastError);
    }

    private static void ApplyVideoParams(IMFMediaType type, int width, int height, int fps)
    {
        // MF_MT_FRAME_SIZE：高 32 位为宽、低 32 位为高（与 MFSetAttributeSize 一致）。
        type.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)width << 32) | (uint)height);
        type.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)Math.Max(1, fps) << 32) | 1UL);
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, ((ulong)1 << 32) | 1UL);
        type.Set(MediaTypeAttributeKeys.InterlaceMode, MftConstants.MediaTypeVideoInterlaceProgressive);
    }

    private static bool IsSubtype(IMFMediaType type, Guid expected)
    {
        try
        {
            return type.GetGUID(MediaTypeAttributeKeys.Subtype) == expected;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<EncodedVideoFrame> Encode(RawVideoFrame frame, ref bool forceKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(MftEncoderCore));
        }
        if (frame.NativeSurface is not ID3D11Texture2D bgra)
        {
            throw new NotSupportedException("MftH264Encoder 需要 DXGI BGRA 纹理输入");
        }
        if (frame.Width != _width || frame.Height != _height)
        {
            throw new NotSupportedException($"编码器尺寸 {_width}x{_height} 与输入 {frame.Width}x{frame.Height} 不一致");
        }

        var session = _session!;
        var results = new List<EncodedVideoFrame>();
        DrainOutputs(session, frame, results);

        // GPU BGRA → NV12（D3D11 VideoProcessor）
        ID3D11Texture2D nv12Texture = _nv12Textures[_frameIndex & 1]!;
        _frameIndex++;
        _converter!.Blit(bgra, nv12Texture);

        long timeHns = frame.PtsUs * 10;
        bool keyRequest = forceKey || _forceKeyFrameOnce;
        forceKey = false;
        _forceKeyFrameOnce = false;
        if (keyRequest)
        {
            // CODECAPI_AVEncVideoForceKeyFrame：对支持 ICodecAPI 的编码器（如 AMDh264Encoder）可靠触发 IDR。
            if (!CodecApi.TrySetBool(session.Transform.NativePointer, CodecApi.VideoForceKeyFrame, true, out string? kfErr)
                && !_codecApiKeyFrameFailed)
            {
                _codecApiKeyFrameFailed = true;
                _log?.Invoke($"[encoder] ICodecAPI 强制关键帧不可用（改用样本属性尽力而为）: {kfErr}");
            }
        }

        bool inputDone = false;
        Exception? lastInputError = null;
        for (int attempt = 0; attempt < 2 && !inputDone; attempt++)
        {
            bool useDxgi = _useDxgiInput && attempt == 0;
            IMFSample? sample = null;
            try
            {
                if (useDxgi)
                {
                    sample = MftSampleHelper.CreateSampleFromDxgiTexture(nv12Texture, timeHns, _durationHns);
                }
                else
                {
                    byte[] nv12 = _resources!.ReadNv12(nv12Texture, _nv12Staging!, _width, _height);
                    if (!_loggedInputStats)
                    {
                        _loggedInputStats = true;
                        _log?.Invoke("[encoder] 首帧 NV12 输入统计: " + DescribeNv12Luma(nv12, _width, _height));
                    }
                    sample = MftSampleHelper.CreateSampleFromBytes(nv12, timeHns, _durationHns);
                }

                if (keyRequest)
                {
                    TryForceKeyFrameOnSample(sample);
                }

                session.WaitForNeedInput(ct, 100);
                session.ProcessInput(sample);
                inputDone = true;
                session.ConsumeNeedInput();
                // 异步硬件 MFT 在 ProcessInput 返回后仍可能异步读取输入样本/表面，
                // 延迟到本次输出完成（WaitForHaveOutput + DrainOutputs）后再释放，避免驱动访问已释放的 DXGI 表面。
                _pendingInputSample?.Dispose();
                _pendingInputSample = sample;
                sample = null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastInputError = ex;
                if (useDxgi && !_dxgiInputFailed)
                {
                    _dxgiInputFailed = true;
                    _useDxgiInput = false;
                    _log?.Invoke($"[encoder] DXGI 表面输入失败，切换系统内存输入: {ex.Message}");
                    continue;
                }
                throw;
            }
            finally
            {
                sample?.Dispose();
            }
        }
        if (!inputDone)
        {
            throw new InvalidOperationException("编码器 ProcessInput 失败", lastInputError);
        }

        if (session.IsAsync)
        {
            // 首帧（IDR）编码可能明显慢于后续帧，首次等待放宽到 500ms。
            session.WaitForHaveOutput(ct, _producedOutput ? 100 : 500);
        }
        DrainOutputs(session, frame, results);
        _pendingInputSample?.Dispose();
        _pendingInputSample = null;
        return results;
    }

    private static string DescribeNv12Luma(byte[] nv12, int width, int height)
    {
        int ySize = width * height;
        if (nv12.Length < ySize || width <= 0 || height <= 0)
        {
            return "数据长度不足";
        }
        int step = Math.Max(1, ySize / 20000);
        int min = 255, max = 0;
        long sum = 0, count = 0;
        for (int i = 0; i < ySize; i += step)
        {
            byte v = nv12[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
            count++;
        }
        return $"Y mean={(double)sum / Math.Max(1, count):F1} min={min} max={max} samples={count}";
    }

    private static void TryForceKeyFrameOnSample(IMFSample sample)
    {
        try
        {
            // 部分 MFT 支持通过样本属性指定 IDR；不支持的编码器会忽略并等待下一个 GOP。
            sample.Set(SampleAttributeKeys.VideoEncodePictureType, MftConstants.PictureTypeIdr);
        }
        catch
        {
        }
    }

    private void DrainOutputs(MftTransformSession session, RawVideoFrame inputFrame, List<EncodedVideoFrame> results)
    {
        for (int iteration = 0; iteration < 16; iteration++)
        {
            if (session.IsAsync && session.HaveOutputCount <= 0)
            {
                break;
            }

            IMFSample? provided = null;
            if (!session.ProvidesSamples)
            {
                int size = Math.Max(session.OutputInfo.Size, 1 << 16);
                size = Math.Max(size, _width * _height / 2);
                size = Math.Min(size, 16 * 1024 * 1024);
                provided = MftSampleHelper.CreateOutputSample(size);
            }

            MftProcessOutputResult result;
            try
            {
                result = session.ProcessOutput(provided);
            }
            catch
            {
                provided?.Dispose();
                throw;
            }

            if (result.Kind == MftOutputKind.StreamChange)
            {
                provided?.Dispose();
                RenegotiateOutputType(session);
                continue;
            }
            if (result.Kind == MftOutputKind.NeedMoreInput)
            {
                provided?.Dispose();
                break;
            }

            session.ConsumeHaveOutput();
            IMFSample? sample = result.Sample;
            if (sample is null)
            {
                continue;
            }
            try
            {
                results.Add(ConvertOutputSample(session, sample, inputFrame));
                _producedOutput = true;
            }
            finally
            {
                // 自备样本场景 ProcessOutput 已统一返回 providedSample，这里只释放一次。
                sample.Dispose();
            }
        }
    }

    private void RenegotiateOutputType(MftTransformSession session)
    {
        var available = session.GetAvailableOutputTypes();
        Exception? lastError = null;
        try
        {
            foreach (var type in available)
            {
                try
                {
                    if (!IsSubtype(type, VideoFormatGuids.H264))
                    {
                        continue;
                    }
                    session.Transform.SetOutputType(0, type, 0);
                    session.RefreshStreamInfo();
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
        }
        finally
        {
            foreach (var type in available)
            {
                type.Dispose();
            }
        }
        throw new InvalidOperationException("编码器流格式变化后无法重新协商输出类型", lastError);
    }

    private EncodedVideoFrame ConvertOutputSample(MftTransformSession session, IMFSample sample, RawVideoFrame inputFrame)
    {
        byte[] raw = MftSampleHelper.ReadSampleBytes(sample);

        try
        {
            using var outType = session.Transform.GetOutputCurrentType(0);
            byte[] blob = outType.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader);
            if (blob.Length > 0)
            {
                _sequenceHeader = blob;
            }
        }
        catch
        {
        }

        bool cleanPoint = false;
        try
        {
            if (sample.GetUInt32(SampleAttributeKeys.CleanPoint, out uint cp).Success && cp != 0)
            {
                cleanPoint = true;
            }
        }
        catch
        {
        }

        // 统一为 Annex-B：硬件编码器若输出 AVCC 会被转换；关键帧缺少 SPS/PPS 时从序列头补齐。
        byte[] annex = AnnexB.ToAnnexB(raw);
        bool keyFrame = cleanPoint || AnnexB.ContainsIdr(annex);
        byte[] payload = AnnexB.Normalize(annex, _sequenceHeader, keyFrame);

        long ptsHns = 0;
        try
        {
            ptsHns = sample.SampleTime;
        }
        catch
        {
        }
        long ptsUs = ptsHns > 0 ? ptsHns / 10 : inputFrame.PtsUs;

        return new EncodedVideoFrame
        {
            Codec = VideoCodec.H264,
            Flags = keyFrame ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None,
            Width = _width,
            Height = _height,
            Sequence = inputFrame.Sequence,
            PtsUs = ptsUs,
            Payload = payload,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _session?.ProcessMessage(TMessageType.MessageCommandDrain, 0);
        }
        catch
        {
        }
        _session?.Dispose();
        _session = null;
        _pendingInputSample?.Dispose();
        _pendingInputSample = null;
        _converter?.Dispose();
        _converter = null;
        for (int i = 0; i < _nv12Textures.Length; i++)
        {
            _nv12Textures[i]?.Dispose();
            _nv12Textures[i] = null;
        }
        _nv12Staging?.Dispose();
        _nv12Staging = null;
        if (_ownsResources)
        {
            _resources?.Dispose();
        }
        _resources = null;
    }
}
