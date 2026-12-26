using System.Collections.ObjectModel;
using System.Windows;
using P2PRemote.Agent;
using P2PRemote.App.Infrastructure;
using P2PRemote.Session.Auth;

namespace P2PRemote.App.Views;

public sealed class HarnessDeviceOption : ObservableObject
{
    private bool _isSelected;
    public required string DeviceId { get; init; }
    public required string DisplayName { get; init; }
    public bool IsCurrent { get; init; }
    public string DeviceCodeText => $"{DeviceId[..3]} {DeviceId[3..6]} {DeviceId[6..]}";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Harness 首次接入授权弹窗（UI §5.6）：默认焦点拒绝；Esc/关闭=拒绝；勾选允许设备范围。</summary>
public partial class HarnessApprovalWindow : Window
{
    private readonly ObservableCollection<HarnessDeviceOption> _devices;

    public HarnessApprovalWindow(HarnessApprovalRequest request, IReadOnlyList<DeviceInfo> devices, string currentDeviceId, IReadOnlyList<string> globallyAllowed)
    {
        InitializeComponent();
        HarnessApprovalRequest = request;
        ProcessNameText.Text = string.IsNullOrEmpty(request.Process.ProcessName) ? "unknown" : request.Process.ProcessName;
        string path = string.IsNullOrEmpty(request.Process.ExecutablePath) ? "（无法解析可执行路径）" : request.Process.ExecutablePath;
        ProcessPathText.Text = $"{path} · PID {request.Process.Pid}";
        RequestTimeText.Text = request.RequestedAt.ToLocalTime().ToString("HH:mm:ss");
        TokenFingerprintText.Text = $"Token 指纹 {HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint)}";
        var options = new List<HarnessDeviceOption>();
        foreach (DeviceInfo d in devices)
        {
            bool isCurrent = string.Equals(d.DeviceId, currentDeviceId, StringComparison.Ordinal);
            options.Add(new HarnessDeviceOption
            {
                DeviceId = d.DeviceId,
                DisplayName = isCurrent ? $"本机设备 {FormatTail(d.DeviceId)}" : $"同账号设备 {FormatTail(d.DeviceId)}",
                IsCurrent = isCurrent,
                IsSelected = !isCurrent && globallyAllowed.Contains(d.DeviceId, StringComparer.Ordinal),
            });
        }
        if (options.All(o => !o.IsSelected))
        {
            HarnessDeviceOption? first = options.FirstOrDefault(o => !o.IsCurrent) ?? options.FirstOrDefault();
            if (first is not null)
            {
                first.IsSelected = true;
            }
        }
        _devices = new ObservableCollection<HarnessDeviceOption>(options);
        DevicesList.ItemsSource = _devices;
        EmptyDevicesText.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (HarnessDeviceOption option in _devices)
        {
            option.PropertyChanged += (_, _) => UpdateCount();
        }
        UpdateCount();
        Loaded += (_, _) => RejectButton.Focus();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
    }

    public HarnessApprovalRequest HarnessApprovalRequest { get; }

    public IReadOnlyList<string> SelectedDeviceIds =>
        _devices.Where(d => d.IsSelected).Select(d => d.DeviceId).ToList();

    private void UpdateCount()
    {
        DeviceCountText.Text = $"已选 {_devices.Count(d => d.IsSelected)} / {_devices.Count} 台";
    }

    private static string FormatTail(string id) => id.Length >= 4 ? "…" + id[^4..] : id;

    private void Allow_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Reject_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
