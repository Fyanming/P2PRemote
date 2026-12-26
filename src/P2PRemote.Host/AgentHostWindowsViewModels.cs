using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;
using P2PRemote.Session.Host;
using P2PRemote.Crypto;
using P2PRemote.Session.Channel4;
using P2PRemote.Transport;
using P2PRemote.Host;
using P2PRemote.Session.Security;

namespace P2PRemote.Host;

/// <summary>被控端 Agent 操作设置视图模型（UI §6.1）：总开关/管理员开关（确认弹窗）、确认超时、权限状态、审计入口。</summary>
public sealed class AgentHostSettingsViewModel : HostObservable
{
    private readonly HostViewModel _host;
    private string _saveMessage = string.Empty;

    public AgentHostSettingsViewModel(HostViewModel host)
    {
        _host = host;
        ToggleAgentCommand = new HostRelayCommand(ToggleAgent);
        ToggleAdminCommand = new HostRelayCommand(ToggleAdmin);
        SaveTimeoutCommand = new HostRelayCommand(SaveTimeout, () => ConfirmTimeoutSec is >= 5 and <= 600);
        OpenAuditCommand = new HostRelayCommand(() => OpenAuditRequested?.Invoke());
        RefreshCommand = new HostRelayCommand(Refresh);
    }

    public AgentHostService Service => _host.AgentService;
    public HostRelayCommand ToggleAgentCommand { get; }
    public HostRelayCommand ToggleAdminCommand { get; }
    public HostRelayCommand SaveTimeoutCommand { get; }
    public HostRelayCommand OpenAuditCommand { get; }
    public HostRelayCommand RefreshCommand { get; }
    public event Action? OpenAuditRequested;

