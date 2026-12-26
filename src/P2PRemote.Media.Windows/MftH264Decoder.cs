using System.IO;
using P2PRemote.Video;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>
/// H.264 解码器：硬件优先、失败自动回退软件。
/// 硬件路径分两级：
/// 1) 独立硬件解码 MFT（MFT_ENUM_FLAG_HARDWARE，如 Intel QSV / NVIDIA / AMD 厂商解码器），附带 D3D11 Device Manager；
/// 2) 若系统未注册独立 H.264 硬件解码 MFT（部分 AMD 驱动即如此），则把 D3D11 Device Manager 绑定到系统 H.264 解码 MFT
///    （如 Microsoft H264 Video Decoder MFT），由其走 DXVA/D3D11 输出 DXGI NV12 表面；首帧观察到 DXGI 表面即认定为硬件解码。
/// 初始化或运行时失败均自动回退纯软件 H.264 解码 MFT（NV12 系统内存）。
/// 踩坑规避：专用线程阻塞 GetEvent、事件计数缓存、ProcessOutput 对提供样本的 MFT 传 pSample=NULL、
/// 发送解码器 PROVIDES_SAMPLES 消息常量 0x1000（不是 0x1）。
/// </summary>
public sealed class MftH264Decoder : IVideoDecoder
{
    private readonly bool _preferHardware;
    private readonly Action<string>? _log;
    private MftDecoderCore? _core;
    private bool _hardwareFailed;
    private string? _fallbackReason;
    private int _disposed;

    public MftH264Decoder(bool preferHardware, Action<string>? log = null)
    {
        _preferHardware = preferHardware;
        _log = log;
    }

    public string Name => _core?.Name ?? (_preferHardware ? "MFT H.264 Decoder (pending)" : "MFT H.264 Decoder [SW]");
    public bool IsHardware => _core?.IsHardware ?? false;
    public string? FallbackReason => _fallbackReason;
    public string? Backend => _core?.Backend;

