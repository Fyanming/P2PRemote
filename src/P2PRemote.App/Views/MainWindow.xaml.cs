using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class MainWindow : Window
{
    private readonly SettingsService? _settings;
    private MainViewModel? _vm;
    private bool _placementApplied;
    private bool _isMaximized;

    public MainWindow() : this(null)
    {
    }

    public MainWindow(SettingsService? settings)
    {
        _settings = settings;
        InitializeComponent();
        AppIcon.ApplyToWindow(this);
        DataContextChanged += OnDataContextChanged;
        SourceInitialized += (_, _) => RestoreInitialPlacement();
        Loaded += (_, _) =>
        {
            if (!_placementApplied)
            {
                RestoreInitialPlacement();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() => MainWindowPlacement.FitToCurrentMonitor(this)), DispatcherPriority.Loaded);
            }
        };
        Closing += (_, _) => SaveWindowPlacement();
        Activated += (_, _) => _vm?.NotifyWindowActivated();
        IsVisibleChanged += (_, _) => _vm?.NotifyWindowVisibility(IsVisible);
        StateChanged += OnWindowStateChanged;
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() => MainWindowPlacement.FitToCurrentMonitor(this)), DispatcherPriority.Loaded);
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
            _vm.NotifyWindowVisibility(IsVisible);
        }
        ApplyViewForCurrentView();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentView))
        {
            ApplyViewForCurrentView();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            _isMaximized = true;
        }
        else if (WindowState == WindowState.Normal)
        {
            _isMaximized = false;
        }
        if (_placementApplied && WindowState != WindowState.Minimized)
        {
            SaveWindowPlacement();
        }
    }

    private void RestoreInitialPlacement()
    {
        if (_placementApplied)
        {
            return;
        }
        var saved = _settings?.Current.Window;
        _placementApplied = MainWindowPlacement.ApplyInitial(this, saved is { Saved: true } ? saved : null);
        if (_placementApplied)
        {
            _isMaximized = WindowState == WindowState.Maximized;
        }
    }

    private void ApplyViewForCurrentView()
    {
        if (_vm?.CurrentView is LoginViewModel)
        {
            Title = MainWindowMetrics.LoginTitle;
        }
        else if (_vm?.CurrentView is ShellViewModel)
        {
            Title = MainWindowMetrics.ShellTitle;
        }
    }

    public void SaveWindowPlacement()
    {
        if (_settings is null || !_placementApplied)
        {
            return;
        }
        bool maximized = WindowState == WindowState.Maximized
            || (WindowState == WindowState.Minimized && _isMaximized);
        MainWindowPlacement.Save(this, _settings.Current.Window, maximized);
        _settings.Save();
    }
}
