using P2PRemote.App.Infrastructure;
using P2PRemote.Session;

namespace P2PRemote.App.ViewModels;

/// <summary>
/// 首帧等待画面绑定适配层：只把 FirstFrameWaitStateMachine 快照映射为可绑定属性与命令，
/// 不包含连接/清理业务规则（由 RemoteViewModel 编排）。
/// </summary>
public sealed class FirstFrameWaitViewModel : ObservableObject
{
    private FirstFrameWaitSnapshot _snapshot = FirstFrameWaitSnapshot.Idle;
    private int _attemptId;
    private bool _isRetrying;
    private string _hostInfoText = string.Empty;

    public FirstFrameWaitViewModel(
        string deviceNameText,
        string deviceCodeText,
        string deviceInitial,
        string? wallpaperUri,
        Action continueWaiting,
        Func<Task> retry,
        Action cancel,
        Func<bool>? canRetry = null)
    {
        DeviceNameText = deviceNameText;
        DeviceCodeText = deviceCodeText;
        DeviceInitial = deviceInitial;
        WallpaperUri = wallpaperUri;
        HasWallpaper = !string.IsNullOrEmpty(wallpaperUri);
        ContinueWaitingCommand = new RelayCommand(continueWaiting, () => IsTimedOut && !IsRetrying);
        RetryCommand = new AsyncRelayCommand(retry, () => IsTimedOut && !IsRetrying && (canRetry?.Invoke() ?? true));
        CancelCommand = new RelayCommand(cancel);
    }

    public string DeviceNameText { get; }
    public string DeviceCodeText { get; }
    public string DeviceInitial { get; }
    public string? WallpaperUri { get; }
    public bool HasWallpaper { get; }

    public RelayCommand ContinueWaitingCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand CancelCommand { get; }

    public int AttemptId => _attemptId;
    public FirstFrameWaitState State => _snapshot.State;
    public bool IsVisible => State is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.TimedOut
        or FirstFrameWaitState.Fading;
    public bool IsFading => State == FirstFrameWaitState.Fading;
    public bool IsStreaming => State == FirstFrameWaitState.Streaming;
    public bool IsTimedOut => State == FirstFrameWaitState.TimedOut;
    public bool ShowWaitingPanel => IsVisible && !IsTimedOut;
    public bool ShowSlowHint => _snapshot.IsSlow && State is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame;
    public bool IsRetrying => _isRetrying;

    public string StageText => "当前阶段：" + StageDisplayName(_snapshot.Stage);
    public string DetailText => _snapshot.Detail;
    public string PathText => PathDisplayText(_snapshot);
    public string ElapsedText => "已等待 " + FormatElapsed(_snapshot.Elapsed);
    public string TimeoutSummaryText => $"{StageText} · {PathText} · {ElapsedText}";
    public string SlowHintTitle => _snapshot.Stage == ConnectionStage.WaitingFirstFrame
        ? "网络较慢，仍在等待首帧…"
        : "网络较慢，仍在建立连接…";
    public string SlowHintSubtitle => _snapshot.Stage == ConnectionStage.WaitingFirstFrame
        ? "中继/大帧传输可能需要更久"
        : "可继续等待，或取消后重试";
    public string HostInfoText => _hostInfoText;

    public void Apply(int attemptId, FirstFrameWaitSnapshot snapshot)
    {
        FirstFrameWaitSnapshot previous = _snapshot;
        bool attemptChanged = _attemptId != attemptId;
        bool stateChanged = previous.State != snapshot.State;
        bool stageChanged = previous.Stage != snapshot.Stage;
        bool pathChanged = previous.CandidatePath != snapshot.CandidatePath
            || previous.ConfirmedPath != snapshot.ConfirmedPath;
        bool slowChanged = previous.IsSlow != snapshot.IsSlow;
        bool detailChanged = previous.Detail != snapshot.Detail;
        bool elapsedChanged = previous.Elapsed != snapshot.Elapsed;
        if (!attemptChanged && !stateChanged && !stageChanged && !pathChanged
            && !slowChanged && !detailChanged && !elapsedChanged)
        {
            return;
        }
        _attemptId = attemptId;
        _snapshot = snapshot;
        if (attemptChanged)
        {
            OnPropertyChanged(nameof(AttemptId));
        }
        if (stateChanged)
        {
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(IsFading));
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(IsTimedOut));
            OnPropertyChanged(nameof(ShowWaitingPanel));
            ContinueWaitingCommand.RaiseCanExecuteChanged();
            RetryCommand.RaiseCanExecuteChanged();
        }
        if (stateChanged || slowChanged)
        {
            OnPropertyChanged(nameof(ShowSlowHint));
        }
        if (stageChanged)
        {
            OnPropertyChanged(nameof(StageText));
            OnPropertyChanged(nameof(SlowHintTitle));
            OnPropertyChanged(nameof(SlowHintSubtitle));
        }
        if (detailChanged)
        {
            OnPropertyChanged(nameof(DetailText));
        }
        if (pathChanged)
        {
            OnPropertyChanged(nameof(PathText));
        }
        if (elapsedChanged)
        {
            OnPropertyChanged(nameof(ElapsedText));
        }
        if (stateChanged || stageChanged || pathChanged || elapsedChanged)
        {
            OnPropertyChanged(nameof(TimeoutSummaryText));
        }
    }

    public void SetRetrying(bool value)
    {
        if (_isRetrying == value)
        {
            return;
        }
        _isRetrying = value;
        OnPropertyChanged(nameof(IsRetrying));
        ContinueWaitingCommand.RaiseCanExecuteChanged();
        RetryCommand.RaiseCanExecuteChanged();
    }

    public void SetHostInfo(string text)
    {
        if (_hostInfoText == text)
        {
            return;
        }
        _hostInfoText = text;
        OnPropertyChanged(nameof(HostInfoText));
    }

    public static string StageDisplayName(ConnectionStage stage) => stage switch
    {
        ConnectionStage.Punching => "打洞",
        ConnectionStage.Direct => "直连",
        ConnectionStage.Relay => "中继",
        ConnectionStage.WaitingFirstFrame => "等待首帧",
        _ => "连接中",
    };

    public static string PathDisplayText(FirstFrameWaitSnapshot snapshot)
    {
        if (snapshot.ConfirmedPath is ConnectionPath confirmed && confirmed != ConnectionPath.Unknown)
        {
            return confirmed.ToDisplayName();
        }
        if (snapshot.CandidatePath is ConnectionPath candidate && candidate != ConnectionPath.Unknown)
        {
            return candidate.ToDisplayName() + " · 连接中";
        }
        return "链路选择中";
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }
        int totalHours = (int)elapsed.TotalHours;
        return totalHours > 0
            ? $"{totalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }
}
