using System.Windows;

namespace P2PRemote.Host;

public partial class HostAuditWindow : Window
{
    public HostAuditWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is HostAuditViewModel vm)
            {
                vm.Refresh();
            }
        };
    }
}
