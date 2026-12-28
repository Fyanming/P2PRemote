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

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    [JsonPropertyName("error")]
    public string? ErrorText { get; set; }

    [JsonPropertyName("display")]
    public DisplayState? Display { get; set; }

    /// <summary>能力位（client_hello / desktop_state / hello）。未知字符串忽略。</summary>
    [JsonPropertyName("capabilities")]
    public string[]? Capabilities { get; set; }

    /// <summary>错误码（error / input.sas.result）：desktop_unavailable / approval_unavailable / sas_failed 等。</summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>错误是否可重试（等待态专用；旧客户端忽略）。</summary>
    [JsonPropertyName("retryable")]
    public bool? Retryable { get; set; }

    /// <summary>桌面状态（desktop_state 消息与 hello 扩展）。</summary>
    [JsonPropertyName("desktopState")]
    public DesktopStateWire? DesktopState { get; set; }
}

public sealed class ControlChannel
{
    public const int ProtocolVersion = 1;
    /// <summary>带 client_hello/desktop_state 扩展的协议版本（保持基础协议版本 1 兼容）。</summary>
    public const int ExtendedProtocolVersion = 2;
    public const byte ChannelId = MuxChannelIds.Control;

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
