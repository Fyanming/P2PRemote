using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using P2PRemote.App.ViewModels;
using P2PRemote.Session;

namespace P2PRemote.App.Views;

/// <summary>
/// 首帧等待覆盖窗口：独立 owned 透明顶层窗口，覆盖 RemoteWindow 的 VideoArea，
/// 位于原生视频子窗口之上（规避 WPF airspace）；首帧 Present 后 240ms Opacity 淡出。
/// 承担键盘可达（Tab/Esc）、屏幕阅读器 live region 与减少动效降级。
/// </summary>
public partial class FirstFrameWaitOverlayWindow : Window
{
    private bool _closed;
    private bool _fadeStarted;
    private bool _spinnerStarted;
    private FirstFrameWaitViewModel? _waitVm;
    private string _lastStageText = string.Empty;
    private bool _lastSlowHint;
    private bool _lastTimedOut;
    private UIElement? _pendingLiveRegion;

    public FirstFrameWaitOverlayWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
        IsVisibleChanged += (_, _) => FlushPendingLiveRegion();
    }

    public bool IsClosed => _closed;

    /// <summary>owner 主动关闭时置真，允许覆盖层随之关闭；默认 false 时用户 Alt+F4 会转发给主远控窗口（FFW-01）。</summary>
    public bool AllowClose { get; set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!e.Cancel && ShouldForwardCloseToOwner())
        {
            e.Cancel = true;
            var owner = Owner as Window;
            if (owner is not null)
            {
                Dispatcher.BeginInvoke(new Action(() => ForwardCloseToOwner(owner)), DispatcherPriority.Normal);
            }
        }
        base.OnClosing(e);
    }

    private bool ShouldForwardCloseToOwner()
    {
        if (Owner is not Window owner)
        {
            return false;
        }
        var app = Application.Current;
        bool shuttingDown = app is not null && (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished);
        return ShouldForwardOverlayClose(AllowClose, _closed, shuttingDown, owner.IsLoaded);
    }

    /// <summary>Alt+F4（外部关闭覆盖层）时是否应拦截并转发给主远控窗口（FFW-01）。</summary>
    internal static bool ShouldForwardOverlayClose(bool allowClose, bool closed, bool shuttingDown, bool ownerLoaded)
        => !allowClose && !closed && !shuttingDown && ownerLoaded;

    private void ForwardCloseToOwner(Window owner)
    {
        if (_closed || AllowClose || !owner.IsVisible)
        {
            return;
        }
        // 等待/超时态：走与等待层“取消/关闭”一致的语义；Fading 或命令不可用：直接关闭主远控窗口。
        if (DataContext is FirstFrameWaitViewModel wait && wait.IsVisible && !wait.IsFading && wait.CancelCommand.CanExecute(null))
        {
            wait.CancelCommand.Execute(null);
        }
        if (!_closed && !AllowClose && owner.IsVisible)
        {
            owner.Close();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _waitVm = DataContext as FirstFrameWaitViewModel;
        if (_waitVm is not null)
        {
            _waitVm.PropertyChanged += OnWaitViewModelPropertyChanged;
            _lastStageText = _waitVm.StageText;
            _lastSlowHint = _waitVm.ShowSlowHint;
            _lastTimedOut = _waitVm.IsTimedOut;
            if (!_waitVm.ReducedMotion)
            {
                StartSpinner();
            }
            if (_waitVm.State is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut)
            {
                RaiseLiveRegion(StageTextBlock);
            }
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        if (_waitVm is not null)
        {
            _waitVm.PropertyChanged -= OnWaitViewModelPropertyChanged;
            _waitVm = null;
        }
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

    /// <summary>开始 240ms 淡出（--dur-panel / EaseOut）；减少动效时直接完成。淡出期间旋转继续（S8）。</summary>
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
        bool reducedMotion = _waitVm?.ReducedMotion ?? !SystemParameters.ClientAreaAnimation;
        if (reducedMotion)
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

    /// <summary>聚焦当前状态的主操作按钮：等待态=取消；超时态=继续等待。</summary>
    public bool FocusDefaultButton()
    {
        if (_closed)
        {
            return false;
        }
        Button? target = DataContext is FirstFrameWaitViewModel wait && wait.IsTimedOut
            ? ContinueButton
            : CancelButton;
        if (!target.IsVisible || !target.IsEnabled)
        {
            return false;
        }
        target.Focus();
        Keyboard.Focus(target);
        return true;
    }

    private void OnWaitViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_waitVm is null)
        {
            return;
        }
        if (e.PropertyName == nameof(FirstFrameWaitViewModel.StageText))
        {
            string stage = _waitVm.StageText;
            if (stage != _lastStageText)
            {
                _lastStageText = stage;
                if (_waitVm.State is FirstFrameWaitState.Connecting or FirstFrameWaitState.WaitingFirstFrame or FirstFrameWaitState.TimedOut)
                {
                    RaiseLiveRegion(StageTextBlock);
                }
            }
        }
        else if (e.PropertyName == nameof(FirstFrameWaitViewModel.ShowSlowHint))
        {
            bool slow = _waitVm.ShowSlowHint;
            if (slow && !_lastSlowHint && !_waitVm.IsTimedOut)
            {
                RaiseLiveRegion(SlowHintTitleText);
            }
            _lastSlowHint = slow;
        }
        else if (e.PropertyName == nameof(FirstFrameWaitViewModel.IsTimedOut))
        {
            bool timedOut = _waitVm.IsTimedOut;
            if (timedOut && !_lastTimedOut)
            {
                RaiseLiveRegion(TimeoutTitleText);
            }
            _lastTimedOut = timedOut;
        }
    }

    private void RaiseLiveRegion(UIElement element)
    {
        // 延后到布局/可见性更新后再触发，确保 UIA peer 已挂接且元素处于可见状态。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed)
            {
                return;
            }
            if (!IsVisible || !element.IsVisible)
            {
                // 窗口最小化/隐藏期间不丢弃：恢复可见后补发（FFW-02）。
                _pendingLiveRegion = element;
                return;
            }
            RaiseLiveRegionCore(element);
        }), DispatcherPriority.Loaded);
    }

    private void FlushPendingLiveRegion()
    {
        if (!IsVisible || _closed || _pendingLiveRegion is not { } element)
        {
            return;
        }
        _pendingLiveRegion = null;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed)
            {
                return;
            }
            if (!IsVisible || !element.IsVisible)
            {
                _pendingLiveRegion ??= element;
                return;
            }
            RaiseLiveRegionCore(element);
        }), DispatcherPriority.Loaded);
    }

    private static void RaiseLiveRegionCore(UIElement element)
    {
        var peer = UIElementAutomationPeer.FromElement(element) ?? UIElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not FirstFrameWaitViewModel wait || wait.IsFading || !wait.IsVisible)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (wait.CancelCommand.CanExecute(null))
            {
                e.Handled = true;
                wait.CancelCommand.Execute(null);
            }
            return;
        }
        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            FocusNext(wait, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        }
    }

    private void FocusNext(FirstFrameWaitViewModel wait, bool reverse)
    {
        Button[] order = wait.IsTimedOut
            ? new[] { ContinueButton, RetryButton }
            : new[] { CancelButton };
        if (order.Length == 0)
        {
            return;
        }
        var focused = Keyboard.FocusedElement as Button;
        int current = Array.IndexOf(order, focused);
        int next = reverse
            ? (current <= 0 ? order.Length - 1 : current - 1)
            : (current + 1) % order.Length;
        Button target = order[next];
        if (!target.IsEnabled)
        {
            next = reverse ? (next - 1 + order.Length) % order.Length : (next + 1) % order.Length;
            target = order[next];
        }
        target.Focus();
        Keyboard.Focus(target);
    }
}