    public ValueTask<IReadOnlyList<DecodedVideoFrame>> DecodeAsync(EncodedVideoFrame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(MftH264Decoder));
        }

        if (_core is null)
        {
            if (_preferHardware)
            {
                try
                {
                    _core = new MftDecoderCore(frame, DecoderAccelerationMode.HardwareMft, _log);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[decoder] 未找到可用的独立硬件解码 MFT（{ex.Message}），尝试 D3D11 硬件解码路径");
                }

                if (_core is null)
                {
                    try
                    {
                        _core = new MftDecoderCore(frame, DecoderAccelerationMode.D3D11Attached, _log);
                    }
                    catch (Exception ex)
                    {
                        _fallbackReason = $"D3D11 硬件解码不可用: {ex.Message}";
                        _log?.Invoke("[decoder] " + _fallbackReason + "，自动回退软件解码");
                    }
                }
            }
            _core ??= new MftDecoderCore(frame, DecoderAccelerationMode.Software, _log);
        }

        try
        {
            return ValueTask.FromResult(_core.Decode(frame, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && _core.Mode != DecoderAccelerationMode.Software && !_hardwareFailed)
        {
            _hardwareFailed = true;
            _fallbackReason = $"硬件解码运行失败: {ex.Message}";
            _log?.Invoke("[decoder] " + _fallbackReason + "，运行时回退软件解码");
            _core.Dispose();
            _core = new MftDecoderCore(frame, DecoderAccelerationMode.Software, _log);
            return ValueTask.FromResult(_core.Decode(frame, ct));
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

internal enum DecoderAccelerationMode
{
    /// <summary>纯软件 MFT，不绑定 D3D11 Device Manager。</summary>
    Software,
    /// <summary>系统 H.264 解码 MFT + D3D11 Device Manager（DXVA 路径，输出 DXGI 表面即硬件解码生效）。</summary>
    D3D11Attached,
    /// <summary>独立硬件解码 MFT（MFT_ENUM_FLAG_HARDWARE）+ D3D11 Device Manager。</summary>
    HardwareMft,
}

internal sealed class MftDecoderCore : IDisposable
{
    private readonly Action<string>? _log;
    private readonly DecoderAccelerationMode _mode;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _durationHns;

    private D3D11VideoResources? _resources;
    private MftTransformSession? _session;
    private ID3D11Texture2D? _staging;
    private readonly Dictionary<IntPtr, ID3D11Texture2D> _dxgiTextureCache = new();
    private int _stride;
    private bool _producedOutput;
    private bool _dxgiOutputObserved;
    private bool _outputKindLogged;
    private bool _d3dManagerSet;
    private string _name = "uninitialized";
    private int _disposed;

    public DecoderAccelerationMode Mode => _mode;
    public bool IsHardware => _mode == DecoderAccelerationMode.HardwareMft || _dxgiOutputObserved;

    public string Name => _dxgiOutputObserved && _mode != DecoderAccelerationMode.HardwareMft
        ? $"{_name} [D3D11 DXVA]"
        : _name;

    public string Backend => _dxgiOutputObserved && _mode != DecoderAccelerationMode.HardwareMft
        ? "D3D11 DXVA"
        : _mode switch
        {
            DecoderAccelerationMode.HardwareMft => "硬件 MFT",
            DecoderAccelerationMode.D3D11Attached => "软件 MFT（D3D11 未产出 DXGI 表面）",
            _ => "软件 MFT",
        };

    public MftDecoderCore(EncodedVideoFrame firstFrame, DecoderAccelerationMode mode, Action<string>? log)
    {
        _log = log;
        _mode = mode;
        _width = Math.Max(2, firstFrame.Width);
        _height = Math.Max(2, firstFrame.Height);
        _fps = 60;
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

    private void Initialize()
    {
        if (_mode != DecoderAccelerationMode.Software)
        {
            try
            {
                _resources = new D3D11VideoResources();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法创建 D3D11 资源，硬件解码不可用", ex);
            }
            if (_resources.DeviceManager is null)
            {
                throw new InvalidOperationException("无法创建 DXGI Device Manager，硬件解码不可用");
            }
        }

        Guid h264 = VideoFormatGuids.H264;
        Guid nv12 = VideoFormatGuids.NV12;
        Exception? lastError;

        if (_mode == DecoderAccelerationMode.HardwareMft)
        {
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagHardware, h264, nv12, excludeHardware: false);
        }
        else
        {
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagSyncMft, h264, nv12, excludeHardware: true)
                        ?? TryEnumerateAndActivate(MftEnumerator.EnumFlagSortAndFilter, h264, nv12, excludeHardware: true)
                        ?? TryEnumerateAndActivate(0, h264, nv12, excludeHardware: true);
        }

        if (_session is null)
        {
            string kind = _mode == DecoderAccelerationMode.HardwareMft ? "硬件" : "软件";
            throw new InvalidOperationException($"未找到可用的 H.264 {kind}解码器 MFT: {lastError?.Message ?? "无候选"}");
        }

        _name = _session.Name;
        _log?.Invoke($"[decoder] 使用 MFT: {_name} (mode={_mode}, hardware={IsHardware}, async={_session.IsAsync}, providesSamples={_session.ProvidesSamples}, d3dManager={_d3dManagerSet})");

        // 踩坑：解码器 PROVIDES_SAMPLES 消息常量为 0x1000（不是 0x1）；不支持的解码器忽略即可。
        bool sent = _session.TryProcessMessage((TMessageType)MftConstants.DecoderProvidesSamplesMessage, 0);
        if (!sent)
        {
            _log?.Invoke("[decoder] 解码器未接受 0x1000 PROVIDES_SAMPLES 消息，继续使用默认行为");
        }

        _session.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _session.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        UpdateOutputStride();
    }

    private Exception? TryEnumerateAndActivate(uint flags, Guid inputSubtype, Guid outputSubtype, bool excludeHardware)
    {
        Exception? lastError = null;
        List<IMFActivate> candidates;
        try
        {
            candidates = MftEnumerator.Enumerate(TransformCategoryGuids.VideoDecoder, flags, inputSubtype, outputSubtype);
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
                try { activate.Dispose(); } catch { }
                continue;
            }

            string candidateName = MftEnumerator.GetFriendlyName(activate);
            MftTransformSession? session = null;
            try
            {
                session = MftTransformSession.ActivateTransform(activate, candidateName);
                consumed.Add(activate);

                if (_resources?.DeviceManager is not null)
                {
                    // 踩坑/文档要求：SET_D3D_MANAGER 必须在设置输入/输出类型之前发送。
                    try
                    {
                        session.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_resources.DeviceManager.NativePointer);
                        _d3dManagerSet = true;
                    }
                    catch (Exception ex)
                    {
                        if (_mode == DecoderAccelerationMode.HardwareMft)
                        {
                            throw;
                        }
                        _log?.Invoke($"[decoder] 候选 MFT \"{candidateName}\" 设置 D3D Manager 失败（继续软件解码）: {ex.Message}");
                    }
                }
                try
                {
                    session.Transform.Attributes.Set(MftConstants.LowLatency, 1u);
                }
                catch
                {
                }

                ConfigureTypes(session);

                _session = session;
                selected = activate;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log?.Invoke($"[decoder] 候选 MFT \"{candidateName}\" 配置失败: {ex.Message}");
                if (session is not null)
                {
                    session.Dispose();
                }
                else
                {
                    consumed.Add(activate);
                    try { activate.Dispose(); } catch { }
                }
            }
        }

        foreach (var activate in candidates)
        {
            if (!ReferenceEquals(activate, selected) && !consumed.Contains(activate))
            {
                try { activate.Dispose(); } catch { }
            }
        }
        return _session is null ? lastError : null;
    }

    private void ConfigureTypes(MftTransformSession session)
    {
        Exception? inputError = null;
        bool inputSet = false;
        using (var preferred = CreateH264InputType())
        {
            try
            {
                session.Transform.SetInputType(0, preferred, 0);
                inputSet = true;
            }
            catch (Exception ex)
            {
                inputError = ex;
            }
        }
        if (!inputSet)
        {
            var available = session.GetAvailableInputTypes();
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
                        try
                        {
                            ApplyVideoParams(type, _width, _height, _fps);
                        }
                        catch
                        {
                        }
                        try
                        {
                            session.Transform.SetInputType(0, type, 0);
                        }
                        catch
                        {
                            // 有些解码器的可用类型属性只读，直接按原样设置。
                            session.Transform.SetInputType(0, type, 0);
                        }
                        inputSet = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        inputError = ex;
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
        }
        if (!inputSet)
        {
            throw new InvalidOperationException($"无法设置 H.264 输入类型: {inputError?.Message}", inputError);
        }

        Exception? outputError = null;
        bool outputSet = false;
        using (var preferred = CreateNv12OutputType())
        {
            try
            {
                session.Transform.SetOutputType(0, preferred, 0);
                outputSet = true;
            }
            catch (Exception ex)
            {
                outputError = ex;
            }
        }
        if (!outputSet)
        {
            var available = session.GetAvailableOutputTypes();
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
                        try
                        {
                            ApplyVideoParams(type, _width, _height, _fps);
                        }
                        catch
                        {
                        }
                        try
                        {
                            session.Transform.SetOutputType(0, type, 0);
                        }
                        catch
                        {
                            // 有些解码器的可用类型属性只读，直接按原样设置。
                            session.Transform.SetOutputType(0, type, 0);
                        }
                        outputSet = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        outputError = ex;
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
        }
        if (!outputSet)
        {
            throw new InvalidOperationException($"无法设置 NV12 输出类型: {outputError?.Message}", outputError);
        }

        session.RefreshStreamInfo();
    }

    private IMFMediaType CreateH264InputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        try
        {
            type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            ApplyVideoParams(type, _width, _height, _fps);
            return type;
        }
        catch
        {
            type.Dispose();
            throw;
        }
    }

    private IMFMediaType CreateNv12OutputType()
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

    private void UpdateOutputStride()
    {
        try
        {
            using var current = _session!.Transform.GetOutputCurrentType(0);
            if (current.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out uint strideValue).Success)
            {
                _stride = unchecked((int)strideValue);
            }
        }
        catch
        {
            _stride = 0;
        }
    }

    public IReadOnlyList<DecodedVideoFrame> Decode(EncodedVideoFrame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(MftDecoderCore));
        }
        var session = _session!;
        var results = new List<DecodedVideoFrame>();
        DrainOutputs(session, frame, results);

        long timeHns = frame.PtsUs * 10;
        IMFSample? sample = null;
        try
        {
            sample = MftSampleHelper.CreateSampleFromBytes(frame.Payload, timeHns, _durationHns);
            session.WaitForNeedInput(ct, 100);
            session.ProcessInput(sample);
            session.ConsumeNeedInput();
        }
        finally
        {
            sample?.Dispose();
        }

        if (session.IsAsync)
        {
            session.WaitForHaveOutput(ct, _producedOutput ? 50 : 500);
        }
        DrainOutputs(session, frame, results);
        return results;
    }

    private void DrainOutputs(MftTransformSession session, EncodedVideoFrame inputFrame, List<DecodedVideoFrame> results)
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
                int size = Math.Max(session.OutputInfo.Size, _width * _height * 3 / 2 + 4096);
                size = Math.Min(size, 64 * 1024 * 1024);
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
                    if (!IsSubtype(type, VideoFormatGuids.NV12))
                    {
                        continue;
                    }
                    session.Transform.SetOutputType(0, type, 0);
                    session.RefreshStreamInfo();
                    UpdateOutputStride();
                    _log?.Invoke("[decoder] 输出类型已重新协商");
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
        throw new InvalidOperationException("解码器流格式变化后无法重新协商输出类型", lastError);
    }

    private DecodedVideoFrame ConvertOutputSample(MftTransformSession session, IMFSample sample, EncodedVideoFrame inputFrame)
    {
        int width = _width;
        int height = _height;
        byte[] nv12;

        if (_resources is not null && TryReadDxgiSurface(sample, out int dxgiWidth, out int dxgiHeight, out byte[] dxgiNv12))
        {
            width = dxgiWidth;
            height = dxgiHeight;
            nv12 = dxgiNv12;
            if (!_dxgiOutputObserved)
            {
                _dxgiOutputObserved = true;
                string kind = _mode == DecoderAccelerationMode.HardwareMft
                    ? "硬件解码 MFT"
                    : "D3D11 DXVA 硬件解码";
                _log?.Invoke($"[decoder] 输出样本为 DXGI 表面（{kind}生效）");
            }
        }
        else
        {
            byte[] raw = MftSampleHelper.ReadSampleBytes(sample);
            nv12 = PackNv12(raw, width, height, _stride);
            if (!_outputKindLogged)
            {
                _outputKindLogged = true;
                _log?.Invoke(_mode == DecoderAccelerationMode.D3D11Attached
                    ? "[decoder] 输出样本为系统内存：D3D11 路径未产生 DXGI 表面，按软件解码处理"
                    : "[decoder] 输出样本为系统内存");
            }
        }

        long ptsHns = 0;
        try
        {
            ptsHns = sample.SampleTime;
        }
        catch
        {
        }

        return new DecodedVideoFrame
        {
            Width = width,
            Height = height,
            Sequence = inputFrame.Sequence,
            PtsUs = ptsHns > 0 ? ptsHns / 10 : inputFrame.PtsUs,
            IsKeyFrame = inputFrame.IsKeyFrame,
            Nv12 = nv12,
            YStride = width,
            UvStride = width,
        };
    }

    private bool TryReadDxgiSurface(IMFSample sample, out int width, out int height, out byte[] nv12)
    {
        width = 0;
        height = 0;
        nv12 = Array.Empty<byte>();
        try
        {
            using var buffer = sample.GetBufferByIndex(0);
            using var dxgi = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
            if (dxgi is null)
            {
                return false;
            }
            IntPtr resourcePtr = dxgi.GetResource(MftConstants.IidTexture2D);
            if (resourcePtr == IntPtr.Zero)
            {
                return false;
            }
            if (!_dxgiTextureCache.TryGetValue(resourcePtr, out var texture))
            {
                texture = new ID3D11Texture2D(resourcePtr);
                _dxgiTextureCache[resourcePtr] = texture;
            }
            var td = texture.Description;
            int tw = (int)td.Width;
            int th = (int)td.Height;
            if (tw <= 0 || th <= 0)
            {
                return false;
            }
            if (_staging is null || _staging.Description.Width != (uint)tw || _staging.Description.Height != (uint)th)
            {
                _staging?.Dispose();
                _staging = _resources!.CreateStagingTexture(tw, th, Format.NV12, CpuAccessFlags.Read);
            }
            byte[] rawSurface = _resources!.ReadNv12Subresource(texture, dxgi.SubresourceIndex, _staging, tw, th);
            // 解码器输出纹理常按 16/32 对齐（如 1920x1088），裁剪回显示分辨率。
            int outWidth = Math.Min(_width, tw) & ~1;
            int outHeight = Math.Min(_height, th) & ~1;
            if (outWidth < 2 || outHeight < 2)
            {
                outWidth = tw & ~1;
                outHeight = th & ~1;
            }
            nv12 = CropNv12(rawSurface, tw, th, outWidth, outHeight);
            width = outWidth;
            height = outHeight;
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[decoder] 回读 DXGI 解码表面失败: {ex.Message}");
            return false;
        }
    }

    private static byte[] CropNv12(byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        if (sourceWidth == width && sourceHeight == height)
        {
            return source;
        }
        int ySize = width * height;
        var result = new byte[ySize + width * (height / 2)];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(source, y * sourceWidth, result, y * width, width);
        }
        int srcUvBase = sourceWidth * sourceHeight;
        int dstUvBase = ySize;
        for (int y = 0; y < height / 2; y++)
        {
            Buffer.BlockCopy(source, srcUvBase + y * sourceWidth, result, dstUvBase + y * width, width);
        }
        return result;
    }

    private static byte[] PackNv12(byte[] raw, int width, int height, int stride)
    {
        int absStride = stride != 0 ? Math.Abs(stride) : width;
        int yPlaneSize = absStride * height;
        int uvPlaneSize = absStride * (height / 2);
        if (absStride < width || raw.Length < yPlaneSize + uvPlaneSize)
        {
            // 部分解码器输出没有对齐行跨度，按紧凑布局处理。
            absStride = width;
            yPlaneSize = absStride * height;
            uvPlaneSize = absStride * (height / 2);
            if (raw.Length < yPlaneSize + uvPlaneSize)
            {
                throw new InvalidDataException($"解码输出 NV12 长度不足: {raw.Length} < {yPlaneSize + uvPlaneSize}");
            }
        }

        int ySize = width * height;
        var packed = new byte[ySize + width * (height / 2)];
        bool bottomUp = stride < 0;

        for (int y = 0; y < height; y++)
        {
            int srcRow = bottomUp ? height - 1 - y : y;
            Buffer.BlockCopy(raw, srcRow * absStride, packed, y * width, width);
        }
        int uvBase = absStride * height;
        int uvHeight = height / 2;
        for (int y = 0; y < uvHeight; y++)
        {
            int srcRow = bottomUp ? uvHeight - 1 - y : y;
            Buffer.BlockCopy(raw, uvBase + srcRow * absStride, packed, ySize + y * width, width);
        }
        return packed;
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
        foreach (var texture in _dxgiTextureCache.Values)
        {
            try { texture.Dispose(); } catch { }
        }
        _dxgiTextureCache.Clear();
        _staging?.Dispose();
        _staging = null;
        _resources?.Dispose();
        _resources = null;
    }
}
