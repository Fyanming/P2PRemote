using System.Windows;
using System.Windows.Media;

namespace P2PRemote.App.Views;

/// <summary>统一二次确认弹窗（启用/停用/轮换 Token/撤销 Harness 等破坏性或安全相关操作）。</summary>
public partial class ConfirmDialogWindow : Window
{
    public ConfirmDialogWindow(string title, string message, string confirmText, string? listItems = null, bool danger = false, string? cancelText = null)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (!string.IsNullOrEmpty(cancelText))
        {
            CancelButton.Content = cancelText;
        }
        if (!string.IsNullOrWhiteSpace(listItems))
        {
            ListBoxBorder.Visibility = Visibility.Visible;
            ListText.Text = listItems;
        }
        if (danger)
        {
            ConfirmButton.Style = (Style)FindResource("BtnDanger");
        }
        Loaded += (_, _) => CancelButton.Focus();
    }

    public bool Confirmed { get; private set; }

    public static bool Show(Window? owner, string title, string message, string confirmText, string? listItems = null, bool danger = false, string? cancelText = null)
    {
        var window = new ConfirmDialogWindow(title, message, confirmText, listItems, danger, cancelText);
        if (owner is { IsVisible: true } && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }
        return window.ShowDialog() == true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
        Close();
    }
}
