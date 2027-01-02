using System.Runtime.InteropServices;
using P2PRemote.Session.Audio;

namespace P2PRemote.Media.Windows;

/// <summary>
/// WASAPI 渲染播放器（控制端）：从 <see cref="JitterBuffer"/> 取 PCM s16 帧（48k/立体声），
/// 转 float32 混音格式写入共享渲染端点；欠载时写静音（丢帧容忍）。待实机验证。
/// </summary>
public sealed class WasapiAudioPlayer : IAsyncDisposable
{
    private readonly JitterBuffer _buffer;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();

    private IAudioClient? _audioClient;
    private IAudioRenderClient? _renderClient;
    private int _mixRate;
    private int _mixChannels;
    private bool _mixFloat;
    private Task? _playTask;
    private bool _playing;

    public WasapiAudioPlayer(JitterBuffer buffer, Action<string>? log = null)
    {
        _buffer = buffer;
        _log = log;
    }

    public bool IsPlaying => _playing;

    /// <summary>打开设备并启动播放循环；失败抛异常（UI 层提示）。</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_playing)
            {
                return;
            }
            IAudioClient client = WasapiInterop.ActivateDefaultEndpoint<IAudioClient>(WasapiInterop.IID_IAudioClient);
            (WaveFormatEx mix, IntPtr mixPtr) = WasapiInterop.GetMixFormatInfo(client);
            _mixRate = mix.SamplesPerSec;
            _mixChannels = Math.Max(1, (int)mix.Channels);
            _mixFloat = mix.BitsPerSample == 32; // 共享引擎标准混音为 float32；PCM16 混音（罕见）走 s16 路径
            long bufferDuration = 200 * WasapiInterop.HnsReferenceTimeUnit / 1000;
            try
            {
                // 直接把 GetMixFormat 返回的原生格式（WAVEFORMATEXTENSIBLE）原样传回 Initialize。
                // 之前重建 18 字节裸 WAVEFORMATEX：EXTENSIBLE 混音（尤其 >2 声道设备）会 E_INVALIDARG
                // （"Value does not fall within the expected range"），导致播放设备启动失败。
                WasapiInterop.ThrowIfFailed(
                    client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, 0, bufferDuration, 0, mixPtr, IntPtr.Zero),
                    "初始化渲染");
            }
            finally
            {
                WasapiInterop.FreeFormat(mixPtr);
            }
            Guid renderIid = WasapiInterop.IID_IAudioRenderClient;
            WasapiInterop.ThrowIfFailed(client.GetService(ref renderIid, out object service), "获取 IAudioRenderClient");
            _renderClient = (IAudioRenderClient)service;
            WasapiInterop.ThrowIfFailed(client.Start(), "启动渲染");
            _audioClient = client;
            _playing = true;
            _playTask = Task.Run(() => PlayLoopAsync(_disposeCts.Token), CancellationToken.None);
            _log?.Invoke("[client][audio] 本机播放已启动（WASAPI 渲染）");
        }
        await Task.Yield();
    }

    private async Task PlayLoopAsync(CancellationToken ct)
    {
        int sourceFrameSamples = 48000 * 20 / 1000; // 20ms @48k
        while (!ct.IsCancellationRequested)
        {
            IAudioClient? client = _audioClient;
            IAudioRenderClient? render = _renderClient;
            if (client is null || render is null)
            {
                break;
            }
            try
            {
                WasapiInterop.ThrowIfFailed(client.GetCurrentPadding(out uint padding), "GetCurrentPadding");
                // 目标缓冲约 60ms
                int targetFrames = (int)(_mixRate * 60 / 1000);
                int writeFrames = targetFrames - (int)padding;
                if (writeFrames <= 0)
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    continue;
                }
                int written = 0;
                // 按源帧逐块写入（重采样到混音率）
                while (written < writeFrames && !ct.IsCancellationRequested)
                {
                    AudioChunk? chunk = _buffer.Pop();
                    int srcFrames = sourceFrameSamples;
                    byte[]? pcm = null;
                    if (chunk is not null && chunk.Channels >= 1)
                    {
                        srcFrames = chunk.SampleFrames;
                        pcm = chunk.Data;
                    }
                    if (pcm is null && written > 0 && written >= writeFrames / 2)
                    {
                        break; // 已写入一半以上且缓冲欠载，等下一轮
                    }
                    written += WriteResampled(render, pcm, srcFrames, writeFrames - written);
                }
                await Task.Delay(4, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[client][audio] 播放循环异常: {ex.Message}");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>把 PCM s16（48k/立体声）重采样写入渲染缓冲；pcm 为 null 时写静音。返回实际写入的混音帧数。</summary>
    private int WriteResampled(IAudioRenderClient render, byte[]? pcm, int srcFrames, int maxFrames)
    {
        int mixFrames = Math.Min(maxFrames, (int)((long)srcFrames * _mixRate / 48000) + 1);
        WasapiInterop.ThrowIfFailed(render.GetBuffer((uint)mixFrames, out IntPtr bufferPtr), "GetBuffer");
        try
        {
            unsafe
            {
                int dstSamples = mixFrames * _mixChannels;
                if (_mixFloat)
                {
                    float* dst = (float*)bufferPtr;
                    for (int i = 0; i < dstSamples; i++)
                    {
                        dst[i] = 0f;
                    }
                    if (pcm is not null && pcm.Length >= srcFrames * 2 * 2)
                    {
                        double step = 48000.0 / _mixRate;
                        for (int f = 0; f < mixFrames; f++)
                        {
                            int srcIndex = (int)(f * step);
                            if (srcIndex >= srcFrames)
                            {
                                break;
                            }
                            for (int ch = 0; ch < _mixChannels && ch < 2; ch++)
                            {
                                int offset = (srcIndex * 2 + ch) * 2;
                                short v = (short)(pcm[offset] | (pcm[offset + 1] << 8));
                                dst[f * _mixChannels + ch] = v / (float)short.MaxValue;
                            }
                        }
                    }
                }
                else
                {
                    short* dst = (short*)bufferPtr;
                    for (int i = 0; i < dstSamples; i++)
                    {
                        dst[i] = 0;
                    }
                    if (pcm is not null && pcm.Length >= srcFrames * 2 * 2)
                    {
                        double step = 48000.0 / _mixRate;
                        for (int f = 0; f < mixFrames; f++)
                        {
                            int srcIndex = (int)(f * step);
                            if (srcIndex >= srcFrames)
                            {
                                break;
                            }
                            for (int ch = 0; ch < _mixChannels && ch < 2; ch++)
                            {
                                int offset = (srcIndex * 2 + ch) * 2;
                                dst[f * _mixChannels + ch] = (short)(pcm[offset] | (pcm[offset + 1] << 8));
                            }
                        }
                    }
                }
            }
            // 缓冲不满时仍需 ReleaseBuffer 全量（已填静音）
            WasapiInterop.ThrowIfFailed(render.ReleaseBuffer((uint)mixFrames, 0), "ReleaseBuffer");
            return mixFrames;
        }
        catch
        {
            try
            {
                _ = render.ReleaseBuffer(0, 0);
            }
            catch
            {
            }
            throw;
        }
    }

    public async ValueTask StopAsync()
    {
        lock (_gate)
        {
            _playing = false;
        }
        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }
        if (_playTask is not null)
        {
            try
            {
                await _playTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
            _playTask = null;
        }
        lock (_gate)
        {
            if (_audioClient is not null)
            {
                try
                {
                    _audioClient.Stop();
                }
                catch
                {
                }
                _audioClient = null;
            }
            _renderClient = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
        _buffer.Clear();
    }
}
