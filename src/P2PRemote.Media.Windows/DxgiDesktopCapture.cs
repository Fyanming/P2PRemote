using System.Diagnostics;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using P2PRemote.Video;

namespace P2PRemote.Media.Windows;

public sealed class DxgiCaptureOptions
{
    public int OutputIndex { get; init; }
    public int AcquireTimeoutMs { get; init; } = 16;
    /// <summary>桌面无变化超时后重复输出上一帧（用于本机回环验证/静态桌面保活）。</summary>
    public bool RepeatLastFrameOnTimeout { get; init; }
    public int FrameRate { get; init; } = 60;
}

/// <summary>
/// M2 抓屏：DXGI Desktop Duplication（IDXGIOutputDuplication）。
/// 每帧从桌面复制到自有 BGRA 纹理，调用方在下一次 CaptureAsync 之前使用该纹理。
/// 处理 ACCESS_LOST（锁屏/分辨率切换/全屏切换）自动重建 duplication。
/// </summary>
public sealed class DxgiDesktopCapture : IVideoCapture
{
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);

    private readonly DxgiCaptureOptions _options;
    private readonly D3D11VideoResources _resources;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private IDXGIOutputDuplication? _duplication;
    private IDXGIOutput1? _output1;
    private ID3D11Texture2D? _bgraTexture;
    private int _width;
    private int _height;
    private uint _sequence;
    private long _lastPresentTime;
    private bool _hasLastFrame;
    private int _disposed;

    public DxgiDesktopCapture(DxgiCaptureOptions? options = null)
    {
        _options = options ?? new DxgiCaptureOptions();
        _resources = new D3D11VideoResources();
        EnsureDuplication();
    }

    public string Name { get; private set; } = "DXGI Desktop Duplication";

    public VideoFormat Format => new(_width, _height, _options.FrameRate);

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
                _resources.Context.CopyResource(_bgraTexture!, desktopTexture);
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

    private long NowUs() => (long)(_clock.ElapsedTicks * (1_000_000.0 / Stopwatch.Frequency));

    private void EnsureDuplication()
    {
        using var dxgiDevice = _resources.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        IDXGIOutput? output = null;
        try
        {
            var enumResult = adapter.EnumOutputs((uint)_options.OutputIndex, out output);
            if (enumResult.Failure || output is null)
            {
                throw new InvalidOperationException($"未找到输出显示器 #{_options.OutputIndex}（HRESULT 0x{enumResult.Code:X8}）");
            }

            var desc = output.Description.DesktopCoordinates;
            int width = desc.Right - desc.Left;
            int height = desc.Bottom - desc.Top;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException($"显示器分辨率无效: {width}x{height}");
            }

            // 抓屏纹理保持桌面原始尺寸（CopyResource 要求尺寸一致）；
            // 对外报告宽高裁剪到偶数以满足 4:2:0 编码要求，转换时只取左上偶数区域。
            int rawWidth = width;
            int rawHeight = height;
            int evenWidth = width & ~1;
            int evenHeight = height & ~1;

            _output1 = output.QueryInterface<IDXGIOutput1>();
            _duplication = _output1.DuplicateOutput(_resources.Device);
            _width = evenWidth;
            _height = evenHeight;
            _bgraTexture?.Dispose();
            _bgraTexture = _resources.CreateBgraTexture(rawWidth, rawHeight);
            _hasLastFrame = false;
            Name = $"DXGI Desktop Duplication [{desc.Left},{desc.Top} {width}x{height}] {desc}";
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
        _resources.Dispose();
        return ValueTask.CompletedTask;
    }
}
