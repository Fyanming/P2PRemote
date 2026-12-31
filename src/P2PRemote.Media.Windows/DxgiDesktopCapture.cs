using System.Diagnostics;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using P2PRemote.Video;

namespace P2PRemote.Media.Windows;

public sealed class DxgiCaptureOptions
{
    /// <summary>全局输出序号（按 适配器→输出 顺序）；-1 表示自动选择主显示器输出。</summary>
    public int OutputIndex { get; init; } = -1;
    public int AcquireTimeoutMs { get; init; } = 16;
    /// <summary>桌面无变化超时后重复输出上一帧（用于本机回环验证/静态桌面保活）。</summary>
    public bool RepeatLastFrameOnTimeout { get; init; }
    public int FrameRate { get; init; } = 60;
}

/// <summary>
/// M2 抓屏：DXGI Desktop Duplication（IDXGIOutputDuplication）。
/// 会枚举所有 DXGI 适配器的输出并选中有桌面输出的适配器创建设备（虚拟显示器/多显卡环境必需）；
/// 每帧复制到自有 BGRA 纹理，调用方在下一次 CaptureAsync 之前使用该纹理。
/// 处理 ACCESS_LOST（锁屏/分辨率切换/全屏切换）自动重建 duplication。
/// </summary>
public sealed class DxgiDesktopCapture : IVideoCapture
{
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);

    private readonly DxgiCaptureOptions _options;
    private readonly object _switchGate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _effectiveOutputIndex;
    private D3D11VideoResources? _resources;
    private IDXGIOutputDuplication? _duplication;
    private IDXGIOutput1? _output1;
    private ID3D11Texture2D? _bgraTexture;
    private ID3D11Texture2D? _gdiUploadStaging;
    private int _gdiUploadWidth;
    private int _gdiUploadHeight;
    private int _adapterIndex = -1;
    private int _width;
    private int _height;
    private uint _sequence;
    private long _lastPresentTime;
    private bool _hasLastFrame;
    private int _disposed;

    /// <summary>ACCESS_LOST 后成功重建 duplication 的次数（显示器关闭/分辨率切换后捕获不中断的诊断依据）。</summary>
    public int RebuildCount { get; private set; }

    /// <summary>当前 duplication 绑定的全局输出序号（-1 = 自动选择主显示器）。</summary>
    public int CurrentOutputIndex => _effectiveOutputIndex;

    /// <summary>AcquireNextFrame/ReleaseFrame 收到 DXGI_ERROR_ACCESS_LOST，上层据此重建编码器并清关键帧状态。</summary>
    public event Action? DuplicationLost;

    public DxgiDesktopCapture(DxgiCaptureOptions? options = null)
    {
        DpiAwareness.EnsurePerMonitorAware();
        _options = options ?? new DxgiCaptureOptions();
        _effectiveOutputIndex = _options.OutputIndex;
        try
        {
            EnsureDuplication();
        }
        catch
        {
            ResetDuplication();
            _bgraTexture?.Dispose();
            _bgraTexture = null;
            _resources?.Dispose();
            _resources = null;
            throw;
        }
    }

    public string Name { get; private set; } = "DXGI Desktop Duplication";

    public VideoFormat Format => new(_width, _height, _options.FrameRate);

    /// <summary>抓屏使用的 D3D11 资源；编码器必须复用同一设备，才能对抓屏纹理做 VideoProcessor 转换。</summary>
    public D3D11VideoResources VideoResources => _resources ?? throw new InvalidOperationException("抓屏尚未初始化");

    public ValueTask<RawVideoFrame?> CaptureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(DxgiDesktopCapture));
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_duplication is null)
            {
                EnsureDuplication();
            }

            var result = _duplication!.AcquireNextFrame((uint)Math.Max(1, _options.AcquireTimeoutMs), out OutduplFrameInfo frameInfo, out IDXGIResource? desktopResource);

            if (result.Code == DxgiErrorWaitTimeout)
            {
                if (_options.RepeatLastFrameOnTimeout)
                {
                    // 静态桌面/刚切换分辨率/显示器关闭后可能没有新的桌面更新：
                    // 已有上一帧则重复上一帧；还没有任何帧时用 GDI 抓取当前桌面作为初始帧，保证远端有可用画面。
                    if (!_hasLastFrame)
                    {
                        TryFillInitialFrameViaGdi();
                    }
                    if (_hasLastFrame && _bgraTexture is not null)
                    {
                        return ValueTask.FromResult<RawVideoFrame?>(new RawVideoFrame
                        {
                            Width = _width,
                            Height = _height,
                            Sequence = _sequence++,
                            PtsUs = NowUs(),
                            NativeSurface = _bgraTexture,
                        });
                    }
                }
                return ValueTask.FromResult<RawVideoFrame?>(null);
            }

            if (result.Code == DxgiErrorAccessLost)
            {
                ResetDuplication();
                try
                {
                    DuplicationLost?.Invoke();
                }
                catch
                {
                }
                continue;
            }

            if (result.Failure)
            {
                throw new InvalidOperationException($"AcquireNextFrame 失败: 0x{result.Code:X8}");
            }

            try
            {
                if (desktopResource is null)
                {
                    continue;
                }
                using var desktopTexture = desktopResource.QueryInterface<ID3D11Texture2D>();
                _resources!.Context.CopyResource(_bgraTexture!, desktopTexture);
                _lastPresentTime = frameInfo.LastPresentTime;
                _hasLastFrame = true;
                return ValueTask.FromResult<RawVideoFrame?>(new RawVideoFrame
                {
                    Width = _width,
                    Height = _height,
                    Sequence = _sequence++,
                    PtsUs = NowUs(),
                    NativeSurface = _bgraTexture,
                });
            }
            finally
            {
                desktopResource?.Dispose();
                var release = _duplication?.ReleaseFrame();
                if (release is { Failure: true } && release.Value.Code == DxgiErrorAccessLost)
                {
                    ResetDuplication();
                    try
                    {
                        DuplicationLost?.Invoke();
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    /// <summary>诊断用：回读最近一次抓取的 BGRA 帧为紧凑字节（每行 width*4）。</summary>
    public byte[] ReadCurrentBgra()
    {
        if (_bgraTexture is null || _resources is null)
        {
            throw new InvalidOperationException("尚未抓取到帧");
        }
        int width = (int)_bgraTexture.Description.Width;
        int height = (int)_bgraTexture.Description.Height;
        using var staging = _resources.CreateStagingTexture(width, height, Vortice.DXGI.Format.B8G8R8A8_UNorm, CpuAccessFlags.Read);
        _resources.Context.CopyResource(staging, _bgraTexture);
        var mapped = _resources.Context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowBytes = width * 4;
            var data = new byte[rowBytes * height];
            int rowPitch = (int)mapped.RowPitch;
            for (int y = 0; y < height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(mapped.DataPointer + (nint)(y * rowPitch), data, y * rowBytes, rowBytes);
            }
            return data;
        }
        finally
        {
            _resources.Context.Unmap(staging, 0);
        }
    }

    private long NowUs() => (long)(_clock.ElapsedTicks * (1_000_000.0 / Stopwatch.Frequency));

    private void TryFillInitialFrameViaGdi()
    {
        if (_bgraTexture is null || _resources is null)
        {
            return;
        }
        try
        {
            int rawWidth = (int)_bgraTexture.Description.Width;
            int rawHeight = (int)_bgraTexture.Description.Height;
            byte[]? pixels = GdiScreenSnapshot.TryCaptureBgra(rawWidth, rawHeight);
            if (pixels is null)
            {
                return;
            }
            if (_gdiUploadStaging is null || _gdiUploadWidth != rawWidth || _gdiUploadHeight != rawHeight)
            {
                _gdiUploadStaging?.Dispose();
                _gdiUploadStaging = _resources.CreateStagingTexture(rawWidth, rawHeight, Vortice.DXGI.Format.B8G8R8A8_UNorm, CpuAccessFlags.Write);
                _gdiUploadWidth = rawWidth;
                _gdiUploadHeight = rawHeight;
            }
            var mapped = _resources.Context.Map(_gdiUploadStaging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int rowPitch = (int)mapped.RowPitch;
                int rowBytes = rawWidth * 4;
                for (int y = 0; y < rawHeight; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(pixels, y * rowBytes, mapped.DataPointer + (nint)(y * rowPitch), rowBytes);
                }
            }
            finally
            {
                _resources.Context.Unmap(_gdiUploadStaging, 0);
            }
            _resources.Context.CopyResource(_bgraTexture, _gdiUploadStaging);
            _hasLastFrame = true;
        }
        catch
        {
        }
    }

    private void EnsureDuplication()
    {
        var outputs = DxgiOutputEnumerator.EnumerateAll();
        if (outputs.Count == 0)
        {
            throw new InvalidOperationException("未找到任何 DXGI 输出（当前可能处于无交互桌面会话或未连接显示器，Desktop Duplication 不可用）");
        }

        DxgiOutputInfo? chosen;
        if (_effectiveOutputIndex >= 0 && _effectiveOutputIndex < outputs.Count)
        {
            chosen = outputs[_effectiveOutputIndex];
        }
        else
        {
            chosen = outputs.FirstOrDefault(o => o.IsPrimaryCandidate)
                     ?? outputs.FirstOrDefault(o => o.AttachedToDesktop)
                     ?? outputs[0];
        }
        if (chosen is null)
        {
            throw new InvalidOperationException("没有可用的 DXGI 输出");
        }

        if (_resources is null || _adapterIndex != chosen.AdapterIndex)
        {
            ResetDuplication();
            _resources?.Dispose();
            _resources = null;

            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIAdapter? adapter = null;
            var adapterResult = factory.EnumAdapters((uint)chosen.AdapterIndex, out adapter);
            if (adapterResult.Failure || adapter is null)
            {
                throw new InvalidOperationException($"无法打开 DXGI 适配器 #{chosen.AdapterIndex}: 0x{adapterResult.Code:X8}");
            }
            try
            {
                _resources = new D3D11VideoResources(adapter);
            }
            finally
            {
                adapter.Dispose();
            }
            _adapterIndex = chosen.AdapterIndex;
        }

        using var dxgiDevice = _resources.Device.QueryInterface<IDXGIDevice>();
        using var deviceAdapter = dxgiDevice.GetAdapter();
        IDXGIOutput? output = null;
        try
        {
            var enumResult = deviceAdapter.EnumOutputs((uint)chosen.OutputIndex, out output);
            if (enumResult.Failure || output is null)
            {
                throw new InvalidOperationException($"未找到输出显示器 #{chosen.AdapterIndex}:{chosen.OutputIndex}（HRESULT 0x{enumResult.Code:X8}）");
            }

            var desc = output.Description.DesktopCoordinates;
            int rawWidth = desc.Right - desc.Left;
            int rawHeight = desc.Bottom - desc.Top;
            if (rawWidth <= 0 || rawHeight <= 0)
            {
                throw new InvalidOperationException($"显示器分辨率无效: {rawWidth}x{rawHeight}");
            }

            // 抓屏纹理保持桌面原始尺寸（CopyResource 要求尺寸一致）；
            // 对外报告宽高裁剪到偶数以满足 4:2:0 编码要求，转换时只取左上偶数区域。
            int evenWidth = rawWidth & ~1;
            int evenHeight = rawHeight & ~1;

            _output1 = output.QueryInterface<IDXGIOutput1>();
            _duplication = _output1.DuplicateOutput(_resources.Device);
            _width = evenWidth;
            _height = evenHeight;
            // 显示器关闭/ACCESS_LOST 重建时，若分辨率未变则保留上一帧纹理，供重复上一帧/画面保持使用。
            if (_bgraTexture is null ||
                _bgraTexture.Description.Width != (uint)rawWidth ||
                _bgraTexture.Description.Height != (uint)rawHeight)
            {
                _bgraTexture?.Dispose();
                _bgraTexture = _resources.CreateBgraTexture(rawWidth, rawHeight);
                _gdiUploadStaging?.Dispose();
                _gdiUploadStaging = null;
                _hasLastFrame = false;
            }
            RebuildCount++;
            Name = $"DXGI Desktop Duplication {chosen.AdapterName} / {chosen.DeviceName} ({desc.Left},{desc.Top} {evenWidth}x{evenHeight})";
        }
        finally
        {
            output?.Dispose();
        }
    }

    /// <summary>桌面切换/重建时强制清空上一帧，防止跨锁屏/UAC/桌面世代重放旧画面。</summary>
    public void ResetForDesktopSwitch()
    {
        ResetDuplication();
    }

    /// <summary>
    /// 切换采集目标输出（全局适配器→输出序号；-1 恢复自动选择主显示器）。
    /// 释放当前 duplication 后按新输出重建；新输出尺寸变化由上层按帧宽高重建编码器。
    /// </summary>
    /// <returns>切换是否成功（校验当前 duplication 归属输出）。</returns>
    public bool SwitchOutput(int outputIndex)
    {
        if (_disposed != 0)
        {
            return false;
        }
        lock (_switchGate)
        {
            _effectiveOutputIndex = outputIndex;
            try
            {
                ResetDuplication();
                EnsureDuplication();
                return _duplication is not null;
            }
            catch (Exception ex)
            {
                // 新输出不可用时回退到自动选择，保证采集链路尽量不中断。
                try
                {
                    _effectiveOutputIndex = -1;
                    EnsureDuplication();
                }
                catch
                {
                }
                SwitchFailure = ex.Message;
                return false;
            }
        }
    }

    /// <summary>最近一次 SwitchOutput 失败原因（诊断用）。</summary>
    public string? SwitchFailure { get; private set; }

    private void ResetDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
        _output1?.Dispose();
        _output1 = null;
        // ACCESS_LOST/重建后不得重复旧帧：必须等待当前世代抓到新帧（或由当前输入桌面 GDI 初始帧兜底）。
        _hasLastFrame = false;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        ResetDuplication();
        _bgraTexture?.Dispose();
        _bgraTexture = null;
        _gdiUploadStaging?.Dispose();
        _gdiUploadStaging = null;
        _resources?.Dispose();
        _resources = null;
        return ValueTask.CompletedTask;
    }
}
