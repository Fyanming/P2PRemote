using System.Collections.ObjectModel;
using System.Windows;
using P2PRemote.App.Infrastructure;

namespace P2PRemote.App.Services;

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error,
}

public sealed class ToastItem : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public required string Message { get; init; }
    public ToastKind Kind { get; init; }
    public string Icon => Kind switch
    {
        ToastKind.Success => "✓",
        ToastKind.Warning => "!",
        ToastKind.Error => "✕",
        _ => "i",
    };
}

public sealed class ToastService
{
    public ObservableCollection<ToastItem> Items { get; } = new();

    public void Show(string message, ToastKind kind = ToastKind.Info, int durationMs = 2600)
    {
        void Add()
        {
            var item = new ToastItem { Message = message, Kind = kind };
            Items.Add(item);
            while (Items.Count > 4)
            {
                Items.RemoveAt(0);
            }
            _ = DismissLaterAsync(item, durationMs);
        }

        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(Add);
        }
        else
        {
            Add();
        }
    }

    private async Task DismissLaterAsync(ToastItem item, int durationMs)
    {
        await Task.Delay(durationMs).ConfigureAwait(false);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => Items.Remove(item));
        }
        else
        {
            Items.Remove(item);
        }
    }
}
