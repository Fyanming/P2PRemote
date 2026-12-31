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

    /// <summary>本窗口来自更新后 resume.bin 恢复：宽限期内连接失败自动多次重试。</summary>
    public bool ResumeAfterUpdate { get; init; }

    /// <summary>更新恢复宽限截止时间（Unix 毫秒，切换时刻 + 180s）。</summary>
    public long ResumeDeadlineUnixMs { get; init; }

    /// <summary>连接成功且首帧呈现后自动打开文件传输面板（设备卡片“文件传输”入口）。</summary>
    public bool OpenFileTransferOnConnect { get; init; }
}
