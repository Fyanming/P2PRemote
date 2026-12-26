using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using P2PRemote.Agent;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;
using P2PRemote.Session.Channel4;

namespace P2PRemote.App.ViewModels;

public sealed class AgentSessionItem : ObservableObject
{
    public required string SessionId { get; init; }
    public required string DeviceId { get; init; }
    public string DeviceName => $"设备 {DeviceId[^4..]}";
    public string DeviceCodeText => AgentDeviceFormat.Code(DeviceId);
    public string State { get; init; } = "connecting";
    public string StateLabel => State switch
    {
        "connected" => "已连接",
        "connecting" => "连接中",
        "reconnecting" => "重连对账",
        "closed" => "已关闭",
        "failed" => "失败",
        "error" => "失败",
        _ => State,
    };
    public string SubText { get; init; } = "";
    public bool IsFailed => State is "failed" or "error";
    public bool IsActive => State is "connected" or "connecting" or "reconnecting";
    public string StatusTone => State switch
    {
        "connected" => "Ok",
        "connecting" => "Info",
        "reconnecting" => "Warn",
        "failed" or "error" => "Danger",
        _ => "Muted",
    };
}

public sealed class AgentJobRow
{
    public required string JobId { get; init; }
    public required string Command { get; init; }
    public required string StateLabel { get; init; }
    public required string ResultText { get; init; }
    public required string TimeText { get; init; }
    public string Tone { get; init; } = "Muted";
}

public sealed class AgentSessionsViewModel : ObservableObject, IDisposable
{
    private readonly AgentControlService? _service;
    private readonly ToastService _toast;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, DateTimeOffset> _confirmExpires = new(StringComparer.Ordinal);
    private AgentSessionItem? _selectedSession;
    private JobRecord? _currentJob;
    private string _commandText = "";
    private string _jobIdText = "";
    private string _jobState = "";
    private string _jobStateLabel = "";
    private string _jobStateTone = "Muted";
    private string _exitText = "";
    private string _durationText = "";
    private string _outputText = "";
    private string _waitingSummary = "";
    private string _waitingRisk = "";
    private string _countdownText = "";
    private string _bannerText = "";
    private string _bannerTone = "Info";
    private string _sessionErrorText = "";
    private bool _isWaitingConfirm;
    private bool _isTerminal;
    private bool _truncated;
    private string _activeCountText = "0 活跃";
    private string _apiChipText = "API 未启用";
    private bool _canCancel;
    private bool _isCancelling;
    private int _refreshCounter;

    public AgentSessionsViewModel(AgentControlService? service, ToastService toast)
    {
        _service = service;
        _toast = toast;
        Sessions = new ObservableCollection<AgentSessionItem>();
        RecentJobs = new ObservableCollection<AgentJobRow>();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => OnTick();
        CancelJobCommand = new AsyncRelayCommand(CancelJobAsync, () => CanCancel && !_isCancelling);
        RefreshCommand = new RelayCommand(RefreshNow);
        OpenAuditCommand = new RelayCommand(() => OpenAuditRequested?.Invoke());
        OpenSettingsCommand = new RelayCommand(() => OpenSettingsRequested?.Invoke());
        RetrySessionCommand = new RelayCommand(() => { if (SelectedSession is not null && _service?.Runner?.Pool is { } pool) { _ = OpenSessionAgainAsync(SelectedSession.DeviceId); } });
        if (_service is not null)
        {
            _service.StateChanged += OnServiceStateChanged;
            _service.EventPublished += OnServiceEvent;
        }
    }

    public ObservableCollection<AgentSessionItem> Sessions { get; }
    public ObservableCollection<AgentJobRow> RecentJobs { get; }
    public AsyncRelayCommand CancelJobCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenAuditCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand RetrySessionCommand { get; }
    public event Action? OpenAuditRequested;
    public event Action? OpenSettingsRequested;

