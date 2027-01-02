using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using P2PRemote.App.ViewModels;

namespace P2PRemote.App.Views;

public partial class DevicesView : UserControl
{
    private DevicesViewModel? _vm;

    public DevicesView()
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
            var tt = new TranslateTransform(0, 8);
            root.RenderTransform = tt;
            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = ease });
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
        _vm = DataContext as DevicesViewModel;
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
        switch (e.PropertyName)
        {
            case nameof(DevicesViewModel.IsConnectDialogOpen) when _vm.IsConnectDialogOpen:
                AnimateConnectDialog();
                break;
            case nameof(DevicesViewModel.IsTerminalOpen) when _vm.IsTerminalOpen:
                TerminalMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
                TerminalPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
                break;
            case nameof(DevicesViewModel.IsFileDrawerOpen) when _vm.IsFileDrawerOpen:
                DrawerMove.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
                FileDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));
                break;
        }
    }

    private void AnimateConnectDialog()
    {
        var duration = TimeSpan.FromMilliseconds(280);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ConnectMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = ease });
        ConnectScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, duration) { EasingFunction = ease });
        ConnectScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, duration) { EasingFunction = ease });
        ConnectDialog.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    /// <summary>点击设备操作弹层遮罩关闭（保留输入内容）。</summary>
    private void OnDeviceOpsBackdropMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.IsDeviceOpsOpen = false;
        }
    }

    /// <summary>卡片「更多」菜单打开时右对齐到按钮（固定 -170 偏移在不同卡片宽度下会错位）。</summary>
    private void OnMoreMenuOpened(object? sender, EventArgs e)
    {
        if (MoreMenuPopup.Child is Border border && MoreMenuToggle.ActualWidth > 0)
        {
            double totalWidth = border.ActualWidth + border.Margin.Left + border.Margin.Right;
            MoreMenuPopup.HorizontalOffset = MoreMenuToggle.ActualWidth - totalWidth;
            MoreMenuPopup.VerticalOffset = -4;
        }
    }
}
