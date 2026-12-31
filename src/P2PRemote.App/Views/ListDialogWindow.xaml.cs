using System.Collections.ObjectModel;
using System.Windows;
using P2PRemote.App.Infrastructure;

namespace P2PRemote.App.Views;

public sealed class ListDialogRow
{
    public required string Title { get; init; }
    public string Detail { get; init; } = string.Empty;
    public string TimeText { get; init; } = string.Empty;
    public bool Unread { get; init; }
}

public sealed class ListDialogViewModel : ObservableObject
{
    private string _sourceText = string.Empty;
    private string _footerText = string.Empty;

    public ListDialogViewModel(string title)
    {
        Title = title;
        CloseCommand = new RelayCommand(() => OnClose?.Invoke());
        FooterCommand = new RelayCommand(() => FooterAction?.Invoke());
    }

    public string Title { get; }
    public ObservableCollection<ListDialogRow> Rows { get; } = new();
    public RelayCommand CloseCommand { get; }
    public RelayCommand FooterCommand { get; }

    public Action? OnClose { get; set; }
    public Action? FooterAction { get; set; }

    /// <summary>数据来源徽标（如 “服务端” / “本机（离线）”），为空不显示。</summary>
    public string SourceText
    {
        get => _sourceText;
        set { if (SetProperty(ref _sourceText, value)) { OnPropertyChanged(nameof(HasSource)); } }
    }

    public string FooterText
    {
        get => _footerText;
        set => SetProperty(ref _footerText, value);
    }

    public string FooterButtonText { get; set; } = string.Empty;
    public bool HasFooter => !string.IsNullOrEmpty(FooterButtonText);
    public bool HasSource => !string.IsNullOrEmpty(SourceText);
}

public partial class ListDialogWindow : Window
{
    public ListDialogWindow(ListDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Vm = viewModel;
        viewModel.OnClose = Close;
        Owner = Application.Current?.MainWindow;
    }

    public ListDialogViewModel Vm { get; }

    /// <summary>便捷打开：填充内容并显示（非模态）。</summary>
    public static void ShowList(
        string title,
        IEnumerable<ListDialogRow> rows,
        string source,
        string? footerText = null,
        string? footerButtonText = null,
        Action? footerAction = null)
    {
        var vm = new ListDialogViewModel(title)
        {
            SourceText = source,
            FooterText = footerText ?? string.Empty,
            FooterButtonText = footerButtonText ?? string.Empty,
            FooterAction = footerAction,
        };
        foreach (var row in rows)
        {
            vm.Rows.Add(row);
        }
        var window = new ListDialogWindow(vm);
        window.Show();
    }
}
