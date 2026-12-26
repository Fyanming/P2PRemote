using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class ShellView : UserControl
{
    private ShellViewModel? _vm;

    public ShellView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var root = Content as FrameworkElement;
        if (root is not null)
        {
            root.Opacity = 0;
            var tt = new TranslateTransform(0, 6);
            root.RenderTransform = tt;
            var duration = TimeSpan.FromMilliseconds(200);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, duration) { EasingFunction = ease });
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = DataContext as ShellViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentPage))
        {
            AnimatePage();
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsAccountMenuOpen) && _vm is not null)
        {
            AnimateAccountMenu(_vm.IsAccountMenuOpen);
        }
    }

    private void AnimatePage()
    {
        var tt = new TranslateTransform(0, 8);
        PageContent.RenderTransform = tt;
        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PageContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, duration) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = ease });
    }

    private void AnimateAccountMenu(bool open)
    {
        if (!open)
        {
            return;
        }
        var tt = new TranslateTransform(0, -6);
        AccountMenu.RenderTransformOrigin = new Point(1, 0);
        AccountMenu.RenderTransform = new TransformGroup
        {
            Children = { new ScaleTransform(0.97, 0.97), tt },
        };
        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AccountMenu.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, duration) { EasingFunction = ease });
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            var window = Window.GetWindow(this);
            if (window is not null)
            {
                window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                Window.GetWindow(this)?.DragMove();
            }
            catch
            {
            }
        }
    }

    private void AccountBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.CloseAccountMenuCommand.Execute(null);
        }
    }
}