    public AgentSessionItem? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (SetProperty(ref _selectedSession, value))
            {
                RefreshNow();
            }
        }
    }

    public string CommandText { get => _commandText; private set => SetProperty(ref _commandText, value); }
    public string JobIdText { get => _jobIdText; private set => SetProperty(ref _jobIdText, value); }
    public string JobState { get => _jobState; private set => SetProperty(ref _jobState, value); }
    public string JobStateLabel { get => _jobStateLabel; private set => SetProperty(ref _jobStateLabel, value); }
    public string JobStateTone { get => _jobStateTone; private set => SetProperty(ref _jobStateTone, value); }
    public string ExitText { get => _exitText; private set => SetProperty(ref _exitText, value); }
    public string DurationText { get => _durationText; private set => SetProperty(ref _durationText, value); }
    public string OutputText { get => _outputText; private set => SetProperty(ref _outputText, value); }
    public string WaitingSummary { get => _waitingSummary; private set => SetProperty(ref _waitingSummary, value); }
    public string WaitingRisk { get => _waitingRisk; private set => SetProperty(ref _waitingRisk, value); }
    public string CountdownText { get => _countdownText; private set => SetProperty(ref _countdownText, value); }
    public string BannerText { get => _bannerText; private set => SetProperty(ref _bannerText, value); }
    public string BannerTone { get => _bannerTone; private set => SetProperty(ref _bannerTone, value); }
    public string SessionErrorText { get => _sessionErrorText; private set => SetProperty(ref _sessionErrorText, value); }
    public bool IsWaitingConfirm { get => _isWaitingConfirm; private set => SetProperty(ref _isWaitingConfirm, value); }
    public bool IsTerminal { get => _isTerminal; private set => SetProperty(ref _isTerminal, value); }
    public bool Truncated { get => _truncated; private set => SetProperty(ref _truncated, value); }
    public string ActiveCountText { get => _activeCountText; private set => SetProperty(ref _activeCountText, value); }
    public string ApiChipText { get => _apiChipText; private set => SetProperty(ref _apiChipText, value); }
    public bool CanCancel { get => _canCancel; private set { if (SetProperty(ref _canCancel, value)) { CancelJobCommand.RaiseCanExecuteChanged(); } } }
    public bool HasSelection => SelectedSession is not null;
    public bool HasCurrentJob => _currentJob is not null;
    public bool HasSessionError => !string.IsNullOrEmpty(SessionErrorText);
    public bool ShowBanner => !string.IsNullOrEmpty(BannerText);
    public bool HasApi => _service?.IsApiRunning ?? false;
    public bool IsApiOffline => !HasApi;
    public string EmptyStateText => IsApiOffline
        ? "Agent 接入未启用。前往「设置 › Agent 接入」启用本机 API 并允许设备后，由你的 Harness 通过 http://127.0.0.1:47821 驱动。"
        : "暂无 Agent 会话。你的 Harness 通过本机接口 http://127.0.0.1:47821 发起会话后会显示在这里。";
    public string EmptySessionsVisible => "N/A";
    public bool ShowEmptySessions => Sessions.Count == 0;
    public string CancelButtonText => _isCancelling ? "正在取消…" : "取消作业";

    public void Start()
    {
        _timer.Start();
        RefreshNow();
    }

    public void Stop() => _timer.Stop();

    public async Task InitializeAsync()
    {
        if (_service is not null)
        {
            await _service.InitializeIfEnabledAsync().ConfigureAwait(true);
        }
        RefreshNow();
    }

    private void OnServiceStateChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshNow));
    }

    private void OnServiceEvent(string eventName, string? sessionId, string? jobId, object data)
    {
        if (jobId is not null && eventName == "job.waiting_confirm" && data is IDictionary<string, object?> dict)
        {
            string? expires = dict.TryGetValue("expiresAt", out object? e) ? Convert.ToString(e) : null;
            if (DateTimeOffset.TryParse(expires, out DateTimeOffset dt))
            {
                lock (_confirmExpires)
                {
                    _confirmExpires[jobId] = dt;
                }
            }
        }
        Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshNow));
    }

    private void OnTick()
    {
        if (IsWaitingConfirm)
        {
            UpdateCountdown();
        }
        if (++_refreshCounter % 4 == 0)
        {
            RefreshNow();
        }
    }

    private void UpdateCountdown()
    {
        if (_currentJob is null)
        {
            CountdownText = "";
            return;
        }
        DateTimeOffset expires;
        lock (_confirmExpires)
        {
            if (!_confirmExpires.TryGetValue(_currentJob.JobId, out expires))
            {
                CountdownText = "--";
                return;
            }
        }
        int seconds = (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds);
        CountdownText = seconds > 0 ? $"{seconds} 秒后自动拒绝" : "确认已超时，等待被控端拒绝回执";
    }

    public void RefreshNow()
    {
        if (_service is null)
        {
            return;
        }
        bool running = _service.IsApiRunning;
        ApiChipText = running ? $"API 运行中 · 127.0.0.1:{_service.Settings.ListenPort}" : "API 未启用";
        OnPropertyChanged(nameof(HasApi));
        OnPropertyChanged(nameof(IsApiOffline));
        OnPropertyChanged(nameof(EmptyStateText));
        if (!running || _service.Runner is null)
        {
            Sessions.Clear();
            RecentJobs.Clear();
            SelectedSession = null;
            ApplyJob(null);
            ActiveCountText = "0 活跃";
            SetBanner(_service.IsVersionGateActive ? _service.VersionGateTitle ?? "客户端版本过低（426）" : "", _service.IsVersionGateActive ? "Danger" : "Info");
            OnPropertyChanged(nameof(ShowEmptySessions));
            return;
        }
        var pool = _service.Runner.Pool;
        var jobs = _service.Runner.Jobs;
        // P1-09：锁内深拷贝快照，UI 线程遍历不可变副本，避免与后台 AppendOutput 并发修改 Chunks
        IReadOnlyList<JobRecord> jobSnapshots = jobs.SnapshotAllClones();
        string? previousId = SelectedSession?.SessionId;
        var items = new List<AgentSessionItem>();
        foreach (SessionSnapshot s in pool.ListSessions())
        {
            JobRecord? latest = jobSnapshots.Where(j => j.SessionId == s.SessionId)
                .OrderByDescending(j => j.CreatedAt, StringComparer.Ordinal).FirstOrDefault();
            string sub = latest is null
                ? (s.Error is not null ? $"{s.Error.Code} · 未建立会话" : "暂无作业")
                : $"当前作业 {latest.JobId} · {StateLabel(latest.State)}";
            if (s.Error is not null)
            {
                sub = $"{s.Error.Code} · {s.Error.Message}";
            }
            items.Add(new AgentSessionItem
            {
                SessionId = s.SessionId,
                DeviceId = s.DeviceId,
                State = s.Error is not null ? "failed" : s.State,
                SubText = sub,
            });
        }
        Sessions.Clear();
        foreach (AgentSessionItem item in items)
        {
            Sessions.Add(item);
        }
        AgentSessionItem? select = Sessions.FirstOrDefault(s => s.SessionId == previousId)
            ?? Sessions.FirstOrDefault(s => s.IsActive)
            ?? Sessions.FirstOrDefault();
        if (!ReferenceEquals(select, _selectedSession))
        {
            _selectedSession = select;
            OnPropertyChanged(nameof(SelectedSession));
            OnPropertyChanged(nameof(HasSelection));
        }
        ActiveCountText = $"{items.Count(i => i.IsActive)} 活跃";
        OnPropertyChanged(nameof(ShowEmptySessions));

        // 当前作业（选中会话的最新作业）
        JobRecord? current = null;
        if (_selectedSession is not null)
        {
            current = jobSnapshots.Where(j => j.SessionId == _selectedSession.SessionId)
                .OrderByDescending(j => j.CreatedAt, StringComparer.Ordinal).FirstOrDefault();
        }
        ApplyJob(current);
        SessionErrorText = _selectedSession is not null && _selectedSession.IsFailed ? _selectedSession.SubText : string.Empty;
        OnPropertyChanged(nameof(HasSessionError));

        // 最近作业（跨会话最近 8 条）
        var recent = jobSnapshots
            .OrderByDescending(j => j.CreatedAt, StringComparer.Ordinal)
            .Take(8)
            .Select(j => new AgentJobRow
            {
                JobId = j.JobId,
                Command = j.Command,
                StateLabel = StateLabel(j.State),
                ResultText = j.ExitCode is int ec ? $"退出码 {ec}" : (j.Error?.Code ?? (j.State == Channel4JobStates.Denied ? "已拒绝" : "")),
                TimeText = FormatTime(j.CreatedAt),
                Tone = StateTone(j.State),
            }).ToList();
        RecentJobs.Clear();
        foreach (AgentJobRow row in recent)
        {
            RecentJobs.Add(row);
        }

        // 横幅
        if (!running)
        {
            SetBanner(EmptyStateText, _service.IsVersionGateActive ? "Danger" : "Info");
        }
        else if (_service.IsVersionGateActive)
        {
            SetBanner(_service.VersionGateTitle ?? "426 Upgrade Required", "Danger");
        }
        else if (current is not null && current.State == Channel4JobStates.Denied)
        {
            SetBanner($"作业 {current.JobId} 被被控端拒绝：{current.Error?.Code ?? "DENIED"} · {current.Error?.Message ?? "被控端本机拒绝或确认超时"}", "Danger");
        }
        else if (current is not null && current.State == Channel4JobStates.Unknown)
        {
            SetBanner($"作业 {current.JobId} 结果未知，需人工核查（不自动重跑）：{current.Error?.Code ?? "JOB_STATUS_UNKNOWN"}", "Warn");
        }
        else if (current is not null && current.State == Channel4JobStates.WaitingConfirm)
        {
            SetBanner("等待被控端本机用户确认：只有被控端本机可以点击「允许一次」；拒绝、关闭或超时都会终止本次作业。控制端无法代为确认。", "Warn");
        }
        else if (_selectedSession is not null && _selectedSession.IsFailed)
        {
            SetBanner($"会话连接失败：{_selectedSession.SubText}", "Danger");
        }
        else
        {
            SetBanner("", "Info");
        }
    }

    private void ApplyJob(JobRecord? job)
    {
        _currentJob = job;
        OnPropertyChanged(nameof(HasCurrentJob));
        if (job is null)
        {
            CommandText = "";
            JobIdText = "";
            JobState = "";
            JobStateLabel = "暂无作业";
            JobStateTone = "Muted";
            ExitText = "";
            DurationText = "";
            OutputText = "";
            WaitingSummary = "";
            WaitingRisk = "";
            CountdownText = "";
            IsWaitingConfirm = false;
            IsTerminal = false;
            Truncated = false;
            CanCancel = false;
            return;
        }
        CommandText = job.Command + (job.Args is { Length: > 0 } ? " " + string.Join(" ", job.Args) : "");
        JobIdText = job.JobId;
        JobState = job.State;
        JobStateLabel = StateLabel(job.State);
        JobStateTone = StateTone(job.State);
        ExitText = job.ExitCode is int ec ? $"退出码 {ec}" : (job.Error?.Code ?? "");
        DurationText = job.DurationMs is long ms ? $"{ms} ms" : (string.IsNullOrEmpty(job.StartedAt) ? "" : "运行中");
        Truncated = job.Truncated;
        IsTerminal = Channel4JobStates.IsTerminal(job.State);
        CanCancel = job.State is Channel4JobStates.Queued or Channel4JobStates.WaitingConfirm or Channel4JobStates.Running || job.State == "cancelling";
        CanCancel = !IsTerminal && job.State != "cancelled";
        IsWaitingConfirm = job.State == Channel4JobStates.WaitingConfirm;
        WaitingRisk = "";
        WaitingSummary = job.Confirm?.ConfirmId is string cid ? $"确认 ID {cid}；被控端本机确认弹窗显示完整命令/参数与风险" : "";
        var sb = new StringBuilder();
        foreach (JobOutputChunk chunk in job.Chunks)
        {
            string text = chunk.Data;
            if (chunk.Encoding == Channel4Protocol.EncodingBase64)
            {
                try
                {
                    text = Encoding.UTF8.GetString(Convert.FromBase64String(chunk.Data));
                }
                catch (FormatException)
                {
                }
            }
            sb.Append(text);
        }
        if (sb.Length > 200_000)
        {
            sb.Remove(0, sb.Length - 200_000);
        }
        OutputText = sb.ToString();
        if (IsWaitingConfirm)
        {
            UpdateCountdown();
        }
        else
        {
            CountdownText = "";
        }
    }

    private void SetBanner(string text, string tone)
    {
        BannerText = text;
        BannerTone = tone;
        OnPropertyChanged(nameof(ShowBanner));
    }

    private async Task CancelJobAsync()
    {
        if (_currentJob is null || _service?.Runner is null)
        {
            return;
        }
        string jobId = _currentJob.JobId;
        _isCancelling = true;
        OnPropertyChanged(nameof(CancelButtonText));
        CancelJobCommand.RaiseCanExecuteChanged();
        try
        {
            var (_, state) = await _service.Runner.Pool.CancelJobAsync(jobId, "ui_cancel").ConfigureAwait(true);
            _toast.Show(state == "cancelled" ? "作业已取消，进程树已终止" : "已请求取消作业（exec_cancel），等待进程树终止", ToastKind.Info, 2600);
        }
        catch (Exception ex)
        {
            _toast.Show($"取消失败：{ex.Message}", ToastKind.Warning);
        }
        finally
        {
            _isCancelling = false;
            OnPropertyChanged(nameof(CancelButtonText));
            CancelJobCommand.RaiseCanExecuteChanged();
            RefreshNow();
        }
    }

    private async Task OpenSessionAgainAsync(string deviceId)
    {
        if (_service?.Runner is null)
        {
            return;
        }
        try
        {
            await _service.Runner.Pool.OpenSessionAsync(deviceId, 10000, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _toast.Show($"重试连接失败：{ex.Message}", ToastKind.Warning);
        }
        RefreshNow();
    }

    private static string StateLabel(string state) => state switch
    {
        Channel4JobStates.Queued => "排队中",
        Channel4JobStates.WaitingConfirm => "等待被控端确认",
        Channel4JobStates.Running => "运行中",
        Channel4JobStates.Exited => "已完成",
        Channel4JobStates.Cancelled or "cancelling" => "已取消",
        Channel4JobStates.Timeout => "已超时",
        Channel4JobStates.Failed => "失败",
        Channel4JobStates.Denied => "已拒绝",
        Channel4JobStates.Unknown => "结果未知 · 需人工核查",
        _ => state,
    };

    private static string StateTone(string state) => state switch
    {
        Channel4JobStates.Exited => "Ok",
        Channel4JobStates.Running => "Info",
        Channel4JobStates.WaitingConfirm => "Warn",
        Channel4JobStates.Unknown or Channel4JobStates.Timeout => "Warn",
        Channel4JobStates.Denied or Channel4JobStates.Failed => "Danger",
        _ => "Muted",
    };

    private static string FormatTime(string? ts) => DateTimeOffset.TryParse(ts, out DateTimeOffset t) ? t.ToLocalTime().ToString("HH:mm:ss") : "";

    public void Dispose()
    {
        _timer.Stop();
        if (_service is not null)
        {
            _service.StateChanged -= OnServiceStateChanged;
            _service.EventPublished -= OnServiceEvent;
        }
    }
}
