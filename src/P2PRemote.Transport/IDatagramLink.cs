using System.Net;
using System.Threading.Channels;

namespace P2PRemote.Transport;

public readonly record struct ReceivedDatagram(ReadOnlyMemory<byte> Data, EndPoint? Source);

/// <summary>
/// 数据报链路抽象：直连 UDP、中继 UDP、测试用模拟丢包链路都实现该接口。
/// ARQ 连接只关心“发送一个数据报 / 收到一个数据报”，不关心底层路由方式。
/// </summary>
public interface IDatagramLink : IAsyncDisposable
{
    EndPoint? LocalEndPoint { get; }

    /// <summary>直连链路可读写对端地址（打洞后由 ARQ 从收到的握手包学习）；中继链路为固定值。</summary>
    EndPoint? RemoteEndPoint { get; set; }

    ChannelReader<ReceivedDatagram> Incoming { get; }

    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default);
}
