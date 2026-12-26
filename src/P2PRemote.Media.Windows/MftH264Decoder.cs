using P2PRemote.Video;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace P2PRemote.Media.Windows;

/// <summary>
/// H.264 解码器：优先硬件解码 MFT（附带 D3D11 Device Manager，输出 DXGI 表面回读为 NV12），
/// 初始化或运行时失败自动回退软件 H.264 解码 MFT（NV12 系统内存）。
/// 踩坑规避：专用线程阻塞 GetEvent、事件计数缓存、ProcessOutput 对提供样本的 MFT 传 pSample=NULL、
/// 发送解码器 PROVIDES_SAMPLES 消息常量 0x1000（不是 0x1）。
/// </summary>
public sealed class MftH264Decoder : IVideoDecoder
{
    private readonly bool _preferHardware;
    private readonly Action<string>? _log;
    private readonly D3D11VideoResources? _sharedResources;
    private MftDecoderCore? _core;
    private bool _hardwareFailed;
    private string? _fallbackReason;
    private int _disposed;

    public MftH264Decoder(bool preferHardware, Action<string>? log = null, D3D11VideoResources? sharedResources = null)
    {
        _preferHardware = preferHardware;
        _log = log;
        _sharedResources = sharedResources;
    }

    public string Name => _core?.Name ?? (_preferHardware ? "MFT H.264 Decoder (pending)" : "MFT H.264 Decoder [SW]");
    public bool IsHardware => _core?.IsHardware ?? false;
    public string? FallbackReason => _fallbackReason;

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
                    _core = new MftDecoderCore(frame, hardware: true, _log, _sharedResources);
                }
                catch (Exception ex)
                {
                    _hardwareFailed = true;
                    _fallbackReason = $"硬件解码器不可用: {ex.Message}";
                    _log?.Invoke("[decoder] " + _fallbackReason + "，自动回退软件解码");
                }
            }
            _core ??= new MftDecoderCore(frame, hardware: false, _log, null);
        }

        try
        {
            return ValueTask.FromResult(_core.Decode(frame, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && _core.IsHardware && !_hardwareFailed)
        {
            _hardwareFailed = true;
            _fallbackReason = $"硬件解码运行失败: {ex.Message}";
            _log?.Invoke("[decoder] " + _fallbackReason + "，运行时回退软件解码");
            _core.Dispose();
            _core = new MftDecoderCore(frame, hardware: false, _log, null);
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

internal sealed class MftDecoderCore : IDisposable
{
    private readonly Action<string>? _log;
    private readonly bool _hardware;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _durationHns;
    private readonly D3D11VideoResources? _sharedResources;
    private bool _ownsResources;

    private D3D11VideoResources? _resources;
    private MftTransformSession? _session;
    private ID3D11Texture2D? _staging;
    private int _stride;
    private bool _producedOutput;
    private bool _loggedOutputPath;
    private string _name = "uninitialized";
    private int _disposed;

    public bool IsHardware => _hardware;
    public string Name => _name;

    public MftDecoderCore(EncodedVideoFrame firstFrame, bool hardware, Action<string>? log, D3D11VideoResources? sharedResources = null)
    {
        _log = log;
        _hardware = hardware;
        _sharedResources = sharedResources;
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
        if (_hardware)
        {
            _resources = _sharedResources ?? new D3D11VideoResources();
            _ownsResources = _sharedResources is null;
            if (_resources.DeviceManager is null)
            {
                throw new InvalidOperationException("无法创建 DXGI Device Manager，硬件解码不可用");
            }
        }

        Guid h264 = VideoFormatGuids.H264;
        Guid nv12 = VideoFormatGuids.NV12;
        Exception? lastError;

        if (_hardware)
        {
            // 1) 优先独立的硬件解码 MFT（如 Intel QSV / 厂商 HW 解码器）。
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagHardware, h264, nv12, excludeHardware: false, requireD3D11Aware: false);
            // 2) Windows 标准硬件解码路径：Microsoft H264 Video Decoder MFT 不以 MFT_ENUM_FLAG_HARDWARE 注册，
            //    但具备 MF_SA_D3D11_AWARE=1，附带 DXGI Device Manager 后走 D3D11VA 硬件解码。
            if (_session is null)
            {
                lastError = TryEnumerateAndActivate(0, h264, nv12, excludeHardware: true, requireD3D11Aware: true)
                            ?? lastError;
            }
        }
        else
        {
            lastError = TryEnumerateAndActivate(MftEnumerator.EnumFlagSyncMft, h264, nv12, excludeHardware: true, requireD3D11Aware: false)
                        ?? TryEnumerateAndActivate(MftEnumerator.EnumFlagSortAndFilter, h264, nv12, excludeHardware: true, requireD3D11Aware: false)
                        ?? TryEnumerateAndActivate(0, h264, nv12, excludeHardware: true, requireD3D11Aware: false);
        }

        if (_session is null)
        {
            throw new InvalidOperationException($"未找到可用的 H.264 {(_hardware ? "硬件" : "软件")}解码器 MFT: {lastError?.Message ?? "无候选"}");
        }

        _name = _session.Name;
        _log?.Invoke($"[decoder] 使用 MFT: {_name} (hardware={_hardware}, async={_session.IsAsync}, providesSamples={_session.ProvidesSamples})");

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

    private static bool IsD3D11Aware(IMFTransform transform)
    {
        try
        {
            return transform.Attributes.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint value).Success && value != 0;
        }
        catch
        {
            return false;
        }
    }

    private Exception? TryEnumerateAndActivate(uint flags, Guid inputSubtype, Guid outputSubtype, bool excludeHardware, bool requireD3D11Aware)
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

                if (requireD3D11Aware && !IsD3D11Aware(session.Transform))
                {
                    session.Dispose();
                    continue;
                }

                if (_hardware)
                {
                    // 踩坑/文档要求：SET_D3D_MANAGER 必须在设置输入/输出类型之前发送。
                    session.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_resources!.DeviceManager!.NativePointer);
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
        // MF_MT_FRAME_SIZE：高 32 位为宽度，低 32 位为高度（此前顺序写反会导致编解码尺寸转置）。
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

        if (_hardware && TryReadDxgiSurface(sample, out int dxgiWidth, out int dxgiHeight, out byte[] dxgiNv12))
        {
            width = dxgiWidth;
            height = dxgiHeight;
            nv12 = dxgiNv12;
            if (!_loggedOutputPath)
            {
                _loggedOutputPath = true;
                _log?.Invoke($"[decoder] 解码输出路径: D3D11 表面回读 ({width}x{height})");
            }
        }
        else
        {
            byte[] raw = MftSampleHelper.ReadSampleBytes(sample);
            nv12 = PackNv12(raw, width, height, _stride);
            if (!_loggedOutputPath)
            {
                _loggedOutputPath = true;
                _log?.Invoke($"[decoder] 解码输出路径: 系统内存 NV12 回读 ({width}x{height})");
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
            using var texture = new ID3D11Texture2D(resourcePtr);
            var tdesc = texture.Description;
            int tw = (int)tdesc.Width;
            int th = (int)tdesc.Height;
            if (!_loggedOutputPath)
            {
                _log?.Invoke($"[decoder] DXGI 表面: desc={tw}x{th} fmt={tdesc.Format} array={tdesc.ArraySize} mips={tdesc.MipLevels} subresource={dxgi.SubresourceIndex} expected={_width}x{_height}");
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
        _staging?.Dispose();
        _staging = null;
        if (_ownsResources)
        {
            _resources?.Dispose();
        }
        _resources = null;
    }
}
