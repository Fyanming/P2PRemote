using System.Windows;
using System.Windows.Controls;

namespace P2PRemote.App.Infrastructure;

/// <summary>PasswordBox 不支持直接绑定 Password，这里用附加属性保持与 ViewModel 双向同步。</summary>
public static class PasswordBoxHelper
{
    // 默认值用 null 作哨兵：ViewModel 初始密码通常是 ""，若默认值同为 "" 则绑定赋值不触发变更回调，
    // 导致 PasswordChanged 永不订阅、输入无法写回 ViewModel。回调中统一归一化为 ""。
    public static readonly DependencyProperty BoundPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BoundPassword",
            typeof(string),
            typeof(PasswordBoxHelper),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

    private static readonly DependencyProperty IsSyncingProperty =
        DependencyProperty.RegisterAttached("IsSyncing", typeof(bool), typeof(PasswordBoxHelper), new PropertyMetadata(false));

    private static readonly DependencyProperty IsAttachedProperty =
        DependencyProperty.RegisterAttached("IsAttached", typeof(bool), typeof(PasswordBoxHelper), new PropertyMetadata(false));

    public static string GetBoundPassword(DependencyObject obj) => obj.GetValue(BoundPasswordProperty) as string ?? string.Empty;

    public static void SetBoundPassword(DependencyObject obj, string value) => obj.SetValue(BoundPasswordProperty, value);

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
        {
            return;
        }

        // 只订阅一次 PasswordChanged，后续绑定值变化不重复挂载。
        if (!(bool)box.GetValue(IsAttachedProperty))
        {
            box.PasswordChanged += OnPasswordChanged;
            box.SetValue(IsAttachedProperty, true);
        }

        // 正在从控件写回 ViewModel 时避免反向回写控件，防止光标/内容被覆盖。
        if ((bool)box.GetValue(IsSyncingProperty))
        {
            return;
        }

        string newValue = e.NewValue as string ?? string.Empty;
        if (string.Equals(box.Password, newValue, StringComparison.Ordinal))
        {
            return;
        }

        box.SetValue(IsSyncingProperty, true);
        try
        {
            box.Password = newValue;
        }
        finally
        {
            box.SetValue(IsSyncingProperty, false);
        }
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox box || (bool)box.GetValue(IsSyncingProperty))
        {
            return;
        }

        box.SetValue(IsSyncingProperty, true);
        try
        {
            SetBoundPassword(box, box.Password);
        }
        finally
        {
            box.SetValue(IsSyncingProperty, false);
        }
    }
}
