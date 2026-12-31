namespace P2PRemote.Session.Audio;

/// <summary>
/// 控制端简单抖动缓冲：按到达顺序缓存 PCM 帧，播放侧按帧取出。
/// 目标缓冲深度默认 3 帧（60ms @20ms/帧）：低于目标时产出 null（播放静音），
/// 超过上限丢弃最旧帧（丢帧容忍，不重排序——ARQ 已保证有序）。
/// </summary>
public sealed class JitterBuffer
{
    private readonly object _gate = new();
    private readonly Queue<AudioChunk> _queue = new();
    private readonly int _targetFrames;
    private readonly int _maxFrames;
    private long _pushed;
    private long _popped;
    private long _dropped;
    private long _underruns;
    private int _sampleRate;
    private int _channels;

    public JitterBuffer(int targetFrames = 3, int maxFrames = 16)
    {
        _targetFrames = Math.Max(1, targetFrames);
        _maxFrames = Math.Max(_targetFrames, maxFrames);
    }

    /// <summary>缓冲内当前帧数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public long PushedFrames => Interlocked.Read(ref _pushed);
    public long PoppedFrames => Interlocked.Read(ref _popped);
    public long DroppedFrames => Interlocked.Read(ref _dropped);
    public long UnderrunCount => Interlocked.Read(ref _underruns);
    public int SampleRate
    {
        get { lock (_gate) { return _sampleRate; } }
    }
    public int Channels
    {
        get { lock (_gate) { return _channels; } }
    }

    /// <summary>入队一帧；超过上限时丢弃最旧帧并计数。</summary>
    public void Push(AudioChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        lock (_gate)
        {
            _sampleRate = chunk.SampleRateHz;
            _channels = chunk.Channels;
            while (_queue.Count >= _maxFrames)
            {
                _queue.Dequeue();
                _dropped++;
            }
            _queue.Enqueue(chunk);
            _pushed++;
        }
    }

    /// <summary>
    /// 取出一帧用于播放；缓冲深度未达目标（防抖启动期）或为空时返回 null，由播放侧写静音。
    /// </summary>
    public AudioChunk? Pop()
    {
        lock (_gate)
        {
            if (_queue.Count == 0 || _queue.Count < _targetFrames)
            {
                _underruns++;
                return null;
            }
            AudioChunk chunk = _queue.Dequeue();
            _popped++;
            return chunk;
        }
    }

    /// <summary>清空缓冲（会话切换/停止时调用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _queue.Clear();
        }
    }
}