    public bool IsAgentEnabled => _host.Config.AgentEnabled;
    public bool IsAdminAllowed => IsAgentEnabled && _host.Config.AgentAdminAllowed;
    public string AgentButtonText => IsAgentEnabled ? "关闭 Agent 操作" : "开启 Agent 操作";
    public string AdminButtonText => IsAdminAllowed ? "停止允许管理员请求" : "允许管理员请求";
    public string StatusTitle => !IsAgentEnabled ? "未开启 · 不接受任何 Agent 会话" : (IsAdminAllowed ? "已开启 · 允许管理员请求（仍需每次会话确认）" : "已开启 · 等待连接");
    public string StatusDetail => !IsAgentEnabled
        ? "默认关闭。开启后仅同账号且在控制端允许列表内的设备可建立 Agent 会话；每条命令仍需本机逐条确认；无无人值守。"
        : $"当前活跃 Agent 会话：{Service.ActiveChannel4Sessions}；逐条确认强制开启，确认超时 {ConfirmTimeoutSec}s；无无人值守。";
    public string AdminBadgeText => IsAdminAllowed ? "已允许 · 仍需每次会话确认" : "默认关闭";
    public string AdminDescription => "允许后，控制端仍可继续请求会话级管理员模式，本机确认后才对本会话生效；每条管理员命令仍需逐条确认 + 二次确认，会话结束立即失效。";
    public int ConfirmTimeoutSec
    {
        get => Math.Clamp(_host.Config.AgentConfirmTimeoutSec <= 0 ? 60 : _host.Config.AgentConfirmTimeoutSec, 5, 600);
        set
        {
            if (value < 5)
            {
                value = 5;
            }
            if (value > 600)
            {
                value = 600;
            }
            if (_host.Config.AgentConfirmTimeoutSec != value)
            {
                _host.Config.AgentConfirmTimeoutSec = value;
                OnPropertyChanged();
                SaveTimeoutCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public string SaveMessage { get => _saveMessage; private set { if (SetProperty(ref _saveMessage, value)) { OnPropertyChanged(nameof(HasSaveMessage)); } } }
    public bool HasSaveMessage => !string.IsNullOrEmpty(SaveMessage);
    public string PermissionText { get; private set; } = string.Empty;
    public string PermissionWarning { get; private set; } = string.Empty;
    public string AuditDirectory => Service.AuditDirectory;
    public string AuditStatusText { get; private set; } = string.Empty;
    public string LimitsText => "并发作业上限 1 · 单作业超时上限 300s · 输出上限 1 MiB · 命令最大 16 KiB · 审计保留 90 天";
    public string VisibilityText => "会话期间屏幕顶部常驻悬浮指示条 + 托盘高亮，不可隐藏；提供一键「立即停止并断开」（无需二次确认）。确认弹窗系统置顶、默认焦点拒绝、关闭/Esc/超时均拒绝。";
    public string AdminCapabilityText => IsAdminAllowed
        ? "管理员能力已显式允许：仍需会话级本机确认 + 每条管理员命令逐条确认 + 二次确认；始终以 Host 进程当前权限执行，不自动 UAC 提权，也不因 Administrators 组可见就授予。"
        : "管理员能力未开启：管理员级命令直接 exec_denied(ADMIN_REQUIRED)，不弹确认、不执行；关闭后活动会话管理员模式立即失效并通知控制端。";

    public void Refresh()
    {
        bool elevated = HostPrivilege.IsElevated();
        bool restricted = Service.RestrictedTokenActive;
        int sessionId = Process.GetCurrentProcess().SessionId;
        PermissionText = $"当前 Host：{(elevated ? "管理员/提权令牌" : "标准用户（未提权）")} · Session {sessionId} · 普通命令降权：{(elevated ? (restricted ? "已启用受限令牌" : "未启用（fail-closed）") : "无需降权")}";
        PermissionWarning = elevated
            ? (sessionId == 0
                ? "当前在 Session 0（服务/SSH）以管理员运行：普通命令始终使用完整 UAC 过滤受限令牌（Administrators 仅拒绝组+特权移除）；Session 0 下无窗口控制台初始化失败时以继承服务会话方式启动，绝不回退为保留 Administrators 组的弱令牌，也不因退出码重复执行。生产仍建议以标准用户运行 Host。"
                : "当前以管理员身份运行：普通命令始终使用完整 UAC 过滤受限令牌（Administrators 仅拒绝组）；仅管理员风险命令在显式开启会话管理员模式+逐条确认+二次确认后使用 Host 当前令牌。关闭管理员开关立即撤销会话管理员模式。生产仍建议以标准用户运行 Host。")
            : "当前以标准用户运行：普通命令天然非管理员；管理员请求与管理员命令会被拒绝（host_not_elevated），不会自动 UAC 提权。";
        string fallback = Service.Audit.DirectoryFallbackReason ?? string.Empty;
        AuditStatusText = Service.Audit.Degraded
            ? "警告：审计写入降级（WriteFailures=" + Service.Audit.WriteFailures + "），请检查目录权限/磁盘。"
            : (string.IsNullOrEmpty(fallback) ? "审计目录可写（HMAC-SHA256 哈希链启用；仅当前用户/SYSTEM/Administrators 可读写）。" : fallback + "（HMAC 哈希链启用）");
        OnPropertyChanged(nameof(IsAgentEnabled));
        OnPropertyChanged(nameof(IsAdminAllowed));
        OnPropertyChanged(nameof(AgentButtonText));
        OnPropertyChanged(nameof(AdminButtonText));
        OnPropertyChanged(nameof(StatusTitle));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(AdminBadgeText));
        OnPropertyChanged(nameof(PermissionText));
        OnPropertyChanged(nameof(PermissionWarning));
        OnPropertyChanged(nameof(AuditDirectory));
        OnPropertyChanged(nameof(AuditStatusText));
        OnPropertyChanged(nameof(AdminCapabilityText));
        OnPropertyChanged(nameof(ConfirmTimeoutSec));
        OnPropertyChanged(nameof(AdminDescription));
    }

    private void ToggleAgent()
    {
        Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
        if (!IsAgentEnabled)
        {
            bool ok = HostChoiceDialog.Show(owner, "开启「允许 Agent 操作」？",
                "开启后，仅同账号且在控制端允许设备列表中的设备可建立 Agent 会话。",
                "确认开启",
                "• 每条命令本机弹窗确认（默认拒绝/超时拒绝）\n• 危险/管理员命令两步二次确认（勾选核对项）\n• 无全部允许、无无人值守\n• 管理员默认关闭，需显式允许\n• 悬浮指示条与托盘常驻可见，可一键停止并断开\n• 不随系统启动自动开启");
            if (!ok)
            {
                return;
            }
            _host.SetAgentEnabled(true);
        }
        else
        {
            bool ok = HostChoiceDialog.Show(owner, "关闭「允许 Agent 操作」？",
                "关闭后将立即断开现有 Agent 会话并终止运行中的作业；控制端 Agent 请求会被拒绝（AGENT_DISABLED）。",
                "确认关闭", danger: true);
            if (!ok)
            {
                return;
            }
            _host.SetAgentEnabled(false);
        }
        Refresh();
    }

    private void ToggleAdmin()
    {
        Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
        if (!IsAgentEnabled)
        {
            SaveMessage = "请先开启 Agent 操作";
            return;
        }
        if (!IsAdminAllowed)
        {
            bool ok = HostChoiceDialog.Show(owner, "允许管理员权限请求？",
                "允许控制端为单个会话请求管理员模式；仍需本会话本机确认、每条管理员命令逐条确认 + 二次确认，会话结束即失效。",
                "允许管理员请求",
                "• 仅当前会话有效，不持久化到会话\n• 每条管理员命令仍需逐条确认 + 二次确认\n• 不提供自动提权/无人值守\n• 建议仅在确有必要时临时开启");
            if (!ok)
            {
                return;
            }
            _host.SetAgentAdminAllowed(true);
        }
        else
        {
            bool ok = HostChoiceDialog.Show(owner, "停止允许管理员请求？",
                "后续管理员模式请求将被拒绝（ADMIN_REQUIRED）；已开启的会话管理员模式立即失效。",
                "确认停止", danger: true);
            if (!ok)
            {
                return;
            }
            _host.SetAgentAdminAllowed(false);
        }
        Refresh();
    }

    private void SaveTimeout()
    {
        _host.SetAgentConfirmTimeout(ConfirmTimeoutSec);
        SaveMessage = $"已保存确认超时 {ConfirmTimeoutSec} 秒（仅新确认生效）";
        Refresh();
    }
}

/// <summary>被控端本机审计查看器（读取 agent-host-*.jsonl）。</summary>
public sealed class HostAuditViewModel : HostObservable
{
    private int _refreshGeneration;
    private readonly AgentHostService _service;
    private IReadOnlyList<AuditLogRow> _allRows = Array.Empty<AuditLogRow>();
    private string _searchText = string.Empty;
    private string _selectedCategory = "全部";
    private AuditLogRow? _selectedRow;
    private string _statsText = string.Empty;
    private string _detailText = "选择一条审计记录查看详情";
    private string _detailRaw = string.Empty;
    private string _message = string.Empty;

    public HostAuditViewModel(AgentHostService service)
    {
        _service = service;
        Rows = new ObservableCollection<AuditLogRow>();
        Categories = new[] { "全部", "会话", "作业", "确认", "错误" };
        RefreshCommand = new HostRelayCommand(Refresh);
        ExportCommand = new HostRelayCommand(Export);
        OpenFolderCommand = new HostRelayCommand(OpenFolder);
    }

    public ObservableCollection<AuditLogRow> Rows { get; }
    public IReadOnlyList<string> Categories { get; }
    public HostRelayCommand RefreshCommand { get; }
    public HostRelayCommand ExportCommand { get; }
    public HostRelayCommand OpenFolderCommand { get; }
    public string AuditDirectory => _service.AuditDirectory;
    public string SearchText { get => _searchText; set { if (SetProperty(ref _searchText, value)) { ApplyFilter(); } } }
    public string SelectedCategory { get => _selectedCategory; set { if (SetProperty(ref _selectedCategory, value)) { ApplyFilter(); } } }
    public string StatsText { get => _statsText; private set => SetProperty(ref _statsText, value); }
    public string DetailText { get => _detailText; private set => SetProperty(ref _detailText, value); }
    public string DetailRaw { get => _detailRaw; private set => SetProperty(ref _detailRaw, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public bool HasRows => Rows.Count > 0;
    public AuditLogRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
            {
                if (value is null)
                {
                    DetailText = "选择一条审计记录查看详情";
                    DetailRaw = string.Empty;
                }
                else
                {
                    DetailText = $"事件：{value.Event}  ·  时间：{value.Timestamp}\n关联 ID：{(string.IsNullOrEmpty(value.Associations) ? "-" : value.Associations)}\n摘要：{value.Summary}\n来源文件：{value.FileName} 第 {value.LineNumber} 行" +
                                 (string.IsNullOrEmpty(value.DetailText) ? string.Empty : $"\n详情：{value.DetailText}");
                    DetailRaw = value.RawJson;
                }
            }
        }
    }

    public void Refresh()
    {
        string directory = _service.AuditDirectory;
        int gen = Interlocked.Increment(ref _refreshGeneration);
        _ = Task.Run(() =>
        {
            IReadOnlyList<AuditLogRow> rows;
            try
            {
                rows = AuditLogReader.ReadDirectory(directory, "agent-host-*.jsonl", 2000);
            }
            catch
            {
                return;
            }
            if (gen != Volatile.Read(ref _refreshGeneration))
            {
                return;
            }
            void Apply()
            {
                _allRows = rows;
                ApplyFilter();
            }
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                Apply();
            }
            else
            {
                dispatcher.BeginInvoke(new Action(Apply));
            }
        });
    }

    private void ApplyFilter()
    {
        IReadOnlyList<AuditLogRow> filtered = AuditLogReader.Filter(_allRows, SearchText, SelectedCategory);
        Rows.Clear();
        foreach (AuditLogRow row in filtered.Take(500))
        {
            Rows.Add(row);
        }
        StatsText = $"记录 {_allRows.Count} · 会话 {_allRows.Count(r => r.Event.StartsWith("session", StringComparison.OrdinalIgnoreCase))} · 作业 {_allRows.Count(r => r.Event.Contains("exec", StringComparison.OrdinalIgnoreCase))} · 确认 {_allRows.Count(r => r.Event.Contains("confirm", StringComparison.OrdinalIgnoreCase))}";
        OnPropertyChanged(nameof(HasRows));
    }

    private void Export()
    {
        IReadOnlyList<AuditLogRow> filtered = AuditLogReader.Filter(_allRows, SearchText, SelectedCategory);
        string exportDir = Path.Combine(_service.AuditDirectory, "exports");
        string path = Path.Combine(exportDir, $"agent-host-export-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Join("\n", filtered.Select(r => r.RawJson)) + "\n", new UTF8Encoding(false));
            Message = $"已导出 {filtered.Count} 条到 exports\\{Path.GetFileName(path)}（不包含输出全文）";
        }
        catch (Exception ex)
        {
            Message = $"导出失败：{ex.Message}";
        }
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(_service.AuditDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _service.AuditDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Message = $"无法打开目录：{ex.Message}";
        }
    }
}

/// <summary>
/// 被控端 Host 应用内的 Agent 操作服务：
/// - 持有 HostSettings（由 HostConfig 的 agent_* 字段同步）、HostAuditLog、可见性跟踪器、WPF 确认弹窗、执行器；
/// - 作为 IHostChannel4Handler 接收 HostAgent 已建立的连接（已验证 sameOwner/e2e）并运行 Channel4Server；
/// - 管理悬浮可见指示条与一键停止（无需二次确认）。
/// </summary>
public sealed class AgentHostService : IHostChannel4Handler, IAsyncDisposable
{
    private readonly HostSettings _settings;
    private readonly HostAuditLog _audit;
    private readonly WpfHostVisibility _visibility;
    private readonly WpfHostConfirmPrompt _prompt;
    private readonly SystemProcessExecutor _executor;
    private readonly Action<string>? _log;
    private readonly Action? _onStopRequested;
    private AgentIndicatorWindow? _indicator;
    private CancellationTokenSource? _hideIndicatorCts;
    private int _activeChannel4;
    private int _disposed;

