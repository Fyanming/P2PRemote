using P2PRemote.Transport;

namespace P2PRemote.Session.Audio;

/// <summary>mux 信道 6 音频帧收发视图。ARQ 保证按信道可靠有序，帧长度/头校验由 AudioWire 完成。</summary>
public sealed class AudioChannel
{
    private readonly MuxChannel _channel;

    public AudioChannel(ArqConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _channel = connection.GetChannel(MuxChannelIds.Audio);
    }

    public AudioChannel(MuxChannel channel)
    {
        _channel = channel;
    }

    public byte ChannelId => MuxChannelIds.Audio;

    public ValueTask SendAsync(byte[] frame, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return _channel.SendAsync(frame, ct);
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct = default)
    {
        return await _channel.ReceiveAsync(ct).ConfigureAwait(false);
    }

    public bool TryReceive(out byte[]? frame)
    {
        return _channel.TryReceive(out frame);
    }
}
