using System.ComponentModel;
using System.Windows;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => ApplyViewportForCurrentView(center: true);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentView))
        {
            ApplyViewportForCurrentView(center: true);
        }
    }

    private void ApplyViewportForCurrentView(bool center)
    {
        if (_vm?.CurrentView is LoginViewModel)
        {
            MinWidth = 1040;
            MinHeight = 690;
            Width = 1240;
            Height = 790;
            Title = "P2PRemote · 登录";
        }
        else if (_vm?.CurrentView is ShellViewModel)
        {
            MinWidth = 1000;
            MinHeight = 640;
            Width = 1280;
            Height = 860;
            Title = "P2PRemote";
        }
        if (center && WindowState == WindowState.Normal)
        {
            Left = (SystemParameters.WorkArea.Width - Width) / 2 + SystemParameters.WorkArea.Left;
            Top = (SystemParameters.WorkArea.Height - Height) / 2 + SystemParameters.WorkArea.Top;
        }
    }
}
