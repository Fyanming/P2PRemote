using P2PRemote.App.Models;

namespace P2PRemote.App.ViewModels;

public sealed class RemoteRequest
{
    public required DeviceModel Device { get; init; }
    public string? ConnectionPassword { get; init; }
    public bool IsViewOnly { get; init; }
    public bool IsAssist { get; init; }
    public Action<string, bool>? ReportDevicePresence { get; init; }
}
