using System.Windows;
using System.Windows.Controls;

namespace P2PRemote.App.Infrastructure;

/// <summary>PasswordBox 不支持直接绑定 Password，这里用附加属性保持与 ViewModel 双向同步。</summary>
public static class PasswordBoxHelper
{
    public static readonly DependencyProperty BoundPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BoundPassword",
            typeof(string),
            typeof(PasswordBoxHelper),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

    private static readonly DependencyProperty IsSyncProperty =
        DependencyProperty.RegisterAttached("IsSync", typeof(bool), typeof(PasswordBoxHelper), new PropertyMetadata(false));

    public static string GetBoundPassword(DependencyObject obj) => (string)obj.GetValue(BoundPasswordProperty);

    public static void SetBoundPassword(DependencyObject obj, string value) => obj.SetValue(BoundPasswordProperty, value);

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box)
        {
            return;
        }
        box.PasswordChanged -= OnPasswordChanged;
        if (!(bool)box.GetValue(IsSyncProperty))
        {
            box.Password = e.NewValue as string ?? string.Empty;
        }
        box.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox box)
        {
            return;
        }
        box.SetValue(IsSyncProperty, true);
        SetBoundPassword(box, box.Password);
        box.SetValue(IsSyncProperty, false);
    }
}
