using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using P2PRemote.App.Infrastructure;
using P2PRemote.Session;

namespace P2PRemote.App.ViewModels;

/// <summary>
/// 首帧等待画面绑定适配层：只把 FirstFrameWaitStateMachine 快照映射为可绑定属性与命令，
/// 不包含连接/清理业务规则（由 RemoteViewModel 编排）。
/// </summary>
public sealed class FirstFrameWaitViewModel : ObservableObject
{
    private static readonly ConcurrentDictionary<string, ImageSource> WallpaperCache = new(StringComparer.Ordinal);

    private FirstFrameWaitSnapshot _snapshot = FirstFrameWaitSnapshot.Idle;
    private int _attemptId;
    private bool _isRetrying;
    private string _hostInfoText = string.Empty;
    private ImageSource? _wallpaperSource;
    private bool _hasWallpaper;
    private bool _fadeKeepsTimeoutPanel;
    private bool _fadeKeepsSlowHint;
    private bool _hasStreamedOnce;
    private bool _recoveryActive;
    private bool _recoveryCompletedPending;

    public FirstFrameWaitViewModel(
        string deviceNameText,
        string deviceCodeText,
        string deviceInitial,
        string? wallpaperUri,
        Action continueWaiting,
        Func<Task> retry,
        Action cancel,
        Func<bool>? canRetry = null,
        bool? reducedMotion = null)
    {
        DeviceNameText = deviceNameText;
        DeviceCodeText = deviceCodeText;
        DeviceInitial = deviceInitial;
        WallpaperUri = wallpaperUri;
        ReducedMotion = reducedMotion ?? !SystemParameters.ClientAreaAnimation;
        ContinueWaitingCommand = new RelayCommand(continueWaiting, () => IsTimedOut && !IsRetrying);
        RetryCommand = new AsyncRelayCommand(retry, () => (IsTimedOut || IsWaitingForDesktop || IsRecoveryOverlay) && !IsRetrying && (canRetry?.Invoke() ?? true));
        CancelCommand = new RelayCommand(cancel, () => State is FirstFrameWaitState.Connecting
            or FirstFrameWaitState.WaitingFirstFrame
            or FirstFrameWaitState.WaitingForDesktop
            or FirstFrameWaitState.TimedOut);
        BeginLoadWallpaper(wallpaperUri);
    }

    public string DeviceNameText { get; }
    public string DeviceCodeText { get; }
    public string DeviceInitial { get; }
    public string? WallpaperUri { get; }

    /// <summary>异步解码并冻结的壁纸源（DecodePixelWidth≈1400，不阻塞等待层首屏）。</summary>
    public ImageSource? WallpaperSource => _wallpaperSource;
    public bool HasWallpaper => _hasWallpaper;

    /// <summary>系统关闭动画时置真：开放层/等待/慢网/超时过渡直接到最终状态。</summary>
    public bool ReducedMotion { get; }

    public RelayCommand ContinueWaitingCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand CancelCommand { get; }

    public int AttemptId => _attemptId;
    public FirstFrameWaitState State => _snapshot.State;
    public bool IsVisible => State is FirstFrameWaitState.Connecting
        or FirstFrameWaitState.WaitingFirstFrame
        or FirstFrameWaitState.WaitingForDesktop
        or FirstFrameWaitState.TimedOut
        or FirstFrameWaitState.Fading;
    public bool IsFading => State == FirstFrameWaitState.Fading;
    public bool IsStreaming => State == FirstFrameWaitState.Streaming;
    public bool IsTimedOut => State == FirstFrameWaitState.TimedOut;
    public bool IsWaitingForDesktop => State == FirstFrameWaitState.WaitingForDesktop;

    /// <summary>超时面板显示条件：TimedOut，或从 TimedOut 进入 Fading 时保持淡出前最后一帧内容。</summary>
    public bool ShowTimeoutPanel => State == FirstFrameWaitState.TimedOut
        || (State == FirstFrameWaitState.Fading && _fadeKeepsTimeoutPanel);

