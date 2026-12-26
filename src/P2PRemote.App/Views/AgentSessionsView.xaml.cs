using System.Windows;
using System.Windows.Controls;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class AgentSessionsView : UserControl
{
    public AgentSessionsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is AgentSessionsViewModel vm)
        {
            vm.Start();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is AgentSessionsViewModel vm)
        {
            vm.Stop();
        }
    }
}