    public AgentHostService(HostConfig config, Action<string>? log, Action? onStopRequested = null)
    {
        _log = log;
        _onStopRequested = onStopRequested;
        _settings = new HostSettings
        {
            HostId = config.DeviceId,
            AgentEnabled = config.AgentEnabled,
            AdminAllowed = config.AgentAdminAllowed,
            ConfirmTimeoutMs = Math.Clamp(config.AgentConfirmTimeoutSec <= 0 ? 60 : config.AgentConfirmTimeoutSec, 5, 600) * 1000,
            AuditDirectory = string.IsNullOrWhiteSpace(config.AgentAuditDirectory)
                ? new HostSettings().AuditDirectory
                : config.AgentAuditDirectory.Trim(),
        };
        _audit = new HostAuditLog(_settings.AuditDirectory, _settings.AuditRetentionDays, onWriteError: msg => _log?.Invoke("[host-audit] " + msg));
        _visibility = new WpfHostVisibility();
        _visibility.Changed += OnVisibilityChanged;
        _visibility.StopRequested += () => _onStopRequested?.Invoke();
        _prompt = new WpfHostConfirmPrompt();
        _executor = new SystemProcessExecutor(log: _log, cancelGraceMs: _settings.CancelGraceMs);
    }

    public HostSettings Settings => _settings;
    public HostAuditLog Audit => _audit;
    public WpfHostVisibility Visibility => _visibility;
    public int ActiveChannel4Sessions => Volatile.Read(ref _activeChannel4);
    public bool RestrictedTokenActive => _executor is IRestrictedTokenExecutor rte && rte.RestrictedTokenActive;
    public string AuditDirectory => _audit.DirectoryPath;

