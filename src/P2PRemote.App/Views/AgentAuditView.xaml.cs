using System.Windows;
using System.Windows.Controls;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class AgentAuditView : UserControl
{
    public AgentAuditView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is AgentAuditViewModel vm)
            {
                vm.Refresh();
            }
        };
    }
}
