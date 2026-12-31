using System.Text.Json.Serialization;

namespace P2PRemote.Session.Display;

public static class DisplayActions
{
    public const string GetState = "get_state";
    public const string SetMode = "set_mode";
    public const string SetScale = "set_scale";
    public const string Restore = "restore";
    public const string MonitorOff = "monitor_off";
    public const string VirtualDisplay = "virtual_display";

    /// <summary>枚举被控端显示器列表（display.request / list_monitors → display.result.monitors）。</summary>
    public const string ListMonitors = "list_monitors";

    /// <summary>切换被控端采集目标显示器（display.request / set_monitor，monitorIndex 对应 list_monitors 顺序）。</summary>
    public const string SetMonitor = "set_monitor";
}

/// <summary>被控端单块显示器信息（控制信道 display.result.monitors 与 IPC 显示列表共用）。</summary>
public sealed class DisplayMonitor
{
    [JsonPropertyName("index")] public int Index { get; set; }

    [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }

    [JsonPropertyName("friendlyName")] public string? FriendlyName { get; set; }

    [JsonPropertyName("isPrimary")] public bool IsPrimary { get; set; }

    [JsonPropertyName("active")] public bool Active { get; set; }

    [JsonPropertyName("isCurrentCaptureTarget")] public bool IsCurrentCaptureTarget { get; set; }

    [JsonPropertyName("width")] public int Width { get; set; }

    [JsonPropertyName("height")] public int Height { get; set; }

    [JsonPropertyName("refreshHz")] public int RefreshHz { get; set; }

    [JsonPropertyName("scalePercent")] public int ScalePercent { get; set; } = 100;
}

/// <summary>被控端显示状态（分辨率/刷新率/缩放/显示器开关/虚拟屏）。</summary>
public sealed class DisplayState
{
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("refreshHz")] public int RefreshHz { get; set; }
    [JsonPropertyName("scalePercent")] public int ScalePercent { get; set; } = 100;
    [JsonPropertyName("monitorOff")] public bool MonitorOff { get; set; }
    [JsonPropertyName("virtualDisplayActive")] public bool VirtualDisplayActive { get; set; }
    [JsonPropertyName("virtualDisplaySupported")] public bool VirtualDisplaySupported { get; set; }
    [JsonPropertyName("virtualDisplayReason")] public string? VirtualDisplayReason { get; set; }
    [JsonPropertyName("virtualDisplayName")] public string? VirtualDisplayName { get; set; }
    [JsonPropertyName("modeTemporary")] public bool ModeTemporary { get; set; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("captureSource")] public string? CaptureSource { get; set; }
    /// <summary>缩放值的来源（registry_applieddpi / effective_dpi），用于 UI/文档区分写入值与回读值。</summary>
    [JsonPropertyName("scaleSource")] public string? ScaleSource { get; set; }
}

public sealed record DisplayOperationResult(bool Ok, string? Error, DisplayState State);

/// <summary>
/// 被控端显示控制器抽象：临时模式（不改永久显示设置）、显示器开关、虚拟屏检测/控制、
/// 被控端屏幕 DPI 缩放（100/125/150%，会话结束默认还原，见 RemoteSessionHostOptions.RestoreScaleOnExit）、
/// 多屏列表与采集目标切换。
/// Windows 实现见 P2PRemote.Media.Windows.WindowsDisplayController；跨平台测试使用 FakeDisplayController。
/// </summary>
public interface IHostDisplayController : IAsyncDisposable
{
    Task<DisplayState> GetStateAsync(CancellationToken ct = default);
    Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default);
    Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default);
    Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default);
    Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default);
    Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default);

    /// <summary>仅恢复临时分辨率（不还原缩放）；未单独实现时退化为整体 RestoreAsync。</summary>
    Task<DisplayOperationResult> RestoreModeAsync(CancellationToken ct = default) => RestoreAsync(ct);

    /// <summary>仅还原被控端屏幕缩放；未单独实现时退化为整体 RestoreAsync。</summary>
    Task<DisplayOperationResult> RestoreScaleAsync(CancellationToken ct = default) => RestoreAsync(ct);

    /// <summary>枚举被控端显示器（EnumDisplayMonitors + DXGI 输出）；不支持时返回空列表。</summary>
    Task<IReadOnlyList<DisplayMonitor>> ListMonitorsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DisplayMonitor>>(Array.Empty<DisplayMonitor>());

    /// <summary>切换采集目标显示器（仅 DXGI 采集实现；GDI/服务模式等返回失败并说明原因）。</summary>
    async Task<DisplayOperationResult> SwitchMonitorAsync(int monitorIndex, CancellationToken ct = default)
    {
        DisplayState state = await GetStateAsync(ct).ConfigureAwait(false);
        return new DisplayOperationResult(false, "当前显示控制器不支持切换采集目标显示器", state);
    }
}