    public void UpdateConfig(HostConfig config)
    {
        _settings.HostId = config.DeviceId;
        _settings.AgentEnabled = config.AgentEnabled;
        _settings.AdminAllowed = config.AgentAdminAllowed;
        _settings.ConfirmTimeoutMs = Math.Clamp(config.AgentConfirmTimeoutSec <= 0 ? 60 : config.AgentConfirmTimeoutSec, 5, 600) * 1000;
        _log?.Invoke($"[host-agent] 设置已更新：AgentEnabled={_settings.AgentEnabled} AdminAllowed={_settings.AdminAllowed} ConfirmTimeoutSec={_settings.ConfirmTimeoutMs / 1000}");
    }

    public async Task RunAsync(ArqConnection connection, HostChannel4Context context, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeChannel4);
        string fp = string.IsNullOrEmpty(context.PeerIdentity) ? string.Empty : DeviceIdentity.FingerprintOf(context.PeerIdentity!);
        _log?.Invoke($"[host-agent] 信道4会话建立 connection={context.ConnectionSessionId} peer={context.ControllerDeviceId} sameOwner={context.SameOwner} e2e={context.E2e} path={context.Path} auth={context.AuthMode}");
        try
        {
            await using var server = new Channel4Server(
                connection.GetChannel(MuxChannelIds.Terminal),
                _settings,
                context.ConnectionSessionId,
                string.IsNullOrEmpty(context.ControllerDeviceId) ? "unknown" : context.ControllerDeviceId,
                fp,
                _executor,
                _prompt,
                _audit,
                _visibility,
                HostJobHistory.Shared,
                log: _log,
                sameOwner: context.SameOwner,
                e2e: context.E2e);
            await server.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host-agent] 信道4会话异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeChannel4);
            try
            {
                _visibility.ResetStop();
            }
            catch
            {
            }
            _log?.Invoke($"[host-agent] 信道4会话结束 connection={context.ConnectionSessionId}");
        }
    }

    public void RequestStop()
    {
        _visibility.RequestStop();
    }

    private void OnVisibilityChanged(string message)
    {
        Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }
        dispatcher.BeginInvoke(new Action(() => UpdateIndicator(message)));
    }

    private void UpdateIndicator(string message)
    {
        if (_disposed != 0)
        {
            return;
        }
        try
        {
            if (_visibility.IsVisible)
            {
                _hideIndicatorCts?.Cancel();
                _indicator ??= CreateIndicator();
                _indicator.UpdateState(
                    stopped: false,
                    peer: _visibility.CurrentPeerDeviceId,
                    summary: _visibility.CurrentJobSummary,
                    risk: _visibility.CurrentRiskLevel,
                    message: message);
                if (!_indicator.IsVisible)
                {
                    _indicator.Show();
                }
            }
            else if (_indicator is not null)
            {
                _indicator.UpdateState(stopped: true, peer: null, summary: null, risk: null, message: message);
                _hideIndicatorCts?.Cancel();
                _hideIndicatorCts = new CancellationTokenSource();
                CancellationToken token = _hideIndicatorCts.Token;
                _ = Task.Delay(2500, token).ContinueWith(t =>
                {
                    if (!t.IsCanceled)
                    {
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_visibility.IsVisible)
                            {
                                _indicator?.Hide();
                            }
                        }));
                    }
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host-agent] 更新可见指示器失败: {ex.Message}");
        }
    }

    private AgentIndicatorWindow CreateIndicator()
    {
        var window = new AgentIndicatorWindow();
        window.StopClicked += () => RequestStop();
        return window;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _hideIndicatorCts?.Cancel();
        _hideIndicatorCts?.Dispose();
        try
        {
            _indicator?.ForceClose();
        }
        catch
        {
        }
        _visibility.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
