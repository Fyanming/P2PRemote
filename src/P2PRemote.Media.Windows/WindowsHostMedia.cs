using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using P2PRemote.Session;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Media.Windows;

/// <summary>
/// Windows 被控端媒体工厂：DXGI 抓屏（GDI 回退）→ MFT H.264 硬编优先/软编回退 → 显示控制 → 剪贴板桥。
/// 输入注入本体由并行输入注入任务实现，这里返回 null（Host 将明确记录依赖并只统计输入事件）。
/// </summary>
public sealed class WindowsHostMediaFactory : IHostMediaFactory
{
    private readonly Action<string>? _log;
    private readonly bool _allowGdiFallback;

    public WindowsHostMediaFactory(Action<string>? log = null, bool allowGdiFallback = true)
    {
        _log = log;
        _allowGdiFallback = allowGdiFallback;
    }

    public IVideoCapture CreateCapture(VideoPipelineOptions pipeline, out string? fallbackReason)
    {
        var options = new DxgiCaptureOptions
        {
            OutputIndex = -1,
            RepeatLastFrameOnTimeout = true,
            AcquireTimeoutMs = 2,
            FrameRate = Math.Clamp(pipeline.FrameRate <= 0 ? 60 : pipeline.FrameRate, 1, 240),
        };
        return DesktopCaptureFactory.Create(out fallbackReason, options, allowGdiFallback: _allowGdiFallback);
    }

    public IVideoEncoder CreateEncoder(VideoPipelineOptions pipeline, IVideoCapture capture, Action<string>? log)
    {
        D3D11VideoResources? shared = capture is DxgiDesktopCapture dxgi ? dxgi.VideoResources : null;
        return new MftH264Encoder(pipeline, log, shared);
    }

    public IHostDisplayController? CreateDisplayController(IVideoCapture capture)
    {
        // 关联采集器：支持按显示器切换 DXGI 采集目标（GDI 回退时如实报不支持）。
        return new WindowsDisplayController(capture.Name, capture: capture);
    }

    public IHostClipboardBridge? CreateClipboardBridge()
    {
        return new WindowsClipboardBridge(_log);
    }

    public IInputInjector? CreateInputInjector()
    {
        // Win32 SendInput 注入器（仅交互式桌面会话可用；Session 0 自动拒绝并在状态/日志中说明原因）。
        return new SendInputInjector();
    }

    /// <summary>WASAPI loopback 采集源（48kHz/16bit，约 20ms/帧）；无默认输出设备时 IsAvailable=false。</summary>
    public P2PRemote.Session.Audio.IAudioCaptureSource? CreateAudioCaptureSource()
    {
        return new WasapiLoopbackCapture(frameDurationMs: 20, log: _log);
    }

    /// <summary>IAudioEndpointVolume 静音控制（主输出）。</summary>
    public P2PRemote.Session.Audio.IHostAudioControl? CreateAudioControl()
    {
        return new WindowsAudioEndpointControl();
    }

    /// <summary>低级键鼠钩子锁原语（看门狗由 Session 层 HostInputLockController 负责）。</summary>
    public P2PRemote.Session.Audio.IHostInputLockPrimitive? CreateInputLockPrimitive()
    {
        return new LowLevelInputHookLock();
    }

    /// <summary>隐私屏 hook 点（尽力而为：lock/monitor_off；完整隐私屏需 IddCx，规划中）。</summary>
    public P2PRemote.Session.Audio.IHostPrivacyScreen? CreatePrivacyScreen()
    {
        return new WindowsPrivacyScreen();
    }
}

/// <summary>
/// Windows 剪贴板桥：P/Invoke 访问本机剪贴板（文本 CF_UNICODETEXT / 图片 CF_DIB），
/// 图片经 WPF 编码为 PNG 走 ClipboardSession 协议；仅内存处理，不落盘、不记录内容。
/// </summary>
public sealed class WindowsClipboardBridge : IHostClipboardBridge
{
    private const uint CfDib = 8;
    private const uint CfUnicodeText = 13;
    private const uint CfDibV5 = 17;
    private const uint GmemMoveable = 0x0002;
    private const uint BiRgb = 0;
    private const uint BiBitfields = 3;
    private const int PollIntervalMs = 600;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private ClipboardSession? _session;
    private CancellationTokenSource? _attachCts;
    private Task? _pollTask;
    private string _lastHash = string.Empty;
    private bool _suppressLocalOnce;
    private int _disposed;

    public WindowsClipboardBridge(Action<string>? log = null)
    {
        _log = log;
    }

