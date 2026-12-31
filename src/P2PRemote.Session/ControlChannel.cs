using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Display;
using P2PRemote.Transport;

namespace P2PRemote.Session;

/// <summary>控制信道（mux 信道 0）消息类型。使用 JSON 便于联调与扩展；后续可替换为二进制协议。</summary>
public static class ControlMessageTypes
{
    public const string Hello = "hello";
    public const string ClientHello = "client_hello";
    public const string DesktopState = "desktop_state";
    public const string StartVideo = "start_video";
    public const string RequestKeyFrame = "request_keyframe";
    public const string Bye = "bye";
    public const string Error = "error";
    public const string Input = "input";
    public const string InputSas = "input.sas";
    public const string InputSasResult = "input.sas.result";
    public const string DisplayRequest = "display.request";
    public const string DisplayResult = "display.result";

    // 编码参数重新协商（信道 0）：控制端改帧率/码率 → 被控端热重配编码器，下一关键帧生效；失败回退并报错。
    public const string VideoRenegotiate = "video.renegotiate";
    public const string VideoRenegotiateResult = "video.renegotiate.result";

    // 会话暂停/恢复/更新（复用信道 0，不新增 mux 信道）
    public const string SessionPause = "session.pause";
    public const string SessionPaused = "session.paused";
    public const string SessionResume = "session.resume";
    public const string SessionUpdating = "session.updating";

    // 音频（信道 6 启停信令）/ 被控端静音 / 键鼠锁定 / 隐私屏（信道 0 控制信令）
    public const string AudioRequest = "audio.request";
    public const string AudioResult = "audio.result";
    public const string HostMute = "host.mute";
    public const string HostMuteResult = "host.mute.result";
    public const string HostLock = "host.lock";
    public const string HostLockResult = "host.lock.result";
    public const string HostLockState = "host.lock.state";
    public const string PrivacyScreen = "privacy.screen";
    public const string PrivacyScreenResult = "privacy.screen.result";
}

/// <summary>控制信道 desktop_state 载荷（可选扩展，旧客户端忽略）。</summary>
public sealed class DesktopStateWire
{
    [JsonPropertyName("state")]
    public string State { get; set; } = "no_desktop";

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("desktopKind")]
    public string? DesktopKind { get; set; }

    [JsonPropertyName("desktopName")]
    public string? DesktopName { get; set; }

    [JsonPropertyName("secureDesktop")]
    public bool? SecureDesktop { get; set; }

    [JsonPropertyName("captureSource")]
    public string? CaptureSource { get; set; }

    [JsonPropertyName("helperGeneration")]
    public uint? HelperGeneration { get; set; }

    [JsonPropertyName("inputAvailable")]
    public bool? InputAvailable { get; set; }

    [JsonPropertyName("clipboardAvailable")]
    public bool? ClipboardAvailable { get; set; }

    [JsonPropertyName("retryAfterMs")]
    public int? RetryAfterMs { get; set; }

    public bool IsActive => string.Equals(State, "active", StringComparison.OrdinalIgnoreCase)
        || string.Equals(State, "degraded", StringComparison.OrdinalIgnoreCase);
}

