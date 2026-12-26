using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace P2PRemote.Host;

public partial class HostChoiceDialog : Window
{
    public HostChoiceDialog(string title, string message, string confirmText, string? listItems = null, bool danger = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (!string.IsNullOrWhiteSpace(listItems))
        {
            ListBorder.Visibility = Visibility.Visible;
            ListText.Text = listItems;
        }
        if (danger)
        {
            ConfirmButton.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
        }
        Loaded += (_, _) => CancelButton.Focus();
    }

    public static bool Show(Window? owner, string title, string message, string confirmText, string? listItems = null, bool danger = false)
    {
        var window = new HostChoiceDialog(title, message, confirmText, listItems, danger);
        if (owner is { IsVisible: true })
        {
            window.Owner = owner;
        }
        return window.ShowDialog() == true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
