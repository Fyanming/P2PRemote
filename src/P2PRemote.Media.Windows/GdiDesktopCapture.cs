using System.Runtime.InteropServices;
using P2PRemote.Video;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace P2PRemote.Media.Windows;

internal static class GdiNative
{
    public const uint SrcCopy = 0x00CC0020;
    public const uint CaptureBlt = 0x40000000;
    public const int DibRgbColors = 0;
    public const uint BiRgb = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfo
    {
        public BitmapInfoHeader BmiHeader;
        public uint Colors;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern int GetDIBits(IntPtr hdc, IntPtr bitmap, uint startScan, uint lines, byte[] bits, ref BitmapInfo bmi, uint usage);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);
}

internal static class GdiScreenSnapshot
{
    public static byte[]? TryCaptureBgra(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }
        IntPtr screenDc = NativeDisplay.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }
        IntPtr memDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            memDc = GdiNative.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return null;
            }
            bitmap = GdiNative.CreateCompatibleBitmap(screenDc, width, height);
            if (bitmap == IntPtr.Zero)
            {
                return null;
            }
            oldObj = GdiNative.SelectObject(memDc, bitmap);
            if (!GdiNative.BitBlt(memDc, 0, 0, width, height, screenDc, 0, 0, GdiNative.SrcCopy | GdiNative.CaptureBlt))
            {
                return null;
            }
            // MSDN：调用 GetDIBits 时 bitmap 不得处于选入 DC 状态，先恢复原对象再读取像素。
            GdiNative.SelectObject(memDc, oldObj);
            oldObj = IntPtr.Zero;
            var bmi = new GdiNative.BitmapInfo
            {
                BmiHeader = new GdiNative.BitmapInfoHeader
                {
                    BiSize = (uint)Marshal.SizeOf<GdiNative.BitmapInfoHeader>(),
                    BiWidth = width,
                    BiHeight = -height,
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = GdiNative.BiRgb,
                },
            };
            var buffer = new byte[width * height * 4];
            int lines = GdiNative.GetDIBits(memDc, bitmap, 0, (uint)height, buffer, ref bmi, GdiNative.DibRgbColors);
            return lines == height ? buffer : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                GdiNative.SelectObject(memDc, oldObj);
            }
            if (bitmap != IntPtr.Zero)
            {
                GdiNative.DeleteObject(bitmap);
            }
            if (memDc != IntPtr.Zero)
            {
                GdiNative.DeleteDC(memDc);
            }
            NativeDisplay.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}

/// <summary>
/// GDI 桌面抓屏回退（无 DXGI 输出时的可验证替代）：GetDC(NULL)+BitBlt 桌面 → 上传 D3D11 BGRA 纹理，
/// 与 DXGI 抓屏共用同一编码/VideoProcessor 管线。要求存在交互式桌面；无桌面时构造失败并给出明确错误。
/// </summary>
public sealed class GdiDesktopCapture : IVideoCapture
{
    private D3D11VideoResources _resources;
    private ID3D11Texture2D _bgraTexture;
    private ID3D11Texture2D _staging;
    private int _rawWidth;
    private int _rawHeight;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private byte[]? _lastBgra;
    private uint _sequence;
    private int _disposed;

