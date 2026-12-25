using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>M2c：把编码帧经 mux 信道 1 以完整消息方式收发。</summary>
public sealed class VideoFrameChannel
{
    public const byte ChannelId = MuxChannelIds.Video;
    private readonly MuxChannel _channel;

    public VideoFrameChannel(ArqConnection connection)
    {
        _channel = connection.GetChannel(ChannelId);
    }

    public async ValueTask SendAsync(EncodedVideoFrame frame, CancellationToken ct = default)
    {
        byte[] message = VideoFrameProtocol.Serialize(frame);
        await _channel.SendAsync(message, ct).ConfigureAwait(false);
    }

    public async ValueTask<EncodedVideoFrame?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[]? message = await _channel.ReceiveAsync(ct).ConfigureAwait(false);
        if (message is null)
        {
            return null;
        }
        return VideoFrameProtocol.Deserialize(message);
    }

    public bool TryReceive(out EncodedVideoFrame? frame)
    {
        if (_channel.TryReceive(out byte[] message))
        {
            frame = VideoFrameProtocol.Deserialize(message);
            return true;
        }
        frame = null;
        return false;
    }
}
