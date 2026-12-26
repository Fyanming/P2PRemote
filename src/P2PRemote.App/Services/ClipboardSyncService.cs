using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P2PRemote.Session.Clipboard;

namespace P2PRemote.App.Services;

/// <summary>
/// WPF 剪贴板桥接：轮询本机剪贴板（文本/PNG）经 ClipboardSession 发送，并将远端剪贴板应用到本机。
/// 敏感内容标记从 Windows 剪贴板格式读取，自动发送由 ClipboardSession 按策略跳过；不落盘、不记录内容。
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    private readonly ClipboardSession _session;
    private readonly Action<string>? _status;
    private readonly DispatcherTimer _timer;
    private string _lastHash = string.Empty;
    private bool _ignoreCurrentOnce;
    private bool _polling;
    private bool _applying;
    private bool _started;
    private bool _disposed;

    public ClipboardSyncService(ClipboardSession session, Action<string>? status = null)
    {
        _session = session;
        _status = status;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(600),
        };
        _timer.Tick += async (_, _) => await PollLocalAsync().ConfigureAwait(true);
    }

    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }
        _started = true;
        _session.ContentReceived += OnRemoteContent;
        _timer.Start();
    }

    public void Stop()
    {
        if (!_started)
        {
            return;
        }
        _started = false;
        _timer.Stop();
        _session.ContentReceived -= OnRemoteContent;
    }

    private async Task PollLocalAsync()
    {
        if (_disposed || _polling || _applying || _session.Policy == ClipboardHostPolicy.Off)
        {
            return;
        }
        _polling = true;
        try
        {
            ClipboardPayload? payload = TryReadLocal();
            if (payload is null)
            {
                return;
            }
            string hash = Convert.ToHexString(SHA256.HashData(payload.Data));
            if (_ignoreCurrentOnce)
            {
                _ignoreCurrentOnce = false;
                _lastHash = hash;
                return;
            }
            if (hash == _lastHash)
            {
                return;
            }
            _lastHash = hash;
            ClipboardSendResult result = await _session.SendAsync(payload, automatic: true).ConfigureAwait(true);
            switch (result.Status)
            {
                case ClipboardSendStatus.Sent:
                    _status?.Invoke("剪贴板已同步到远端");
                    break;
                case ClipboardSendStatus.SkippedSensitive:
                    _status?.Invoke("检测到敏感剪贴板内容，已按默认策略跳过自动发送");
                    break;
                case ClipboardSendStatus.Invalid:
                    _status?.Invoke("剪贴板内容超出大小或格式限制，未同步");
                    break;
                case ClipboardSendStatus.Rejected:
                    _status?.Invoke("远端未接受本次剪贴板同步");
                    break;
            }
        }
        catch
        {
        }
        finally
        {
            _polling = false;
        }
    }

    private static ClipboardPayload? TryReadLocal()
    {
        try
        {
            IDataObject? data = Clipboard.GetDataObject();
            bool sensitiveMarker = false;
            if (data is not null)
            {
                if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing"))
                {
                    sensitiveMarker = true;
                }
                if (data.GetDataPresent("CanIncludeInClipboardHistory"))
                {
                    object? value = data.GetData("CanIncludeInClipboardHistory");
                    if (value is int i && i == 0)
                    {
                        sensitiveMarker = true;
                    }
                    else if (value is byte[] bytes && bytes.Length > 0 && bytes[0] == 0)
                    {
                        sensitiveMarker = true;
                    }
                }
            }
            if (Clipboard.ContainsImage())
            {
                BitmapSource? image = Clipboard.GetImage();
                if (image is null)
                {
                    return null;
                }
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                byte[] png = ms.ToArray();
                if (png.Length == 0 || png.Length > ClipboardLimits.MaxPngBytes)
                {
                    return null;
                }
                return ClipboardPayload.FromPng(png, sensitiveMarker);
            }
            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (string.IsNullOrEmpty(text))
                {
                    return null;
                }
                return ClipboardPayload.FromText(text, sensitiveMarker);
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private void OnRemoteContent(ClipboardPayload payload, string sourceDeviceId)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => ApplyRemote(payload)));
    }

    private void ApplyRemote(ClipboardPayload payload)
    {
        if (_disposed || _applying)
        {
            return;
        }
        _applying = true;
        try
        {
            if (payload.Kind == ClipboardContentKind.Text)
            {
                Clipboard.SetText(Encoding.UTF8.GetString(payload.Data));
                _status?.Invoke("已应用远端文本剪贴板");
            }
            else if (payload.Kind == ClipboardContentKind.Png)
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = new MemoryStream(payload.Data);
                bitmap.EndInit();
                bitmap.Freeze();
                Clipboard.SetImage(bitmap);
                _status?.Invoke("已应用远端图片剪贴板");
            }
            _ignoreCurrentOnce = true;
        }
        catch
        {
        }
        finally
        {
            _applying = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        Stop();
        _disposed = true;
    }
}
