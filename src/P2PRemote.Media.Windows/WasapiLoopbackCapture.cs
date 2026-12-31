using System.Diagnostics;
using System.Runtime.InteropServices;
using P2PRemote.Session.Audio;

namespace P2PRemote.Media.Windows;

/// <summary>
/// WASAPI loopback 音频采集源（被控端）：采集默认输出设备的系统声音，
/// 任意混音格式（float32/EXTENSIBLE）转为 48kHz/16bit PCM，按约 20ms 分帧输出。
/// 线性重采样：混音率 ≠ 48k 时做最近邻插值（音频质量足够远控场景）。
/// 待实机验证：Linux 交叉构建仅编译，未在 Windows 上运行。
/// </summary>
public sealed class WasapiLoopbackCapture : IAudioCaptureSource
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;

    private readonly int _frameDurationMs;
    private readonly Action<string>? _log;
    private readonly object _gate = new();

    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private int _sourceRate;
    private int _sourceChannels;
    private double _resamplePos;
    private float[]? _prevFrame;   // 上一源帧样本（插值用）
    private float[]? _nextFrame;   // 下一源帧样本
    private bool _hasNext;
    private bool _started;
    private string? _unavailableReason;

    public WasapiLoopbackCapture(int frameDurationMs = 20, Action<string>? log = null)
    {
        _frameDurationMs = Math.Clamp(frameDurationMs, 5, 100);
        _log = log;
    }

    public string Name => "WASAPI Loopback（系统声音 48kHz/16bit）";

    public bool IsAvailable
    {
        get
        {
            if (_unavailableReason is not null)
            {
                return false;
            }
            try
            {
                EnsureClientCreated();
                return true;
            }
            catch (Exception ex)
            {
                _unavailableReason = $"WASAPI 不可用: {ex.Message}";
                return false;
            }
        }
    }

    public string? UnavailableReason => _unavailableReason;

    private void EnsureClientCreated()
    {
        if (_audioClient is not null)
        {
            return;
        }
        IAudioClient client = WasapiInterop.ActivateDefaultEndpoint<IAudioClient>(WasapiInterop.IID_IAudioClient);
        (WaveFormatEx mix, IntPtr mixPtr) = WasapiInterop.GetMixFormatInfo(client);
        WasapiInterop.FreeFormat(mixPtr);
        _sourceRate = mix.SamplesPerSec;
        _sourceChannels = Math.Max(1, Math.Min(2, (int)mix.Channels));
        _log?.Invoke($"[host][audio] WASAPI 混音格式: {mix.SamplesPerSec}Hz/{mix.Channels}ch/{mix.BitsPerSample}bit → 目标 {TargetSampleRate}Hz/{TargetChannels}ch/s16");
        _audioClient = client;
    }

    public Task StartAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_started)
            {
                return Task.CompletedTask;
            }
            EnsureClientCreated();
            IAudioClient client = _audioClient!;
            // loopback 在 render 端点：SHARED + LOOPBACK，缓冲 100ms；轮询模式（loopback 不支持事件回调）
            int flags = WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK;
            long bufferDuration = 100 * WasapiInterop.HnsReferenceTimeUnit / 1000;
            var format = WaveFormatEx.Float32(_sourceRate, _sourceChannels);
            IntPtr fmtPtr = WasapiInterop.AllocFormat(format);
            try
            {
                WasapiInterop.ThrowIfFailed(
                    client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, flags, bufferDuration, 0, fmtPtr, IntPtr.Zero),
                    "初始化 loopback 采集");
            }
            finally
            {
                WasapiInterop.FreeFormat(fmtPtr);
            }
            Guid captureIid = WasapiInterop.IID_IAudioCaptureClient;
            WasapiInterop.ThrowIfFailed(client.GetService(ref captureIid, out object service), "获取 IAudioCaptureClient");
            _captureClient = (IAudioCaptureClient)service;
            WasapiInterop.ThrowIfFailed(client.Start(), "启动采集");
            _resamplePos = 0;
            _prevFrame = null;
            _nextFrame = null;
            _hasNext = false;
            _started = true;
        }
        return Task.CompletedTask;
    }

    public async Task<AudioChunk?> ReadAsync(CancellationToken ct)
    {
        // 输出帧大小：20ms @48k stereo = 960 采样帧/3840 字节
        int samplesPerFrame = TargetSampleRate * _frameDurationMs / 1000;
        var outBuffer = new byte[samplesPerFrame * TargetChannels * 2];
        int filled = 0;
        var sw = Stopwatch.StartNew();
        while (filled < samplesPerFrame)
        {
            ct.ThrowIfCancellationRequested();
            IAudioCaptureClient? capture = _captureClient;
            if (capture is null || !_started)
            {
                return null;
            }
            WasapiInterop.ThrowIfFailed(capture.GetNextPacketSize(out uint packetFrames), "GetNextPacketSize");
            if (packetFrames == 0)
            {
                if (filled > 0 && sw.ElapsedMilliseconds > 2 * _frameDurationMs)
                {
                    break; // 已有部分数据且等待超时，先出帧
                }
                await Task.Delay(2, ct).ConfigureAwait(false);
                continue;
            }
            WasapiInterop.ThrowIfFailed(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "GetBuffer");
            try
            {
                unsafe
                {
                    int sampleCount = (int)frames * _sourceChannels;
                    if (data != IntPtr.Zero && sampleCount > 0)
                    {
                        ReadOnlySpan<float> src = new(data.ToPointer(), sampleCount);
                        filled = AppendResampled(src, (int)frames, outBuffer, filled, samplesPerFrame);
                    }
                }
            }
            finally
            {
                WasapiInterop.ThrowIfFailed(capture.ReleaseBuffer(frames), "ReleaseBuffer");
            }
            WasapiInterop.ThrowIfFailed(capture.GetNextPacketSize(out uint remaining), "GetNextPacketSize(2)");
            if (remaining > 0)
            {
                continue; // 继续吞掉本包数据
            }
        }
        if (filled == 0)
        {
            // 无数据（静音期）：输出一帧全零保持节奏
        }
        return new AudioChunk(TargetSampleRate, TargetChannels, samplesPerFrame, outBuffer);
    }

    /// <summary>float32 源样本 → 线性插值重采样到 48k → s16 写入 outBuffer；返回新的填充采样帧数。</summary>
    private int AppendResampled(ReadOnlySpan<float> src, int srcFrames, byte[] outBuffer, int filled, int samplesPerFrame)
    {
        int srcCh = _sourceChannels;
        double ratio = (double)TargetSampleRate / _sourceRate;
        int i = 0;
        while (filled < samplesPerFrame && i < srcFrames)
        {
            // 提供前后两个源帧供插值
            while (!_hasNext)
            {
                if (i >= srcFrames)
                {
                    return filled;
                }
                _prevFrame = _nextFrame;
                _nextFrame = ReadSourceFrame(src, i++, srcCh);
                if (_prevFrame is not null)
                {
                    _hasNext = true;
                }
            }
            double frac = _resamplePos;
            var prev = _prevFrame!;
            var next = _nextFrame!;
            for (int ch = 0; ch < TargetChannels; ch++)
            {
                float s = ch < srcCh ? prev[ch] + (next[ch] - prev[ch]) * (float)frac : (prev[srcCh - 1] + next[srcCh - 1]) * 0.5f;
                s = Math.Clamp(s, -1f, 1f);
                short v = (short)Math.Round(s * short.MaxValue);
                int offset = (filled * TargetChannels + ch) * 2;
                outBuffer[offset] = (byte)(v & 0xFF);
                outBuffer[offset + 1] = (byte)((v >> 8) & 0xFF);
            }
            filled++;
            _resamplePos += ratio;
            while (_resamplePos >= 1.0)
            {
                _resamplePos -= 1.0;
                _prevFrame = _nextFrame;
                _nextFrame = i < srcFrames ? ReadSourceFrame(src, i++, srcCh) : null;
                _hasNext = _nextFrame is not null && _prevFrame is not null;
            }
        }
        return filled;
    }

    private static float[] ReadSourceFrame(ReadOnlySpan<float> src, int frameIndex, int channels)
    {
        var frame = new float[channels];
        int baseIndex = frameIndex * channels;
        for (int ch = 0; ch < channels; ch++)
        {
            frame[ch] = src[baseIndex + ch];
        }
        return frame;
    }

    public ValueTask StopAsync()
    {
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
            }
            _started = false;
            _captureClient = null;
            _audioClient = null;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => StopAsync();
}
