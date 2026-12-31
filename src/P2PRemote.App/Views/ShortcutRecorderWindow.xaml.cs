using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;

namespace P2PRemote.App.Views;

public sealed class ShortcutRecorderViewModel : ObservableObject
{
    private string _gestureText = string.Empty;
    private string? _conflictAction;
    private string _invalidHint = string.Empty;

    public ShortcutRecorderViewModel(string actionName, string? currentGesture, Func<string, string?> findConflict, Action resetDefault)
    {
        ActionName = actionName;
        _gestureText = currentGesture ?? string.Empty;
        FindConflict = findConflict;
        ResetDefaultCommand = new RelayCommand(() => { resetDefault(); CloseWith(null); });
        CancelCommand = new RelayCommand(() => CloseWith(null));
        Refresh();
    }

    public string ActionName { get; }
    public Func<string, string?> FindConflict { get; }
    public RelayCommand ResetDefaultCommand { get; }
    public RelayCommand CancelCommand { get; }

    public Action<ShortcutGesture?>? OnResult { get; set; }
    public Action? OnClose { get; set; }

    public string GestureText
    {
        get => _gestureText;
        private set { if (SetProperty(ref _gestureText, value)) { Refresh(); } }
    }

    public string? ConflictAction
    {
        get => _conflictAction;
        private set { if (SetProperty(ref _conflictAction, value)) { OnPropertyChanged(nameof(HasConflict)); OnPropertyChanged(nameof(ConflictText)); } }
    }

    public bool HasGesture => !string.IsNullOrEmpty(GestureText);
    public bool HasConflict => ConflictAction is not null;
    public string ConflictText => ConflictAction is null ? string.Empty : $"该组合键已被「{ConflictAction}」占用，请换一个组合键。";
    public bool HasInvalidHint => !string.IsNullOrEmpty(InvalidHint);
    public string InvalidHint => _invalidHint;

    public ObservableCollection<string> GestureKeys { get; } = new();

    /// <summary>按键处理返回 true 表示已处理（Esc 取消 / 组合键捕获）。</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CloseWith(null);
            e.Handled = true;
            return true;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            // 仅修饰键：实时预览但不提交。
            var preview = new ShortcutGesture(
                Keyboard.Modifiers.HasFlag(ModifierKeys.Control),
                Keyboard.Modifiers.HasFlag(ModifierKeys.Alt),
                Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
                Keyboard.Modifiers.HasFlag(ModifierKeys.Windows),
                string.Empty);
            if (preview.Ctrl || preview.Alt || preview.Shift || preview.Win)
            {
                SetPreview(preview, $"继续按下主键（已捕获 {(preview.Ctrl ? "Ctrl " : "")}{(preview.Alt ? "Alt " : "")}{(preview.Shift ? "Shift " : "")}{(preview.Win ? "Win" : "")}）");
            }
            e.Handled = true;
            return true;
        }
        var gesture = new ShortcutGesture(
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control),
            Keyboard.Modifiers.HasFlag(ModifierKeys.Alt),
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
            Keyboard.Modifiers.HasFlag(ModifierKeys.Windows),
            key.ToString());
        GestureText = gesture.Serialize();
        ConflictAction = FindConflict(GestureText);
        if (ConflictAction is not null)
        {
            // 冲突时不提交，等待用户换键或取消。
            e.Handled = true;
            return true;
        }
        if (!gesture.IsValid)
        {
            _invalidHint = string.Empty;
            OnPropertyChanged(nameof(HasInvalidHint));
            OnPropertyChanged(nameof(InvalidHint));
            e.Handled = true;
            return true;
        }
        CloseWith(gesture);
        e.Handled = true;
        return true;
    }

    private void SetPreview(ShortcutGesture gesture, string hint)
    {
        _invalidHint = hint;
        OnPropertyChanged(nameof(HasInvalidHint));
        OnPropertyChanged(nameof(InvalidHint));
        GestureKeys.Clear();
        foreach (string part in gesture.Serialize().Split('+'))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                GestureKeys.Add(part);
            }
        }
        OnPropertyChanged(nameof(GestureKeys));
        OnPropertyChanged(nameof(HasGesture));
    }

    private void Refresh()
    {
        ConflictAction = string.IsNullOrEmpty(GestureText) ? null : FindConflict(GestureText);
        _invalidHint = string.Empty;
        OnPropertyChanged(nameof(HasInvalidHint));
        OnPropertyChanged(nameof(InvalidHint));
        GestureKeys.Clear();
        foreach (string part in GestureText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            GestureKeys.Add(part);
        }
        OnPropertyChanged(nameof(GestureKeys));
        OnPropertyChanged(nameof(HasGesture));
    }

    private void CloseWith(ShortcutGesture? result)
    {
        OnResult?.Invoke(result);
        OnClose?.Invoke();
    }
}

public partial class ShortcutRecorderWindow : Window
{
    public ShortcutRecorderWindow(ShortcutRecorderViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Vm = viewModel;
        viewModel.OnClose = () =>
        {
            DialogResult = viewModel.HasGesture && !viewModel.HasConflict;
            Close();
        };
        Owner = Application.Current?.MainWindow;
    }

    public ShortcutRecorderViewModel Vm { get; }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Vm.HandleKey(e);
    }
}
