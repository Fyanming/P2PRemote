using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class LoginView : UserControl
{
    private LoginViewModel? _vm;
    private bool _hadUsernameError;
    private bool _hadPasswordError;

    public LoginView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var root = Content as FrameworkElement;
        if (root is not null)
        {
            root.Opacity = 0;
            var tt = new TranslateTransform(0, 10);
            root.RenderTransform = tt;
            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration) { EasingFunction = ease });
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
        _vm = DataContext as LoginViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }
        if (e.PropertyName == nameof(LoginViewModel.HasUsernameError))
        {
            if (_vm.HasUsernameError && !_hadUsernameError)
            {
                Shake(UsernameShake);
            }
            _hadUsernameError = _vm.HasUsernameError;
        }
        else if (e.PropertyName == nameof(LoginViewModel.HasPasswordError))
        {
            if (_vm.HasPasswordError && !_hadPasswordError)
            {
                Shake(PasswordShake);
            }
            _hadPasswordError = _vm.HasPasswordError;
        }
    }

    private static void Shake(TranslateTransform transform)
    {
        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(300),
        };
        (double, int)[] keys = { (0, 0), (-6, 60), (6, 120), (-4, 180), (4, 225), (0, 300) };
        foreach (var (value, ms) in keys)
        {
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
        }
        transform.BeginAnimation(TranslateTransform.XProperty, animation);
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
}