    public void Attach(ClipboardSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }
            DetachLocked();
            _session = session;
            session.ContentReceived += OnRemoteContent;
            _attachCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            CancellationToken token = _attachCts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(session, token), CancellationToken.None);
        }
        _log?.Invoke("[host][clipboard] 本机剪贴板桥接已启动（文本/PNG）");
    }

    public void Detach()
    {
        lock (_gate)
        {
            DetachLocked();
        }
    }

    private void DetachLocked()
    {
        if (_session is not null)
        {
            _session.ContentReceived -= OnRemoteContent;
            _session = null;
        }
        try
        {
            _attachCts?.Cancel();
        }
        catch
        {
        }
        _attachCts?.Dispose();
        _attachCts = null;
        _pollTask = null;
    }

    private async Task PollLoopAsync(ClipboardSession session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (session.Policy == ClipboardHostPolicy.Off)
            {
                continue;
            }
            try
            {
                ClipboardPayload? payload = TryReadLocalPayload();
                if (payload is null)
                {
                    continue;
                }
                string hash = Convert.ToHexString(SHA256.HashData(payload.Data));
                lock (_gate)
                {
                    if (_suppressLocalOnce)
                    {
                        _suppressLocalOnce = false;
                        _lastHash = hash;
                        continue;
                    }
                    if (hash == _lastHash)
                    {
                        continue;
                    }
                    _lastHash = hash;
                }
                ClipboardSendResult result = await session.SendAsync(payload, automatic: true, ct).ConfigureAwait(false);
                switch (result.Status)
                {
                    case ClipboardSendStatus.Sent:
                        _log?.Invoke("[host][clipboard] 本机剪贴板已同步到控制端");
                        break;
                    case ClipboardSendStatus.SkippedSensitive:
                        _log?.Invoke("[host][clipboard] 检测到敏感内容，已按默认策略跳过自动发送");
                        break;
                    case ClipboardSendStatus.Rejected:
                        _log?.Invoke($"[host][clipboard] 控制端未接受剪贴板同步: {result.Reason}");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionClosedException)
            {
                break;
            }
            catch
            {
                // 剪贴板被其它进程占用或格式不支持时跳过本轮，不记录内容。
            }
        }
    }

    private void OnRemoteContent(ClipboardPayload payload, string sourceDeviceId)
    {
        if (_disposed != 0)
        {
            return;
        }
        try
        {
            bool applied = ApplyToLocalClipboard(payload);
            if (applied)
            {
                lock (_gate)
                {
                    _suppressLocalOnce = true;
                }
                string kind = payload.Kind == ClipboardContentKind.Text ? "文本" : "图片";
                _log?.Invoke($"[host][clipboard] 已应用远端{kind}剪贴板（来源 {sourceDeviceId}）");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][clipboard] 应用远端剪贴板失败: {ex.Message}");
        }
    }

    // ===== 本机剪贴板读写 =====

    internal static ClipboardPayload? TryReadLocalPayload()
    {
        return WithClipboardOpen(() =>
        {
            bool sensitive = ReadSensitiveMarker();
            if (IsClipboardFormatAvailable(CfUnicodeText))
            {
                string? text = ReadUnicodeText();
                if (!string.IsNullOrEmpty(text))
                {
                    return ClipboardPayload.FromText(text, sensitive);
                }
            }
            if (IsClipboardFormatAvailable(CfDibV5) || IsClipboardFormatAvailable(CfDib))
            {
                byte[]? dib = ReadDib();
                if (dib is not null)
                {
                    byte[]? png = ConvertDibToPng(dib);
                    if (png is not null && ClipboardValidation.TryValidatePng(png, out _, out _, out _))
                    {
                        return ClipboardPayload.FromPng(png, sensitive);
                    }
                }
            }
            return null;
        });
    }

    internal static bool ApplyToLocalClipboard(ClipboardPayload payload)
    {
        if (payload.Kind == ClipboardContentKind.Text)
        {
            string text = Encoding.UTF8.GetString(payload.Data);
            return SetClipboardText(text);
        }
        if (payload.Kind == ClipboardContentKind.Png)
        {
            byte[]? dib = ConvertPngToDib(payload.Data);
            if (dib is null)
            {
                return false;
            }
            return SetClipboardBytes(CfDib, dib);
        }
        return false;
    }

    private static T? WithClipboardOpen<T>(Func<T?> action) where T : class
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(15);
                continue;
            }
            try
            {
                return action();
            }
            finally
            {
                CloseClipboard();
            }
        }
        return null;
    }

    private static bool WithClipboardOpen(Action action)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(15);
                continue;
            }
            try
            {
                action();
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        return false;
    }

    private static bool ReadSensitiveMarker()
    {
        try
        {
            uint exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
            if (exclude != 0 && IsClipboardFormatAvailable(exclude))
            {
                return true;
            }
            uint history = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
            if (history != 0 && IsClipboardFormatAvailable(history))
            {
                IntPtr handle = GetClipboardData(history);
                if (handle != IntPtr.Zero)
                {
                    IntPtr ptr = GlobalLock(handle);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            int value = Marshal.ReadInt32(ptr);
                            if (value == 0)
                            {
                                return true;
                            }
                        }
                        finally
                        {
                            GlobalUnlock(handle);
                        }
                    }
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static string? ReadUnicodeText()
    {
        IntPtr handle = GetClipboardData(CfUnicodeText);
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static byte[]? ReadDib()
    {
        uint format = IsClipboardFormatAvailable(CfDibV5) ? CfDibV5 : CfDib;
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        UIntPtr size = GlobalSize(handle);
        if (size == UIntPtr.Zero || size.ToUInt64() > 64UL * 1024 * 1024)
        {
            return null;
        }
        int length = (int)size.ToUInt64();
        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var buffer = new byte[length];
            Marshal.Copy(ptr, buffer, 0, length);
            return buffer;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static bool SetClipboardText(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
        return SetClipboardBytes(CfUnicodeText, bytes);
    }

    /// <summary>联调/测试钩子：写入本机文本剪贴板（由剪贴板桥轮询后经信道 3 同步到控制端）。</summary>
    public static bool TrySetLocalTextForTest(string text) => SetClipboardText(text);

    private static bool SetClipboardBytes(uint format, byte[] data)
    {
        return WithClipboardOpen(() =>
        {
            if (!EmptyClipboard())
            {
                return;
            }
            IntPtr global = GlobalAlloc(GmemMoveable, (UIntPtr)data.Length);
            if (global == IntPtr.Zero)
            {
                return;
            }
            IntPtr ptr = GlobalLock(global);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(global);
                return;
            }
            try
            {
                Marshal.Copy(data, 0, ptr, data.Length);
            }
            finally
            {
                GlobalUnlock(global);
            }
            if (SetClipboardData(format, global) == IntPtr.Zero)
            {
                GlobalFree(global);
            }
        });
    }

    // ===== DIB ↔ PNG 转换（仅内存） =====

    private static byte[]? ConvertDibToPng(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }
        int headerSize = BitConverter.ToInt32(dib, 0);
        int width = BitConverter.ToInt32(dib, 4);
        int heightRaw = BitConverter.ToInt32(dib, 8);
        int bitCount = BitConverter.ToInt16(dib, 14);
        uint compression = BitConverter.ToUInt32(dib, 16);
        if (headerSize < 40 || width <= 0 || heightRaw == 0 || width > 16384 || Math.Abs(heightRaw) > 16384)
        {
            return null;
        }
        if (bitCount != 32 && bitCount != 24)
        {
            return null;
        }
        if (compression != BiRgb && !(compression == BiBitfields && bitCount == 32))
        {
            return null;
        }
        bool topDown = heightRaw < 0;
        int height = Math.Abs(heightRaw);
        int pixelOffset = headerSize;
        if (compression == BiBitfields && headerSize == 40)
        {
            pixelOffset += 12;
        }
        int srcStride = ((width * bitCount + 31) / 32) * 4;
        if (pixelOffset + srcStride * height > dib.Length)
        {
            return null;
        }
        int dstStride = width * 4;
        var bgra = new byte[dstStride * height];
        for (int y = 0; y < height; y++)
        {
            int srcRow = pixelOffset + (topDown ? y : height - 1 - y) * srcStride;
            int dstRow = y * dstStride;
            for (int x = 0; x < width; x++)
            {
                if (bitCount == 32)
                {
                    int s = srcRow + x * 4;
                    bgra[dstRow + x * 4] = dib[s];
                    bgra[dstRow + x * 4 + 1] = dib[s + 1];
                    bgra[dstRow + x * 4 + 2] = dib[s + 2];
                    bgra[dstRow + x * 4 + 3] = 255;
                }
                else
                {
                    int s = srcRow + x * 3;
                    bgra[dstRow + x * 4] = dib[s];
                    bgra[dstRow + x * 4 + 1] = dib[s + 1];
                    bgra[dstRow + x * 4 + 2] = dib[s + 2];
                    bgra[dstRow + x * 4 + 3] = 255;
                }
            }
        }
        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, dstStride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[]? ConvertPngToDib(byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            BitmapDecoder decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource source = decoder.Frames[0];
            if (source.Format != PixelFormats.Bgra32)
            {
                source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            }
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return null;
            }
            int stride = width * 4;
            var pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);
            int pixelOffset = 40;
            var dib = new byte[pixelOffset + stride * height];
            BitConverter.GetBytes(40).CopyTo(dib, 0);
            BitConverter.GetBytes(width).CopyTo(dib, 4);
            BitConverter.GetBytes(height).CopyTo(dib, 8); // 正数 = bottom-up
            BitConverter.GetBytes((short)1).CopyTo(dib, 12);
            BitConverter.GetBytes((short)32).CopyTo(dib, 14);
            BitConverter.GetBytes(BiRgb).CopyTo(dib, 16);
            BitConverter.GetBytes(stride * height).CopyTo(dib, 20);
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * stride;
                int dstRow = pixelOffset + (height - 1 - y) * stride;
                Buffer.BlockCopy(pixels, srcRow, dib, dstRow, stride);
                for (int x = 0; x < width; x++)
                {
                    dib[dstRow + x * 4 + 3] = 255;
                }
            }
            return dib;
        }
        catch
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        Detach();
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
