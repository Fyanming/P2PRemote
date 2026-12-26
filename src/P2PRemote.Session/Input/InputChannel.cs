using P2PRemote.Transport;

namespace P2PRemote.Session.Input;

/// <summary>
/// mux 信道 2 的输入事件收发视图：每条消息严格 20 字节 <see cref="InputEvent"/>。
/// 接收端对长度/字段非法的消息抛出 <see cref="InvalidDataException"/>，由上层计数并丢弃，不中断会话。
/// </summary>
public sealed class InputChannel
{
    public const int MessageSize = InputEvent.WireSize;

    private readonly MuxChannel _channel;

    public InputChannel(ArqConnection connection, MuxChannel? channel = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = channel ?? connection.GetChannel(MuxChannelIds.Input);
    }

    public byte ChannelId => MuxChannelIds.Input;

    public ValueTask SendAsync(InputEvent inputEvent, CancellationToken ct = default)
    {
        byte[] payload = inputEvent.Serialize();
        return _channel.SendAsync(payload, ct);
    }

    public async ValueTask<InputEvent?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[]? payload = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
        if (payload is null)
        {
            return null;
        }
        return InputEvent.Deserialize(payload);
    }

    /// <summary>尝试读取一条输入事件；无消息或消息非法时返回 false（error 区分无消息与非法）。</summary>
    public bool TryReceive(out InputEvent inputEvent, out string? error)
    {
        inputEvent = default;
        error = null;
        if (!_channel.TryReceive(out byte[] payload))
        {
            return false;
        }
        return InputEvent.TryDeserialize(payload, out inputEvent, out error);
    }
}
