using System.Windows;

namespace P2PRemote.Host;

public partial class AgentHostSettingsWindow : Window
{
    private AgentHostSettingsViewModel? _vm;

    public AgentHostSettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.OpenAuditRequested -= OpenAudit;
            }
            // 保存事件引用
            if (DataContext is AgentHostSettingsViewModel vm)
            {
                _vm = vm;
                vm.OpenAuditRequested += OpenAudit;
            }
        };
        Loaded += (_, _) =>
        {
            _vm?.Refresh();
        };
        Closed += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.OpenAuditRequested -= OpenAudit;
                _vm = null;
            }
        };
    }

    private void OpenAudit()
    {
        if (DataContext is not AgentHostSettingsViewModel vm || vm.Service is null)
        {
            return;
        }
        var window = new HostAuditWindow
        {
            DataContext = new HostAuditViewModel(vm.Service),
            Owner = this,
        };
        window.Show();
    }
}
