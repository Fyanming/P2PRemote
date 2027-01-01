using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace P2PRemote.App.Host;

public partial class ApprovalWindow : Window, INotifyPropertyChanged
{
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenRegistration _ctRegistration;
    private int _remainingSeconds;
    private string _countdownText = string.Empty;
    private bool _closedByTimer;

    public ApprovalWindow(string title, string message, TimeSpan timeout, CancellationToken ct)
    {
        InitializeComponent();
        Services.AppIcon.ApplyToWindow(this);
        Title = title;
        Message = message;
        _remainingSeconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        CountdownText = $"将在 {_remainingSeconds} 秒后自动拒绝";
        DataContext = this;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTick;
        _ctRegistration = ct.Register(() => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsLoaded)
            {
                Approved = false;
                _closedByTimer = true;
                Close();
            }
        })));
        Loaded += (_, _) =>
        {
            _timer.Start();
            // 确保交互会话中 Ask 弹窗可见（即使主窗口最小化到托盘或未激活也置顶并抢焦点）。
            try
            {
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                Topmost = true;
                Activate();
                Focus();
            }
            catch
            {
            }
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _ctRegistration.Dispose();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Message { get; }
    public bool Approved { get; private set; }

    public string CountdownText
    {
        get => _countdownText;
        private set
        {
            _countdownText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountdownText)));
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            _timer.Stop();
            Approved = false;
            _closedByTimer = true;
            Close();
            return;
        }
        CountdownText = $"将在 {_remainingSeconds} 秒后自动拒绝";
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        Approved = true;
        Close();
    }

    private void Reject_Click(object sender, RoutedEventArgs e)
    {
        Approved = false;
        Close();
    }

    public bool ClosedByTimeout => _closedByTimer;
}