    /// <summary>桌面等待面板：被控端明确上报等待用户登录/无可用桌面/切换中（不触发超时/慢网面板）。</summary>
    public bool ShowDesktopWaitPanel => IsWaitingForDesktop;

    public bool ShowWaitingPanel => IsVisible && !ShowTimeoutPanel && !ShowDesktopWaitPanel && !IsRecoveryOverlay;

    /// <summary>desktop_state.state（waiting_for_login / no_desktop / switching / helper_unavailable）。</summary>
    public string DesktopWaitKind => string.IsNullOrWhiteSpace(_snapshot.DesktopState)
        ? "no_desktop"
        : _snapshot.DesktopState.ToLowerInvariant();

    /// <summary>本次连接是否曾到达 Streaming（真实画面已显示过）；用于区分全量等待卡与轻量恢复层。</summary>
    public bool HasStreamedOnce => _hasStreamedOnce;

    /// <summary>已出画面后的 switching / helper_unavailable / 恢复过渡走轻量恢复胶囊，不弹 456 白卡。</summary>
    public bool IsRecoveryOverlay => _recoveryActive;

    public bool IsRecoveryDelayed => IsRecoveryOverlay
        && ((_snapshot.DesktopRetryAfterMs ?? 0) >= 5000 || _snapshot.Elapsed >= TimeSpan.FromSeconds(8));

    public string DesktopWaitTitle => DesktopWaitKind switch
    {
        "switching" => "正在切换桌面…",
        "no_desktop" => "无可用桌面",
        "helper_unavailable" => "正在恢复被控端桌面…",
        _ => "等待用户登录 / 无可用桌面",
    };

    public string RecoveryTitleText
    {
        get
        {
            if (State == FirstFrameWaitState.WaitingFirstFrame)
            {
                return "桌面已就绪，正在恢复画面…";
            }
            return DesktopWaitKind switch
            {
                "switching" => "正在切换桌面…",
                "waiting_for_login" => "等待用户登录 / 无可用桌面",
                "no_desktop" => "无可用桌面",
                _ => "正在恢复被控端桌面…",
            };
        }
    }

    public string RecoverySubtitleText
    {
        get
        {
            if (State == FirstFrameWaitState.WaitingFirstFrame)
            {
                return "桌面已就绪，正在重建视频画面…";
            }
            return DesktopWaitKind switch
            {
                "switching" => "被控端正在切换桌面/会话，网络连接保持，恢复后画面自动继续。",
                "waiting_for_login" => "被控端当前等待用户登录，网络连接保持，登录后自动继续。",
                "no_desktop" => "被控端桌面暂不可用，网络连接保持，恢复后画面自动继续。",
                _ => "桌面助手自动重启中，网络连接保持，恢复后画面自动继续。",
            };
        }
    }

