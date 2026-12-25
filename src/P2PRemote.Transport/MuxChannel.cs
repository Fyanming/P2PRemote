namespace P2PRemote.Transport;

/// <summary>mux 信道视图：在一条 ARQ 连接上按 channel id 收发完整消息。</summary>
public sealed class MuxChannel
{
    private readonly ArqConnection _connection;

    internal MuxChannel(ArqConnection connection, byte id)
    {
        _connection = connection;
        Id = id;
    }

    public byte Id { get; }

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
        _connection.SendMessageAsync(Id, message, ct);

    public ValueTask<byte[]?> ReceiveAsync(CancellationToken ct = default) =>
        _connection.ReceiveMessageAsync(Id, ct);

    public bool TryReceive(out byte[] message) =>
        _connection.TryReceiveMessage(Id, out message);
}
