namespace P2PRemote.Session.Audio;

/// <summary>静音读取/设置结果（被控端主输出端点 IAudioEndpointVolume）。</summary>
public sealed record AudioMuteResult(bool Ok, bool? Muted, string? Error);

/// <summary>
/// 被控端音频采集源抽象（Windows 实现：WASAPI loopback 采集系统输出声音）。
/// 输出固定 48kHz/16bit/PCM 分帧（约 20ms/帧），由实现完成 mix format 转换。
/// </summary>
public interface IAudioCaptureSource : IAsyncDisposable
{
    string Name { get; }

    /// <summary>采集是否可用（如 WASAPI 初始化失败/无输出设备为 false，UnavailableReason 说明原因）。</summary>
    bool IsAvailable { get; }

    string? UnavailableReason { get; }

    /// <summary>启动 loopback 采集；失败抛异常（Host 转 audio.result 错误回执）。</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>读取下一帧（约 20ms）；返回 null 表示已停止。</summary>
    Task<AudioChunk?> ReadAsync(CancellationToken ct);

    /// <summary>停止采集并释放设备。</summary>
    ValueTask StopAsync();
}

/// <summary>被控端音频端点控制抽象（Windows 实现：IAudioEndpointVolume，主输出静音）。</summary>
public interface IHostAudioControl
{
    /// <summary>读取主输出当前静音状态；失败返回 Ok=false。</summary>
    Task<AudioMuteResult> GetMuteAsync(CancellationToken ct);

    /// <summary>设置主输出静音；成功返回 Muted=目标值。</summary>
    Task<AudioMuteResult> SetMuteAsync(bool muted, CancellationToken ct);
}

/// <summary>被控端键鼠锁原语抽象（Windows 实现：WH_KEYBOARD_LL/WH_MOUSE_LL 低级钩子拦截）。</summary>
public interface IHostInputLockPrimitive
{
    string Name { get; }

    /// <summary>安装拦截钩子；失败返回 false 并给出原因。</summary>
    bool TryAcquire(out string? error);

    /// <summary>卸载钩子（幂等）。</summary>
    void Release();

    bool IsAcquired { get; }
}

/// <summary>隐私屏应用结果。Mode 如实报告实际执行方式；完整隐私屏需 IddCx 虚拟屏驱动支持（规划中）。</summary>
public sealed record PrivacyScreenResult(bool Ok, string Mode, string? Warning, string? Error);

/// <summary>
/// 被控端隐私屏 hook 点：本轮无 IddCx 虚拟屏时执行"尽力而为"策略（lock=锁定工作站 /
/// monitor_off=关闭显示器），并如实提示远端画面会受影响；不伪造黑屏效果。
/// </summary>
public interface IHostPrivacyScreen
{
    /// <summary>mode："lock"（默认，锁定工作站）或 "monitor_off"（关闭显示器，本地输入会重新点亮）。</summary>
    Task<PrivacyScreenResult> ApplyAsync(bool enable, string? mode, CancellationToken ct);
}
