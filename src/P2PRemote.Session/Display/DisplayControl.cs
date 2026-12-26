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
}

public sealed record DisplayOperationResult(bool Ok, string? Error, DisplayState State);

/// <summary>
/// 被控端显示控制器抽象：临时模式（不改永久显示设置）、显示器开关、虚拟屏检测/控制、缩放。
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
}
