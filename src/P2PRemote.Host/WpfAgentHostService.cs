using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;
using P2PRemote.Crypto;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Host;
using P2PRemote.Session.Security;
using P2PRemote.Transport;

namespace P2PRemote.Host;

/// <summary>WPF 被控端可见性跟踪器：把可见指示变化转发给悬浮指示条/托盘。</summary>
public sealed class WpfHostVisibility : HostVisibilityTracker
{
    public event Action<string>? Changed;

    protected override void OnChanged(string message)
    {
        try
        {
            Changed?.Invoke(message);
        }
        catch
        {
        }
    }
}

/// <summary>WPF 本机逐条确认实现（AgentConfirmWindow；默认拒绝/超时拒绝/关闭=拒绝；危险与管理员命令两步二次确认）。</summary>
public sealed class WpfHostConfirmPrompt : IHostConfirmPrompt
{
    public Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct)
        => ShowAsync(() => new AgentConfirmWindow(request, null), ct);

    public Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct)
        => ShowAsync(() => new AgentConfirmWindow(null, request), ct);

    private static Task<HostConfirmDecision> ShowAsync(Func<AgentConfirmWindow> factory, CancellationToken ct)
    {
        Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.FromResult(HostConfirmDecision.Rejected);
        }
        var tcs = new TaskCompletionSource<HostConfirmDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(HostConfirmDecision.TimedOut);
        }
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetResult(HostConfirmDecision.TimedOut);
                return;
            }
            AgentConfirmWindow window = factory();
            using CancellationTokenRegistration reg = ct.Register(() =>
                dispatcher.BeginInvoke(new Action(window.MarkTimedOut)));
            try
            {
                window.ShowDialog();
                tcs.TrySetResult(window.Decision);
            }
            catch
            {
                tcs.TrySetResult(ct.IsCancellationRequested ? HostConfirmDecision.TimedOut : HostConfirmDecision.Rejected);
            }
        }));
        return tcs.Task;
    }
}