    public string DesktopWaitSubtitle
    {
        get
        {
            string? reason = _snapshot.DesktopReason;
            if (!string.IsNullOrEmpty(reason))
            {
                if (reason.StartsWith("open_input_desktop_failed", StringComparison.OrdinalIgnoreCase))
                {
                    return "被控端当前无法打开输入桌面（可能处于无桌面会话）；将自动重试";
                }
                if (reason.StartsWith("capture_failed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reason, "video_start_failed", StringComparison.OrdinalIgnoreCase))
                {
                    return "被控端桌面抓屏暂不可用；将自动重试，恢复后自动显示真实画面";
                }
                if (reason.StartsWith("helper_handshake_failed", StringComparison.OrdinalIgnoreCase)
                    || reason.StartsWith("helper_launch_exception", StringComparison.OrdinalIgnoreCase)
                    || reason.Contains("CreateProcessAsUserW", StringComparison.OrdinalIgnoreCase)
                    || reason is "helper_exited" or "heartbeat_timeout" or "pipe_eof" or "pipe_error"
                        or "helper_fatal_error" or "manual_restart")
                {
                    return "桌面助手正在自动重启，网络连接保持，画面恢复后自动继续";
                }
                return reason switch
                {
                    "no_active_console_session" => "被控端当前没有活动的控制台会话；用户登录后会自动显示真实桌面",
                    "desktop_changed" => "被控端正在切换输入桌面（Default ↔ 登录界面），画面恢复后自动继续",
                    "session_changed" or "session_switch_failed" => "被控端正在切换控制台会话，网络连接保持，稍后自动恢复画面",
                    "helper_starting" => "被控端助手正在启动，就绪后自动显示画面",
                    _ => "被控端尚未提供可捕获的桌面；将自动重试，登录或桌面就绪后自动显示",
                };
            }
            if (string.Equals(_snapshot.DesktopState, "switching", StringComparison.OrdinalIgnoreCase))
            {
                return "被控端正在切换桌面，网络连接保持，稍后自动恢复画面";
            }
            return "被控端尚未提供可捕获的桌面；登录或桌面就绪后将自动显示真实画面";
        }
    }

    public string DesktopWaitDetail
    {
        get
        {
            string kindText = _snapshot.DesktopKind is { Length: > 0 } kind && kind != "none"
                ? $"桌面类型：{kind}（{(string.Equals(kind, "winlogon", StringComparison.OrdinalIgnoreCase) ? "登录/锁屏界面" : kind)}）"
                : "连接保持中，等待被控端桌面可用";
            return $"{kindText} · 线路 {PathDisplayText(_snapshot)} · 已等待 {FormatElapsed(_snapshot.Elapsed)}";
        }
    }

    /// <summary>慢网提示：Fading 期间保持淡出前最后一帧内容（不立即折叠，FFW-05）。</summary>
    public bool ShowSlowHint => State == FirstFrameWaitState.Fading
        ? _fadeKeepsSlowHint
        : _snapshot.IsSlow && State is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame;

    public bool IsRetrying => _isRetrying;

    public string WindowTitle => State switch
    {
        FirstFrameWaitState.WaitingFirstFrame => $"等待首帧 · {DeviceNameText}",
        FirstFrameWaitState.WaitingForDesktop => $"{DesktopWaitTitle} · {DeviceNameText}",
        FirstFrameWaitState.Fading => ShowTimeoutPanel ? $"等待首帧超时 · {DeviceNameText}" : $"等待首帧 · {DeviceNameText}",
        FirstFrameWaitState.TimedOut => $"等待首帧超时 · {DeviceNameText}",
        FirstFrameWaitState.Failed => $"连接失败 · {DeviceNameText}",
        FirstFrameWaitState.Cancelled => $"已取消 · {DeviceNameText}",
        _ => "连接中 · P2PRemote",
    };

    public string StageText => "当前阶段：" + StageDisplayName(_snapshot.Stage);
    public string DetailText => _snapshot.Detail;
    public string PathText => PathDisplayText(_snapshot);
    public string ElapsedText => "已等待 " + FormatElapsed(_snapshot.Elapsed);
    public string TimeoutSummaryText => $"{StageText} · {PathText} · {ElapsedText}";

    public string SlowHintTitle
    {
        get
        {
            bool waiting = _snapshot.Stage == ConnectionStage.WaitingFirstFrame;
            if (_snapshot.TimeoutAcknowledged)
            {
                return waiting ? "仍在等待首帧，网络较慢…" : "仍在建立连接，网络较慢…";
            }
            return waiting ? "网络较慢，仍在等待首帧…" : "网络较慢，仍在建立连接…";
        }
    }

    public string SlowHintSubtitle
    {
        get
        {
            if (_snapshot.Stage != ConnectionStage.WaitingFirstFrame)
            {
                return "可继续等待，或取消后重试";
            }
            if (_snapshot.TimeoutAcknowledged)
            {
                return "已确认继续等待，本实例不再自动超时";
            }
            ConnectionPath path = _snapshot.ConfirmedPath ?? _snapshot.CandidatePath;
            return path switch
            {
                ConnectionPath.Relay => "中继转发大帧传输可能需要更久",
                ConnectionPath.LanDirect or ConnectionPath.WanDirect => "大帧编码与传输可能需要更久",
                _ => "可继续等待，或取消后重试",
            };
        }
    }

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
        bool ackChanged = previous.TimeoutAcknowledged != snapshot.TimeoutAcknowledged;
        bool detailChanged = previous.Detail != snapshot.Detail;
        bool desktopChanged = previous.DesktopState != snapshot.DesktopState
            || previous.DesktopReason != snapshot.DesktopReason
            || previous.DesktopKind != snapshot.DesktopKind
            || previous.DesktopRetryAfterMs != snapshot.DesktopRetryAfterMs;
        // 耗时按秒格式化后再比较：200ms tick 不触发无意义的每 200ms 绑定通知（S6）。
        bool elapsedTextChanged = FormatElapsed(previous.Elapsed) != FormatElapsed(snapshot.Elapsed);
        if (stateChanged)
        {
            if (snapshot.State == FirstFrameWaitState.Fading)
            {
                _fadeKeepsTimeoutPanel = previous.State == FirstFrameWaitState.TimedOut;
                _fadeKeepsSlowHint = previous.IsSlow
                    && previous.State is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame;
            }
            else if (snapshot.State != FirstFrameWaitState.TimedOut)
            {
                _fadeKeepsTimeoutPanel = false;
                _fadeKeepsSlowHint = false;
            }
        }
        bool wasHasStreamedOnce = _hasStreamedOnce;
        bool wasRecovery = _recoveryActive;
        if (attemptChanged)
        {
            _hasStreamedOnce = false;
            _recoveryActive = false;
            _recoveryCompletedPending = false;
        }
        if (snapshot.State == FirstFrameWaitState.Streaming)
        {
            _hasStreamedOnce = true;
            if (previous.State != FirstFrameWaitState.Streaming)
            {
                _recoveryCompletedPending = wasRecovery;
                _recoveryActive = false;
            }
        }
        else if (snapshot.State == FirstFrameWaitState.WaitingForDesktop)
        {
            if (_hasStreamedOnce)
            {
                _recoveryActive = true;
            }
        }
        else if (snapshot.State is FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.Fading)
        {
            // 恢复过渡：保持轻量恢复层直到首帧 Present 并完成 240ms 淡出。
        }
        else if (snapshot.State is FirstFrameWaitState.Connecting or FirstFrameWaitState.Idle
            or FirstFrameWaitState.TimedOut or FirstFrameWaitState.Failed or FirstFrameWaitState.Cancelled)
        {
            _recoveryActive = false;
            _recoveryCompletedPending = false;
        }
        bool recoveryChanged = wasRecovery != _recoveryActive || wasHasStreamedOnce != _hasStreamedOnce;
        _attemptId = attemptId;
        _snapshot = snapshot;
        if (!attemptChanged && !stateChanged && !stageChanged && !pathChanged
            && !slowChanged && !ackChanged && !detailChanged && !elapsedTextChanged && !desktopChanged && !recoveryChanged)
        {
            return;
        }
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
            OnPropertyChanged(nameof(IsWaitingForDesktop));
            OnPropertyChanged(nameof(ShowTimeoutPanel));
            OnPropertyChanged(nameof(ShowDesktopWaitPanel));
            OnPropertyChanged(nameof(ShowWaitingPanel));
            OnPropertyChanged(nameof(DesktopWaitKind));
            OnPropertyChanged(nameof(IsRecoveryOverlay));
            OnPropertyChanged(nameof(IsRecoveryDelayed));
            OnPropertyChanged(nameof(RecoveryTitleText));
            OnPropertyChanged(nameof(RecoverySubtitleText));
            OnPropertyChanged(nameof(HasStreamedOnce));
            OnPropertyChanged(nameof(WindowTitle));
            OnPropertyChanged(nameof(DesktopWaitTitle));
            OnPropertyChanged(nameof(DesktopWaitSubtitle));
            OnPropertyChanged(nameof(DesktopWaitDetail));
            CancelCommand.RaiseCanExecuteChanged();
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
        }
        if (stateChanged || stageChanged || pathChanged || ackChanged || desktopChanged)
        {
            OnPropertyChanged(nameof(SlowHintTitle));
            OnPropertyChanged(nameof(SlowHintSubtitle));
            OnPropertyChanged(nameof(DesktopWaitKind));
            OnPropertyChanged(nameof(DesktopWaitTitle));
            OnPropertyChanged(nameof(DesktopWaitSubtitle));
            OnPropertyChanged(nameof(DesktopWaitDetail));
            OnPropertyChanged(nameof(RecoveryTitleText));
            OnPropertyChanged(nameof(RecoverySubtitleText));
            OnPropertyChanged(nameof(IsRecoveryOverlay));
            OnPropertyChanged(nameof(IsRecoveryDelayed));
            OnPropertyChanged(nameof(ShowWaitingPanel));
            OnPropertyChanged(nameof(WindowTitle));
        }
        if (recoveryChanged)
        {
            OnPropertyChanged(nameof(HasStreamedOnce));
            OnPropertyChanged(nameof(IsRecoveryOverlay));
            OnPropertyChanged(nameof(IsRecoveryDelayed));
            OnPropertyChanged(nameof(RecoveryTitleText));
            OnPropertyChanged(nameof(RecoverySubtitleText));
            OnPropertyChanged(nameof(ShowWaitingPanel));
        }
        if (detailChanged)
        {
            OnPropertyChanged(nameof(DetailText));
        }
        if (pathChanged)
        {
            OnPropertyChanged(nameof(PathText));
        }
        if (elapsedTextChanged)
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(DesktopWaitDetail));
            if (IsRecoveryOverlay)
            {
                OnPropertyChanged(nameof(IsRecoveryDelayed));
            }
        }
        if (stateChanged || stageChanged || pathChanged || elapsedTextChanged)
        {
            OnPropertyChanged(nameof(TimeoutSummaryText));
        }
    }

    /// <summary>RemoteViewModel 在进入 Streaming 时消费“刚完成恢复”信号，用于显示 1.8s「远控已恢复」胶囊。</summary>
    public bool ConsumeRecoveryCompleted()
    {
        bool value = _recoveryCompletedPending;
        _recoveryCompletedPending = false;
        return value;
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

    private void BeginLoadWallpaper(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return;
        }
        if (WallpaperCache.TryGetValue(uri, out ImageSource? cached))
        {
            SetWallpaperSource(cached);
            return;
        }
        _ = Task.Run(() =>
        {
            ImageSource? loaded = null;
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.DecodePixelWidth = 1400;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.UriSource = new Uri(uri, UriKind.RelativeOrAbsolute);
                bitmap.EndInit();
                bitmap.Freeze();
                loaded = bitmap;
                WallpaperCache.TryAdd(uri, loaded);
            }
            catch
            {
                // 壁纸解码失败回退品牌渐变，不影响等待层与首帧。
                loaded = null;
            }
            if (loaded is null)
            {
                return;
            }
            ImageSource image = loaded;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                SetWallpaperSource(image);
            }
            else
            {
                dispatcher.BeginInvoke(new Action(() => SetWallpaperSource(image)));
            }
        });
    }

    private void SetWallpaperSource(ImageSource image)
    {
        if (_wallpaperSource is not null)
        {
            return;
        }
        _wallpaperSource = image;
        _hasWallpaper = true;
        OnPropertyChanged(nameof(WallpaperSource));
        OnPropertyChanged(nameof(HasWallpaper));
    }
}
