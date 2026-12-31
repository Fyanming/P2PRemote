using P2PRemote.Transport;

using System.Diagnostics;

namespace P2PRemote.Session.Audio;

public sealed class AudioHostOptions
{
    /// <summary>分帧时长（毫秒）；Windows 端按此切片 PCM（默认 20ms → 48kHz 立体声 3840 字节/帧）。</summary>
    public int FrameDurationMs { get; init; } = 20;

    /// <summary>音量级元数据（0x12）发送间隔（毫秒）。</summary>
    public int VolumeMetaIntervalMs { get; init; } = 500;
}

public sealed record AudioHostStats
{
    public long FramesSent { get; init; }
    public long BytesSent { get; init; }
    public long Errors { get; init; }
    public bool Running { get; init; }
}

/// <summary>
/// 被控端音频发送会话（mux 信道 6）：从 <see cref="IAudioCaptureSource"/> 读取约 20ms PCM 帧，
/// 经 AudioWire 0x10 帧发送到控制端；启动/停止时发送 0x11 状态帧；周期性发送 0x12 音量级元数据。
/// 采集异常只结束发送循环并通知（0x11 error），不影响会话其它信道。
/// </summary>
public sealed class AudioHostSession : IAsyncDisposable
{
    private readonly AudioChannel _channel;
    private readonly IAudioCaptureSource _source;
    private readonly AudioHostOptions _options;
    private readonly Action<string>? _log;
    private long _framesSent;
    private long _bytesSent;
    private long _errors;
    private volatile bool _running;
    private volatile bool _stopped;

    public AudioHostSession(
        ArqConnection connection,
        IAudioCaptureSource source,
        AudioHostOptions? options = null,
        Action<string>? log = null)
        : this(new AudioChannel(connection), source, options, log)
    {
    }

    public AudioHostSession(AudioChannel channel, IAudioCaptureSource source, AudioHostOptions? options = null, Action<string>? log = null)
    {
        _channel = channel;
        _source = source;
        _options = options ?? new AudioHostOptions();
        _log = log;
    }

    public bool Running => _running;

    public AudioHostStats Stats => new()
    {
        FramesSent = Interlocked.Read(ref _framesSent),
        BytesSent = Interlocked.Read(ref _bytesSent),
        Errors = Interlocked.Read(ref _errors),
        Running = _running,
    };

    /// <summary>发送 0x11 started 状态帧并启动采集；失败（不可用/启动异常）发送 0x11 error 并返回 false。</summary>
    public async Task<bool> StartAsync(CancellationToken ct)
    {
        if (_running)
        {
            return true;
        }
        if (!_source.IsAvailable)
        {
            _log?.Invoke($"[host][audio] 采集不可用: {_source.UnavailableReason ?? "未知原因"}");
            await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Error, _source.UnavailableReason ?? "采集不可用"), ct).ConfigureAwait(false);
            return false;
        }
        try
        {
            await _source.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][audio] 启动采集失败: {ex.Message}");
            await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Error, $"启动采集失败: {ex.Message}"), ct).ConfigureAwait(false);
            return false;
        }
        _running = true;
        _stopped = false;
        await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Started), ct).ConfigureAwait(false);
        _log?.Invoke($"[host][audio] 采集开始: {_source.Name} 分帧={_options.FrameDurationMs}ms");
        return true;
    }

    /// <summary>
    /// 采集发送循环（<see cref="StartAsync"/> 成功后调用）：读取 PCM 帧 → 0x10 发送；
    /// 周期性发送 0x12 音量级元数据；退出时发送 0x11 stopped 并停止采集。
    /// </summary>
    public async Task SendLoopAsync(CancellationToken ct)
    {
        if (!_running)
        {
            throw new InvalidOperationException("音频会话尚未启动");
        }
        int volumeInterval = Math.Max(1, _options.VolumeMetaIntervalMs);
        int frameMs = Math.Max(5, _options.FrameDurationMs);
        var volumeTimer = Stopwatch.StartNew();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                AudioChunk? chunk = await _source.ReadAsync(ct).ConfigureAwait(false);
                if (chunk is null)
                {
                    break;
                }
                byte[] frame = AudioWire.EncodePcm(chunk.SampleRateHz, chunk.Channels, chunk.SampleFrames, chunk.Data);
                await _channel.SendAsync(frame, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _framesSent);
                Interlocked.Add(ref _bytesSent, frame.Length);
                // 音量级元数据：取最近一帧峰值电平，静音状态未知（255）
                if (volumeTimer.ElapsedMilliseconds >= volumeInterval)
                {
                    volumeTimer.Restart();
                    await _channel.SendAsync(AudioWire.EncodeVolumeMeta(null, PeakLevelPercent(chunk)), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _errors);
            _log?.Invoke($"[host][audio] 采集发送异常: {ex.Message}");
            await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Error, ex.Message), ct).ConfigureAwait(false);
        }
        finally
        {
            _running = false;
            if (!_stopped)
            {
                _stopped = true;
                await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Stopped), ct).ConfigureAwait(false);
            }
            try
            {
                await _source.StopAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            _log?.Invoke($"[host][audio] 采集结束: 帧={Interlocked.Read(ref _framesSent)} 字节={Interlocked.Read(ref _bytesSent)} 错误={Interlocked.Read(ref _errors)}（分帧 {frameMs}ms）");
        }
    }

    /// <summary>主动停止（发送 0x11 stopped、停止采集源）；发送循环随之退出（ReadAsync 返回 null）。</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        _stopped = true;
        await TrySendAsync(AudioWire.EncodeCaptureState(AudioCaptureState.Stopped), ct).ConfigureAwait(false);
        try
        {
            await _source.StopAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static int PeakLevelPercent(AudioChunk chunk)
    {
        ReadOnlySpan<byte> data = chunk.Data;
        short max = 0;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            short sample = (short)(data[i] | (data[i + 1] << 8));
            short magnitude = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (magnitude > max)
            {
                max = magnitude;
            }
        }
        return (int)Math.Round(max * 100.0 / short.MaxValue);
    }

    private async Task TrySendAsync(byte[] frame, CancellationToken ct)
    {
        try
        {
            await _channel.SendAsync(frame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ConnectionClosedException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host][audio] 发送状态帧失败: {ex.Message}");
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            _source.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        return ValueTask.CompletedTask;
    }
}
