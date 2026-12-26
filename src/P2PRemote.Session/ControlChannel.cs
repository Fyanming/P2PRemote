using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Display;
using P2PRemote.Transport;

namespace P2PRemote.Session;

/// <summary>控制信道（mux 信道 0）消息类型。使用 JSON 便于联调与扩展；后续可替换为二进制协议。</summary>
public static class ControlMessageTypes
{
    public const string Hello = "hello";
    public const string StartVideo = "start_video";
    public const string RequestKeyFrame = "request_keyframe";
    public const string Bye = "bye";
    public const string Error = "error";
    public const string Input = "input";
    public const string DisplayRequest = "display.request";
    public const string DisplayResult = "display.result";
    public const string VideoPolicy = "video.policy";
    public const string SetVideoParams = "video.params";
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

    /// <summary>视频流路径提示：relay / direct / lan（中继策略用）。</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>视频策略目标码率（kbps）；adaptive 时表示当前档位。</summary>
    [JsonPropertyName("bitrateKbps")]
    public int? BitrateKbps { get; set; }

    /// <summary>是否发生显式降级（中继上限/4K 降级/自适应降帧等）。</summary>
    [JsonPropertyName("degraded")]
    public bool? Degraded { get; set; }

    /// <summary>路径策略上限（控制消息中仅说明用）。</summary>
    [JsonPropertyName("maxWidth")]
    public int? MaxWidth { get; set; }
    [JsonPropertyName("maxHeight")]
    public int? MaxHeight { get; set; }
    [JsonPropertyName("maxFps")]
    public int? MaxFps { get; set; }
}

public sealed class ControlChannel
{
    public const int ProtocolVersion = 1;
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