    public GdiDesktopCapture()
    {
        if (System.Diagnostics.Process.GetCurrentProcess().SessionId == 0)
        {
            throw new InvalidOperationException("GDI 抓屏禁止在 Session 0 使用（无交互桌面）");
        }
        DpiAwareness.EnsurePerMonitorAware();
        int width = NativeDisplay.GetSystemMetrics(NativeDisplay.SmCxScreen);
        int height = NativeDisplay.GetSystemMetrics(NativeDisplay.SmCyScreen);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"GDI 抓屏不可用：当前会话无可用桌面分辨率（{width}x{height}），可能处于无交互桌面会话或无显示器");
        }
        _rawWidth = width;
        _rawHeight = height;
        _resources = new D3D11VideoResources();
        _bgraTexture = _resources.CreateBgraTexture(width, height);
        _staging = _resources.CreateStagingTexture(width, height, Vortice.DXGI.Format.B8G8R8A8_UNorm, CpuAccessFlags.Write);
        Name = $"GDI Desktop Capture (BitBlt {width}x{height}, DXGI 不可用回退)";
    }

    public string Name { get; private set; }
    public VideoFormat Format => new(_rawWidth & ~1, _rawHeight & ~1, 60);
    public D3D11VideoResources VideoResources => _resources;

    public ValueTask<RawVideoFrame?> CaptureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(GdiDesktopCapture));
        }
        int screenWidth = NativeDisplay.GetSystemMetrics(NativeDisplay.SmCxScreen);
        int screenHeight = NativeDisplay.GetSystemMetrics(NativeDisplay.SmCyScreen);
        if (screenWidth > 0 && screenHeight > 0 && (screenWidth != _rawWidth || screenHeight != _rawHeight))
        {
            Resize(screenWidth, screenHeight);
        }
        byte[] pixels = CaptureBgra();
        _lastBgra = pixels;
        var mapped = _resources.Context.Map(_staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowPitch = (int)mapped.RowPitch;
            int rowBytes = _rawWidth * 4;
            for (int y = 0; y < _rawHeight; y++)
            {
                Marshal.Copy(pixels, y * rowBytes, mapped.DataPointer + (nint)(y * rowPitch), rowBytes);
            }
        }
        finally
        {
            _resources.Context.Unmap(_staging, 0);
        }
        _resources.Context.CopyResource(_bgraTexture, _staging);
        return ValueTask.FromResult<RawVideoFrame?>(new RawVideoFrame
        {
            Width = Format.Width,
            Height = Format.Height,
            Sequence = _sequence++,
            PtsUs = (long)(_clock.ElapsedTicks * (1_000_000.0 / System.Diagnostics.Stopwatch.Frequency)),
            NativeSurface = _bgraTexture,
        });
    }

    /// <summary>诊断用：返回最近一次 GDI 抓取的 BGRA 像素。</summary>
    public byte[] ReadCurrentBgra()
    {
        return _lastBgra is null ? throw new InvalidOperationException("尚未抓取到帧") : _lastBgra.ToArray();
    }

    private byte[] CaptureBgra()
    {
        byte[]? buffer = GdiScreenSnapshot.TryCaptureBgra(_rawWidth, _rawHeight);
        return buffer ?? throw new InvalidOperationException("GDI 桌面抓屏失败（BitBlt/GetDIBits 返回空）");
    }

    private void Resize(int width, int height)
    {
        _rawWidth = width;
        _rawHeight = height;
        try { _staging.Dispose(); } catch { }
        try { _bgraTexture.Dispose(); } catch { }
        try { _resources.Dispose(); } catch { }
        _resources = new D3D11VideoResources();
        _bgraTexture = _resources.CreateBgraTexture(width, height);
        _staging = _resources.CreateStagingTexture(width, height, Vortice.DXGI.Format.B8G8R8A8_UNorm, CpuAccessFlags.Write);
        Name = $"GDI Desktop Capture (BitBlt {width}x{height}, DXGI 不可用回退)";
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        _staging.Dispose();
        _bgraTexture.Dispose();
        _resources.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>抓屏源工厂：优先 DXGI Desktop Duplication，失败回退 GDI 桌面抓屏（可验证替代）。</summary>
public static class DesktopCaptureFactory
{
    public static IVideoCapture Create(out string? fallbackReason, DxgiCaptureOptions? options = null, bool allowGdiFallback = true)
    {
        try
        {
            fallbackReason = null;
            return new DxgiDesktopCapture(options);
        }
        catch (Exception dxgiError) when (allowGdiFallback)
        {
            try
            {
                var gdi = new GdiDesktopCapture();
                fallbackReason = dxgiError.Message;
                return gdi;
            }
            catch (Exception gdiError)
            {
                throw new InvalidOperationException(
                    $"DXGI 抓屏不可用（{dxgiError.Message}），GDI 回退也失败（{gdiError.Message}）",
                    dxgiError);
            }
        }
    }
}
