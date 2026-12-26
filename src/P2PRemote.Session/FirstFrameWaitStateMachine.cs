namespace P2PRemote.Session;

/// <summary>远控首帧等待状态机的状态。</summary>
public enum FirstFrameWaitState
{
    Idle,
    Connecting,
    WaitingFirstFrame,
    /// <summary>已等待 ≥30s（低带宽中继下大关键帧/降档重试需要更久），超时面板显示中；底层连接继续运行，不取消任何任务。</summary>
    TimedOut,
    /// <summary>首帧已 Present，覆盖层 240ms 淡出中。</summary>
    Fading,
    Streaming,
    Failed,
    Cancelled,
}

public sealed record FirstFrameWaitOptions(TimeSpan SlowThreshold, TimeSpan TimeoutThreshold)
{
    /// <summary>8s 锁存慢网提示（批量/低带宽中继首帧可能较长，不中断，仅提示并允许重试关键帧）。</summary>
    public const double DefaultSlowSeconds = 8;
    /// <summary>BLK-03：实测 ~100 kbps 下 200KB 关键帧约 16.3s；默认超时阈值提高到 30s，避免低带宽首帧被误判。</summary>
    public const double DefaultTimeoutSeconds = 30;
    public static FirstFrameWaitOptions Default { get; } = new(TimeSpan.FromSeconds(DefaultSlowSeconds), TimeSpan.FromSeconds(DefaultTimeoutSeconds));
}

public sealed record FirstFrameWaitSnapshot(
    FirstFrameWaitState State,
    ConnectionStage Stage,
    ConnectionPath CandidatePath,
    ConnectionPath? ConfirmedPath,
    string Detail,
    TimeSpan Elapsed,
    bool IsSlow,
    bool TimeoutAcknowledged,
    string? ErrorTitle,
    string? ErrorMessage,
    string? ErrorHint)
{
    public static FirstFrameWaitSnapshot Idle { get; } = new(
        FirstFrameWaitState.Idle,
        ConnectionStage.Preparing,
        ConnectionPath.Unknown,
        null,
        string.Empty,
        TimeSpan.Zero,
        false,
        false,
        null,
        null,
        null);
}

/// <summary>
/// 纯首帧等待状态机：Connecting → WaitingFirstFrame → (Fading) → Streaming，含 TimedOut / Failed / Cancelled。
/// 无 I/O、无定时器、无线程依赖；时间由调用方传入（生产用 Stopwatch 单调时钟，测试用假时钟）。
/// 8s 慢网提示锁存；30s 超时不中断底层连接；ContinueWaiting 仅撤超时；首帧重试请求更新详情；每次尝试一个新实例。
/// </summary>
public sealed class FirstFrameWaitStateMachine
{
    private readonly FirstFrameWaitOptions _options;
    private FirstFrameWaitState _state = FirstFrameWaitState.Idle;
    private ConnectionStage _stage = ConnectionStage.Preparing;
    private ConnectionPath _candidatePath = ConnectionPath.Unknown;
    private ConnectionPath? _confirmedPath;
    private string _detail = string.Empty;
    private TimeSpan _startedAt;
    private TimeSpan _elapsed;
    private bool _isSlow;
    private bool _timeoutAcknowledged;
    private string? _errorTitle;
    private string? _errorMessage;
    private string? _errorHint;
    private long _lastSequence;
    private bool _started;

    public FirstFrameWaitStateMachine(FirstFrameWaitOptions? options = null)
    {
        _options = options ?? FirstFrameWaitOptions.Default;
    }

    public FirstFrameWaitState State => _state;

    public ConnectionPath? ConfirmedPath => _confirmedPath;

    public bool IsSlow => _isSlow;

    public TimeSpan Elapsed => _elapsed;

    public bool TimeoutAcknowledged => _timeoutAcknowledged;

    /// <summary>首帧前（等待覆盖层应显示）状态：Connecting / WaitingFirstFrame / TimedOut / Fading。</summary>
    public bool IsOverlayVisible => _state is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.TimedOut
        or FirstFrameWaitState.Fading;

    /// <summary>首帧尚未到达（含 Fading 过渡态之前的等待/超时状态）。</summary>
    public bool IsWaitingForFirstFrame => _state is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.TimedOut;

    public FirstFrameWaitSnapshot Snapshot => new(
        _state,
        _stage,
        _candidatePath,
        _confirmedPath,
        _detail,
        _elapsed,
        _isSlow,
        _timeoutAcknowledged,
        _errorTitle,
        _errorMessage,
        _errorHint);

    /// <summary>开始新尝试：重置时钟、阶段、路径、慢网/超时确认与错误文案。</summary>
    public void Start(TimeSpan now, string? initialDetail = null)
    {
        _state = FirstFrameWaitState.Connecting;
        _stage = ConnectionStage.Preparing;
        _candidatePath = ConnectionPath.Unknown;
        _confirmedPath = null;
        _detail = string.IsNullOrEmpty(initialDetail) ? "正在准备连接…" : initialDetail;
        _startedAt = now;
        _elapsed = TimeSpan.Zero;
        _isSlow = false;
        _timeoutAcknowledged = false;
        _errorTitle = null;
        _errorMessage = null;
        _errorHint = null;
        _lastSequence = 0;
        _started = true;
    }

