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
    // P1-03/P1-12：全局串行化确认弹窗，避免多会话/管理员+命令确认嵌套叠窗导致误操作
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public Task<HostConfirmDecision> RequestConfirmationAsync(HostConfirmRequest request, CancellationToken ct)
        => ShowAsync(() => new AgentConfirmWindow(request, null), ct);

    public Task<HostConfirmDecision> RequestAdminModeConfirmationAsync(HostAdminConfirmRequest request, CancellationToken ct)
        => ShowAsync(() => new AgentConfirmWindow(null, request), ct);

    private async Task<HostConfirmDecision> ShowAsync(Func<AgentConfirmWindow> factory, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await _dialogGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            return await ShowCoreAsync(factory, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return HostConfirmDecision.TimedOut;
        }
        finally
        {
            if (acquired)
            {
                _dialogGate.Release();
            }
        }
    }

    private static Task<HostConfirmDecision> ShowCoreAsync(Func<AgentConfirmWindow> factory, CancellationToken ct)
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
            // P1-12：设置 Owner（主窗口可见时），避免多屏/托盘场景弹到非预期屏幕
            if (System.Windows.Application.Current?.MainWindow is { IsVisible: true } owner && !ReferenceEquals(owner, window))
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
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

