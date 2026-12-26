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
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private D3D11VideoResources? _resources;
    private IDXGIOutputDuplication? _duplication;
    private IDXGIOutput1? _output1;
    private ID3D11Texture2D? _bgraTexture;
    private int _adapterIndex = -1;
    private int _width;
    private int _height;
    private uint _sequence;
    private long _lastPresentTime;
    private bool _hasLastFrame;
    private int _disposed;

    public DxgiDesktopCapture(DxgiCaptureOptions? options = null)
    {
        DpiAwareness.EnsurePerMonitorAware();
        _options = options ?? new DxgiCaptureOptions();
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
                if (_options.RepeatLastFrameOnTimeout && _hasLastFrame && _bgraTexture is not null)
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
                return ValueTask.FromResult<RawVideoFrame?>(null);
            }

            if (result.Code == DxgiErrorAccessLost)
            {
                ResetDuplication();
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

    private void EnsureDuplication()
    {
        var outputs = DxgiOutputEnumerator.EnumerateAll();
        if (outputs.Count == 0)
        {
            throw new InvalidOperationException("未找到任何 DXGI 输出（当前可能处于无交互桌面会话或未连接显示器，Desktop Duplication 不可用）");
        }

        DxgiOutputInfo? chosen;
        if (_options.OutputIndex >= 0 && _options.OutputIndex < outputs.Count)
        {
            chosen = outputs[_options.OutputIndex];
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
            _bgraTexture?.Dispose();
            _bgraTexture = _resources.CreateBgraTexture(rawWidth, rawHeight);
            _hasLastFrame = false;
            Name = $"DXGI Desktop Duplication {chosen.AdapterName} / {chosen.DeviceName} ({desc.Left},{desc.Top} {evenWidth}x{evenHeight})";
        }
        finally
        {
            output?.Dispose();
        }
    }

    private void ResetDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
        _output1?.Dispose();
        _output1 = null;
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
        _resources?.Dispose();
        _resources = null;
        return ValueTask.CompletedTask;
    }
}
