namespace P2PRemote.Session;

/// <summary>远控首帧等待状态机的状态。</summary>
public enum FirstFrameWaitState
{
    Idle,
    Connecting,
    WaitingFirstFrame,
    /// <summary>被控端明确上报无可用桌面/等待登录/切换中：不触发 8s/15s 超时，恢复后自动进入等待首帧。</summary>
    WaitingForDesktop,
    /// <summary>已等待 ≥15s，超时面板显示中；底层连接继续运行，不取消任何任务。</summary>
    TimedOut,
    /// <summary>首帧已 Present，覆盖层 240ms 淡出中。</summary>
    Fading,
    Streaming,
    Failed,
    Cancelled,
}

public sealed record FirstFrameWaitOptions(TimeSpan SlowThreshold, TimeSpan TimeoutThreshold)
{
    public static FirstFrameWaitOptions Default { get; } = new(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15));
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
    string? ErrorHint,
    string? DesktopState = null,
    string? DesktopReason = null,
    string? DesktopKind = null,
    int? DesktopRetryAfterMs = null)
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
/// 8s 慢网提示锁存；15s 超时不中断底层连接；ContinueWaiting 仅撤超时；每次尝试一个新实例。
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
    private string? _desktopState;
    private string? _desktopReason;
    private string? _desktopKind;
    private int? _desktopRetryAfterMs;

    public FirstFrameWaitStateMachine(FirstFrameWaitOptions? options = null)
    {
        _options = options ?? FirstFrameWaitOptions.Default;
    }

    public FirstFrameWaitState State => _state;

    public ConnectionPath? ConfirmedPath => _confirmedPath;

    public bool IsSlow => _isSlow;

    public TimeSpan Elapsed => _elapsed;

    public bool TimeoutAcknowledged => _timeoutAcknowledged;

    /// <summary>首帧前（等待覆盖层应显示）状态：Connecting / WaitingFirstFrame / WaitingForDesktop / TimedOut / Fading。</summary>
    public bool IsOverlayVisible => _state is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.WaitingForDesktop
        or FirstFrameWaitState.TimedOut
        or FirstFrameWaitState.Fading;

    /// <summary>被控端明确报告等待用户登录/无可用桌面。</summary>
    public bool IsWaitingForDesktop => _state == FirstFrameWaitState.WaitingForDesktop;

    /// <summary>首帧尚未到达（含 Fading 过渡态之前的等待/超时状态）。</summary>
    public bool IsWaitingForFirstFrame => _state is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.WaitingForDesktop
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
        _errorHint,
        _desktopState,
        _desktopReason,
        _desktopKind,
        _desktopRetryAfterMs);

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
        _desktopState = null;
        _desktopReason = null;
        _desktopKind = null;
        _desktopRetryAfterMs = null;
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
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.WaitingForDesktop or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        _lastSequence = progress.Sequence;

        // 已确认路径（ARQ 已建立）或已进入 WaitingFirstFrame：忽略阶段/路径回退，避免闪烁。
        if (_confirmedPath is not null || _state is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.WaitingForDesktop)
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
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.TimedOut or FirstFrameWaitState.WaitingForDesktop))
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

    /// <summary>
    /// 收到被控端 hello：更新详情，不结束等待；兼容 hello 字段缺失。
    /// restartAt 非空时把首帧 15s 预算重新计时（用于把 ARQ 5s / Ask 10s / 首帧 15s 拆分为独立预算）。
    /// </summary>
    public void HostHelloReceived(int? width, int? height, int? fps, string? encoder, bool? hardware, string? reason, TimeSpan? restartAt = null)
    {
        if (_state is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut
            or FirstFrameWaitState.WaitingForDesktop
            && _stage == ConnectionStage.WaitingFirstFrame)
        {
            if (restartAt is TimeSpan now)
            {
                _startedAt = now;
                _elapsed = TimeSpan.Zero;
                _isSlow = false;
                _timeoutAcknowledged = false;
                if (_state == FirstFrameWaitState.TimedOut && _confirmedPath is not null)
                {
                    _state = FirstFrameWaitState.WaitingFirstFrame;
                    _stage = ConnectionStage.WaitingFirstFrame;
                }
            }
            // 旧 Host 可能缺少编码器/分辨率字段：统一退化为安全文案，不影响超时/重试。
            _detail = "已收到被控端信息，等待视频首帧…";
        }
    }

    /// <summary>UI 200ms 计时：更新真实已等待时间；锁存慢网；首次达到 15s 进入 TimedOut（不取消底层）。</summary>
    public void Tick(TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame
            or FirstFrameWaitState.WaitingForDesktop or FirstFrameWaitState.TimedOut))
        {
            return;
        }
        UpdateElapsed(now);
        if (_state == FirstFrameWaitState.WaitingForDesktop)
        {
            // 显式等待桌面（等待用户登录/无可用桌面/切换桌面）不触发慢网提示与首帧超时。
            return;
        }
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

    /// <summary>
    /// 被控端上报 desktop_state 非 active：进入显式桌面等待态（不触发 8s 慢网/15s 超时）。
    /// </summary>
    public void DesktopWaiting(string state, string? reason, string? desktopKind, int? retryAfterMs, TimeSpan now, string? detail = null)
    {
        if (_state is FirstFrameWaitState.Idle or FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled)
        {
            return;
        }
        UpdateElapsed(now);
        _isSlow = false;
        _timeoutAcknowledged = false;
        _state = FirstFrameWaitState.WaitingForDesktop;
        _stage = ConnectionStage.WaitingFirstFrame;
        _desktopState = state;
        _desktopReason = reason;
        _desktopKind = desktopKind;
        _desktopRetryAfterMs = retryAfterMs;
        if (!string.IsNullOrEmpty(detail))
        {
            _detail = detail;
        }
        else if (!string.IsNullOrEmpty(reason))
        {
            _detail = reason;
        }
    }

    /// <summary>
    /// 被控端上报 desktop_state=active：从 WaitingForDesktop 返回等待首帧（等待 hello/视频首帧）；
    /// 旧 Host 忽略 desktop_state 时不会调用此方法，原状态机行为保持不变。
    /// </summary>
    public void DesktopActive(TimeSpan now)
    {
        UpdateElapsed(now);
        _desktopState = "active";
        _desktopReason = null;
        if (_state == FirstFrameWaitState.WaitingForDesktop)
        {
            _state = FirstFrameWaitState.WaitingFirstFrame;
            _stage = ConnectionStage.WaitingFirstFrame;
            _detail = "被控端桌面已就绪，等待视频首帧…";
            _isSlow = false;
            _timeoutAcknowledged = false;
            // 以桌面就绪时刻重新计时慢网/超时，避免锁屏等待时间把恢复后的首帧误判为超时。
            _startedAt = now;
            _elapsed = TimeSpan.Zero;
        }
    }

    /// <summary>首帧已成功解码且 D3D11 Present 成功：进入 240ms 淡出过渡态；重复/迟到事件忽略。</summary>
    public void FirstFramePresented(TimeSpan now)
    {
        if (_state is not (FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame
            or FirstFrameWaitState.WaitingForDesktop or FirstFrameWaitState.TimedOut))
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
            or FirstFrameWaitState.WaitingForDesktop or FirstFrameWaitState.TimedOut or FirstFrameWaitState.Fading))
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
