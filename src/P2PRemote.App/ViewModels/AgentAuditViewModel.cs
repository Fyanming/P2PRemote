using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;
using P2PRemote.Session.Security;

namespace P2PRemote.App.ViewModels;

/// <summary>控制端审计查看器（读 agent-controller-*.jsonl；过滤/搜索/详情/导出；不记录 Token/密钥）。</summary>
public sealed class AgentAuditViewModel : ObservableObject, IDisposable
{
    private readonly AgentControlService? _service;
    private readonly ToastService _toast;
    private IReadOnlyList<AuditLogRow> _allRows = Array.Empty<AuditLogRow>();
    private string _searchText = "";
    private string _selectedCategory = "全部";
    private AuditLogRow? _selectedRow;
    private string _statsText = "";
    private string _detailText = "选择一条审计记录查看详情";
    private string _detailRaw = "";
    private DateTime _lastRefresh = DateTime.MinValue;
    private int _refreshGeneration;
    private int _disposed;

    public AgentAuditViewModel(AgentControlService? service, ToastService toast)
    {
        _service = service;
        _toast = toast;
        Rows = new ObservableCollection<AuditLogRow>();
        Categories = new[] { "全部", "会话", "作业", "确认", "错误", "接入" };
        RefreshCommand = new RelayCommand(Refresh);
        ExportCommand = new RelayCommand(Export);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        if (_service is not null)
        {
            _service.EventPublished += OnEventPublished;
            _service.StateChanged += OnStateChanged;
        }
    }

    public ObservableCollection<AuditLogRow> Rows { get; }
    public IReadOnlyList<string> Categories { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value))
            {
                ApplyFilter();
            }
        }
    }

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
                    DetailRaw = "";
                }
                else
                {
                    DetailText = $"事件：{value.Event}  ·  时间：{value.Timestamp}\n关联 ID：{(string.IsNullOrEmpty(value.Associations) ? "-" : value.Associations)}\n摘要：{value.Summary}\n来源文件：{value.FileName} 第 {value.LineNumber} 行" +
                                 (string.IsNullOrEmpty(value.DetailText) ? "" : $"\n详情：{value.DetailText}");
                    DetailRaw = value.RawJson;
                }
            }
        }
    }

    public string StatsText { get => _statsText; private set => SetProperty(ref _statsText, value); }
    public string DetailText { get => _detailText; private set => SetProperty(ref _detailText, value); }
    public string DetailRaw { get => _detailRaw; private set => SetProperty(ref _detailRaw, value); }
    public bool HasRows => Rows.Count > 0;
    public string EmptyText => "暂无审计记录";

    public void Refresh()
    {
        if (_service is null)
        {
            return;
        }
        _lastRefresh = DateTime.UtcNow;
        string directory = _service.AuditDirectory;
        int gen = Interlocked.Increment(ref _refreshGeneration);
        // P1-05/P1-09：后台线程读取大日志，避免阻塞 UI；返回后仅在 UI 线程替换不可变列表
        _ = Task.Run(() =>
        {
            IReadOnlyList<AuditLogRow> rows;
            try
            {
                rows = AuditLogReader.ReadDirectory(directory, "agent-controller-*.jsonl", 2000);
            }
            catch
            {
                return;
            }
            if (Volatile.Read(ref _disposed) != 0 || gen != Volatile.Read(ref _refreshGeneration))
            {
                return;
            }
            void Apply()
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                _allRows = rows;
                ApplyFilter();
            }
            var dispatcher = Application.Current?.Dispatcher;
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

    private void OnEventPublished(string eventName, string? sessionId, string? jobId, object data)
    {
        if ((DateTime.UtcNow - _lastRefresh).TotalMilliseconds < 500)
        {
            return;
        }
        Application.Current?.Dispatcher.BeginInvoke(new Action(Refresh));
    }

    private void OnStateChanged()
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(Refresh));
    }

    private void ApplyFilter()
    {
        IReadOnlyList<AuditLogRow> filtered = AuditLogReader.Filter(_allRows, SearchText, SelectedCategory);
        Rows.Clear();
        foreach (AuditLogRow row in filtered.Take(500))
        {
            Rows.Add(row);
        }
        int total = _allRows.Count;
        int sessions = _allRows.Count(r => r.Event.StartsWith("session", StringComparison.OrdinalIgnoreCase));
        int jobs = _allRows.Count(r => r.Event.Contains("exec", StringComparison.OrdinalIgnoreCase) || r.Event.Contains("job", StringComparison.OrdinalIgnoreCase));
        int denied = _allRows.Count(r => r.Event is "exec_denied" || r.Event == "error");
        int errors = _allRows.Count(r => r.Event == "error" || r.Event.Contains("harness_denied", StringComparison.OrdinalIgnoreCase));
        StatsText = $"记录 {total} · 会话 {sessions} · 作业 {jobs} · 拒绝/错误 {denied}";
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void Export()
    {
        if (_service is null)
        {
            return;
        }
        IReadOnlyList<AuditLogRow> filtered = AuditLogReader.Filter(_allRows, SearchText, SelectedCategory);
        // P1-05：导出到独立 exports 子目录，文件名含毫秒+随机后缀避免同秒覆盖；枚举/校验统一排除 export
        string exportDir = Path.Combine(_service.AuditDirectory, "exports");
        string path = Path.Combine(exportDir, $"agent-controller-export-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Join("\n", filtered.Select(r => r.RawJson)) + "\n", new UTF8Encoding(false));
            _toast.Show($"已导出 {filtered.Count} 条到 exports\\{Path.GetFileName(path)}（不包含 Token/密钥/输出全文）", ToastKind.Success, 3200);
        }
        catch (Exception ex)
        {
            _toast.Show($"导出失败：{ex.Message}", ToastKind.Warning);
        }
    }

    private void OpenFolder()
    {
        if (_service is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(_service.AuditDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _service.AuditDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast.Show($"无法打开审计目录：{ex.Message}", ToastKind.Warning);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        if (_service is not null)
        {
            _service.EventPublished -= OnEventPublished;
            _service.StateChanged -= OnStateChanged;
        }
    }
}
