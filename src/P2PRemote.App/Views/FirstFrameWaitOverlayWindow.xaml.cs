using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

/// <summary>
/// 首帧等待覆盖窗口：独立 owned 透明顶层窗口，覆盖 RemoteWindow 的 VideoArea，
/// 位于原生视频子窗口之上（规避 WPF airspace）；首帧 Present 后 240ms Opacity 淡出。
/// </summary>
public partial class FirstFrameWaitOverlayWindow : Window
{
    private bool _closed;
    private bool _fadeStarted;
    private bool _spinnerStarted;

    public FirstFrameWaitOverlayWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public bool IsClosed => _closed;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            StartSpinner();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        StopSpinner();
    }

    private void StartSpinner()
    {
        if (_spinnerStarted)
        {
            return;
        }
        _spinnerStarted = true;
        var animation = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopSpinner()
    {
        if (!_spinnerStarted)
        {
            return;
        }
        _spinnerStarted = false;
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    /// <summary>开始 240ms 淡出（--dur-panel / EaseOut）；减少动效时直接完成。</summary>
    public void BeginFade(Action completed)
    {
        if (_closed)
        {
            completed();
            return;
        }
        if (_fadeStarted)
        {
            return;
        }
        _fadeStarted = true;
        IsHitTestVisible = false;
        StopSpinner();
        if (!SystemParameters.ClientAreaAnimation)
        {
            Opacity = 0;
            completed();
            return;
        }
        var animation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        animation.Completed += (_, _) =>
        {
            if (!_closed)
            {
                completed();
            }
        };
        BeginAnimation(OpacityProperty, animation);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is FirstFrameWaitViewModel wait && wait.CancelCommand.CanExecute(null))
        {
            e.Handled = true;
            wait.CancelCommand.Execute(null);
        }
    }
}