    /// <summary>
    /// 连接进度：仅 Connected/等待首帧/超时期间接受；忽略过期 Sequence。
    /// 阶段允许回退（LAN→WAN、直连→中继）；ARQ 建立后不再被迟到进度改回连接中阶段或改变已确认路径。
    /// </summary>
    public void ReportProgress(ConnectionProgress progress)
    {
        if (!_started || progress.Sequence <= _lastSequence)
        {
            return;
        }
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        _lastSequence = progress.Sequence;

        // 已确认路径（ARQ 已建立）或已进入 WaitingFirstFrame：忽略阶段/路径回退，避免闪烁。
        if (_confirmedPath is not null || _state == FirstFrameWaitState.WaitingFirstFrame)
        {
            return;
        }

        if (progress.Stage is ConnectionStage.Preparing or ConnectionStage.Punching or ConnectionStage.Direct or ConnectionStage.Relay)
        {
            _stage = progress.Stage;
        }
        _candidatePath = progress.CandidatePath;
        if (!string.IsNullOrEmpty(progress.Detail))
        {
            _detail = progress.Detail;
        }
    }

    /// <summary>ARQ 已建立：确认路径并进入等待首帧；若当前已处于 TimedOut，保持超时面板但更新底层阶段/路径。</summary>
    public void TransportConnected(ConnectionPath path, bool sameAccount, string? authMode, TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        UpdateElapsed(now);
        if (path != ConnectionPath.Unknown)
        {
            _confirmedPath = path;
            _candidatePath = path;
        }
        _stage = ConnectionStage.WaitingFirstFrame;
        _detail = "连接已建立，等待被控端响应…";
        if (_state == FirstFrameWaitState.Connecting)
        {
            _state = FirstFrameWaitState.WaitingFirstFrame;
        }
    }

    /// <summary>收到被控端 hello：更新详情，不结束等待；兼容 hello 字段缺失。</summary>
    public void HostHelloReceived(int? width, int? height, int? fps, string? encoder, bool? hardware, string? reason)
    {
        if (_state is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut
            && _stage == ConnectionStage.WaitingFirstFrame)
        {
            // 旧 Host 可能缺少编码器/分辨率字段：统一退化为安全文案，不影响超时/重试。
            _detail = "已收到被控端信息，等待视频首帧…";
        }
    }

    /// <summary>控制端首帧等待中周期重试请求关键帧：记录重试次数并更新详情提示（保持当前状态与超时计时）。</summary>
    public void FirstFrameRetryRequested(int retryCount, TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        UpdateElapsed(now);
        if (_elapsed >= _options.SlowThreshold)
        {
            _isSlow = true;
        }
        _detail = $"首帧等待较慢（已 {_elapsed.TotalSeconds:F0}s），已重试请求关键帧 x{retryCount}（中继低带宽将自动降档）…";
    }

    /// <summary>UI 200ms 计时：更新真实已等待时间；锁存慢网；首次达到超时阈值进入 TimedOut（不取消底层）。</summary>
    public void Tick(TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        UpdateElapsed(now);
        if (_elapsed >= _options.SlowThreshold)
        {
            _isSlow = true;
        }
        if (_state is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame
            && !_timeoutAcknowledged
            && _elapsed >= _options.TimeoutThreshold)
        {
            _state = FirstFrameWaitState.TimedOut;
        }
    }

    /// <summary>首帧已成功解码且 D3D11 Present 成功：进入 240ms 淡出过渡态；重复/迟到事件忽略。</summary>
    public void FirstFramePresented(TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        UpdateElapsed(now);
        if (_elapsed >= _options.SlowThreshold)
        {
            _isSlow = true;
        }
        _state = FirstFrameWaitState.Fading;
    }

    /// <summary>覆盖层淡出完成：进入正常远控 Streaming。</summary>
    public void FadeCompleted()
    {
        if (_state == FirstFrameWaitState.Fading)
        {
            _state = FirstFrameWaitState.Streaming;
        }
    }

    /// <summary>用户点击“继续等待”：仅 TimedOut 有效；只撤超时面板，不重连、不重置耗时；本尝试不再自动超时。</summary>
    public void ContinueWaiting()
    {
        if (_state != FirstFrameWaitState.TimedOut)
        {
            return;
        }
        _timeoutAcknowledged = true;
        if (_confirmedPath is not null)
        {
            _state = FirstFrameWaitState.WaitingFirstFrame;
            _stage = ConnectionStage.WaitingFirstFrame;
        }
        else
        {
            _state = FirstFrameWaitState.Connecting;
        }
    }

    /// <summary>连接/授权/会话/渲染在首帧前失败。</summary>
    public void Fail(string title, string message, string hint)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame
            or FirstFrameWaitState.TimedOut or FirstFrameWaitState.Fading))
        {
            return;
        }
        _state = FirstFrameWaitState.Failed;
        _errorTitle = title;
        _errorMessage = message;
        _errorHint = hint;
    }

    /// <summary>用户取消/窗口关闭。</summary>
    public void Cancel()
    {
        if (_state == FirstFrameWaitState.Idle)
        {
            return;
        }
        _state = FirstFrameWaitState.Cancelled;
    }

    private void UpdateElapsed(TimeSpan now)
    {
        TimeSpan delta = now - _startedAt;
        _elapsed = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
    }
}
