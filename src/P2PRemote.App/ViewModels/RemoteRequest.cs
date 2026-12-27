using P2PRemote.App.Models;

namespace P2PRemote.App.ViewModels;

public sealed class RemoteRequest
{
    public required DeviceModel Device { get; init; }
    public string? ConnectionPassword { get; init; }
    public bool IsViewOnly { get; init; }
    public bool IsAssist { get; init; }

    /// <summary>连接结果回写设备在线状态（Online 仅连接成功；Offline 仅服务端明确判定离线）。</summary>
    public Action<string, DevicePresence>? ReportDevicePresence { get; init; }
}