public sealed class ControlMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("protocolVersion")]
    public int? ProtocolVersion { get; set; }

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("fps")]
    public int? Fps { get; set; }

    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    [JsonPropertyName("hardware")]
    public bool? Hardware { get; set; }

    [JsonPropertyName("encoder")]
    public string? Encoder { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("refreshHz")]
    public int? RefreshHz { get; set; }

    [JsonPropertyName("scalePercent")]
    public int? ScalePercent { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [JsonPropertyName("monitorOff")]
    public bool? MonitorOff { get; set; }

    /// <summary>display.request(set_monitor) 目标显示器序号（list_monitors 顺序）。</summary>
    [JsonPropertyName("monitorIndex")]
    public int? MonitorIndex { get; set; }

    /// <summary>display.result(list_monitors) 被控端显示器列表。</summary>
    [JsonPropertyName("monitors")]
    public DisplayMonitor[]? Monitors { get; set; }

    /// <summary>video.renegotiate 请求码率（kbps）；0/缺省表示保持当前码率。</summary>
    [JsonPropertyName("bitrateKbps")]
    public int? BitrateKbps { get; set; }

    /// <summary>video.renegotiate.result 实际生效的码率（kbps，被控端回读）。</summary>
    [JsonPropertyName("appliedBitrateKbps")]
    public int? AppliedBitrateKbps { get; set; }

    /// <summary>video.renegotiate(result) 目标/生效帧率；缺省表示保持当前帧率。</summary>
    [JsonPropertyName("targetFps")]
    public int? TargetFps { get; set; }

    /// <summary>video.renegotiate.result 实际生效的帧率。</summary>
    [JsonPropertyName("appliedFps")]
    public int? AppliedFps { get; set; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    [JsonPropertyName("error")]
    public string? ErrorText { get; set; }

    [JsonPropertyName("display")]
    public DisplayState? Display { get; set; }

    /// <summary>更新/重启等场景下建议重连等待毫秒数（bye/error/session.updating 可选字段）。</summary>
    [JsonPropertyName("retryAfterMs")]
    public int? RetryAfterMs { get; set; }

    /// <summary>对端是否正在更新（session.updating / bye / error / hello 可选字段）。</summary>
    [JsonPropertyName("updating")]
    public bool? Updating { get; set; }

    /// <summary>会话是否处于暂停态（session.paused 回执可选字段）。</summary>
    [JsonPropertyName("paused")]
    public bool? Paused { get; set; }

    /// <summary>被控端/控制端程序版本（hello/error 可选字段）。</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>最低兼容版本（hello/error 可选字段）。</summary>
    [JsonPropertyName("minVersion")]
    public string? MinVersion { get; set; }

    /// <summary>扩展错误/结束码（如 update_failed、restarting）。</summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>错误是否可重试（等待态专用；旧客户端忽略）。</summary>
    [JsonPropertyName("retryable")]
    public bool? Retryable { get; set; }

    /// <summary>桌面状态（desktop_state 消息与 hello 扩展）。</summary>
    [JsonPropertyName("desktopState")]
    public DesktopStateWire? DesktopState { get; set; }

    /// <summary>能力声明（如 ["session.update.v1"]）；旧对端忽略未知字段。</summary>
    [JsonPropertyName("capabilities")]
    public string[]? Capabilities { get; set; }

    [JsonPropertyName("agentVersion")]
    public string? AgentVersion { get; set; }

    /// <summary>更新状态：downloading / applying / failed（session.updating）。</summary>
    [JsonPropertyName("updateState")]
    public string? UpdateState { get; set; }

    /// <summary>更新发起方角色：controller / host。</summary>
    [JsonPropertyName("updateRole")]
    public string? UpdateRole { get; set; }

    [JsonPropertyName("updateVersion")]
    public string? UpdateVersion { get; set; }

    [JsonPropertyName("updateProgress")]
    public int? UpdateProgress { get; set; }

    /// <summary>每次更新尝试的关联 ID（仅日志/状态关联，非鉴权凭据）。</summary>
    [JsonPropertyName("resumeId")]
    public string? ResumeId { get; set; }

    /// <summary>等待 session.paused 的宽限毫秒数。</summary>
    [JsonPropertyName("graceMs")]
    public int? GraceMs { get; set; }

    /// <summary>bye 的计划内原因（如 updating）。</summary>
    [JsonPropertyName("byeReason")]
    public string? ByeReason { get; set; }

    /// <summary>稳定错误码（如 host_updating、session_paused）。</summary>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    /// <summary>session.paused 是否接受暂停。</summary>
    [JsonPropertyName("accepted")]
    public bool? Accepted { get; set; }

    /// <summary>被控端静音状态（host.mute 请求与回执；null 表示不改变/未知）。</summary>
    [JsonPropertyName("muted")]
    public bool? Muted { get; set; }

    /// <summary>执行模式说明（privacy.screen：lock / monitor_off / iddcx）。</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>尽力而为策略的如实提示（privacy.screen：远端画面会受影响的说明）。</summary>
    [JsonPropertyName("warning")]
    public string? Warning { get; set; }
}

public sealed class ControlChannel
{
    public const int ProtocolVersion = 1;
    /// <summary>带 client_hello/desktop_state 扩展的协议版本（保持基础协议版本 1 兼容）。</summary>
    public const int ExtendedProtocolVersion = 2;
    public const byte ChannelId = MuxChannelIds.Control;
    public const string UpdateCapability = "session.update.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly MuxChannel _channel;

    public ControlChannel(ArqConnection connection)
    {
        _channel = connection.GetChannel(ChannelId);
    }

    public ValueTask SendAsync(ControlMessage message, CancellationToken ct = default)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        return _channel.SendAsync(payload, ct);
    }

    public async ValueTask<ControlMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[]? payload = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
        if (payload is null)
        {
            return null;
        }
        return JsonSerializer.Deserialize<ControlMessage>(payload, JsonOptions);
    }

    public bool TryReceive(out ControlMessage? message)
    {
        if (_channel.TryReceive(out byte[] payload))
        {
            message = JsonSerializer.Deserialize<ControlMessage>(payload, JsonOptions);
            return true;
        }
        message = null;
        return false;
    }
}
