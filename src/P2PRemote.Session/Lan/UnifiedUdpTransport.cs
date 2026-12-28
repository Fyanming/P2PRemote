using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using P2PRemote.Transport;

namespace P2PRemote.Session.Lan;

public sealed class UnifiedUdpOptions
{
    public IPAddress BindAddress { get; init; } = IPAddress.Any;
    public int Port { get; init; } = 0;
    public bool EnableLan { get; init; }
    public bool ReuseAddress { get; init; } = true;
    /// <summary>独占绑定（UDP 47820 生产默认启用，避免多实例/其他程序共享同一端口导致发现包被分流）。</summary>
    public bool ExclusiveAddressUse { get; init; }
    public bool MulticastLoopback { get; init; } = true;
    public bool IncludeLoopbackInterfaces { get; init; }
    public int LanPort { get; init; } = LanConstants.DefaultPort;
    public IReadOnlyList<IPEndPoint> ExtraDiscoveryEndpoints { get; init; } = Array.Empty<IPEndPoint>();
    public int SocketReceiveBufferBytes { get; init; } = 4 * 1024 * 1024;
    public int SocketSendBufferBytes { get; init; } = 1024 * 1024;
}

/// <summary>
/// 单 UDP socket 统一承载：Punch 协调（JSON/PPRB 探测）、LAN 发现（lan.* JSON）、
/// 直连 ARQ（"PR" 包头）、中继（0x03 状态 + 服务端转发的原始 ARQ 载荷）。
/// LAN 模式下绑定 UDP 47820，开启广播 + 组播 239.255.42.99（TTL=1）。
/// </summary>
public sealed class UnifiedUdpTransport : IAsyncDisposable
{
    private static readonly byte[] ArqMagic = { (byte)'P', (byte)'R' };
    private readonly Socket _socket;
    private readonly UnifiedUdpOptions _options;
    private readonly Channel<ReceivedDatagram> _jsonChannel = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly Channel<ReceivedDatagram> _lanHostChannel = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly Channel<ReceivedDatagram> _lanClientChannel = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = false });
    private readonly object _gate = new();
    private readonly HashSet<string> _relayEndPoints = new(StringComparer.Ordinal);
    private Channel<ReceivedDatagram> _directChannel = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
    private Channel<ReceivedDatagram> _relayChannel = Channel.CreateUnbounded<ReceivedDatagram>(
        new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _receiveTask;
    private int _disposed;

    public UnifiedUdpTransport(UnifiedUdpOptions? options = null)
    {
        _options = options ?? new UnifiedUdpOptions();
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.ReceiveBufferSize = _options.SocketReceiveBufferBytes;
        _socket.SendBufferSize = _options.SocketSendBufferBytes;
        if (_options.ReuseAddress)
        {
            try
            {
                _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            catch
            {
            }
        }
        else if (_options.ExclusiveAddressUse && OperatingSystem.IsWindows())
        {
            try
            {
                _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            }
            catch
            {
            }
        }
        try
        {
            // Windows 上关闭 SIO_UDP_CONNRESET，避免对端端口不可达时 Receive 抛 ConnectionReset。
            _socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        }
        catch
        {
        }

        try
        {
            _socket.Bind(new IPEndPoint(_options.BindAddress, _options.Port));
        }
        catch (SocketException ex)
        {
            _socket.Dispose();
            if (_options.EnableLan || _options.Port == LanConstants.DefaultPort)
            {
                int port = _options.Port > 0 ? _options.Port : LanConstants.DefaultPort;
                if (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    throw new LanPortInUseException(port,
                        $"LAN 直连端口 UDP {port} 独占绑定失败：端口已被其他程序或 P2PRemote 实例占用（{ex.SocketErrorCode}）", ex);
                }
                throw new LanPortInUseException(port, $"LAN 直连端口 UDP {port} 绑定失败（{ex.SocketErrorCode}）：{ex.Message}", ex);
            }
            throw;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }

        LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        if (_options.EnableLan)
        {
            ConfigureLanSocket();
        }
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public IPEndPoint LocalEndPoint { get; }

    public bool LanEnabled => _options.EnableLan;

    public int DiscoveryPort => _options.LanPort > 0 ? _options.LanPort : LocalEndPoint.Port;

    public bool IsLanMessage(byte[] data) => LanProtocol.TryPeekType(data, out string type) && type.StartsWith("lan.", StringComparison.Ordinal);

    public void RegisterRelayEndPoint(IPEndPoint endPoint)
    {
        lock (_gate)
        {
            _relayEndPoints.Add(endPoint.ToString());
        }
    }

    public sealed record LanInterfaceProbe(string Name, int Index, IPAddress Address, IPAddress Mask, IPAddress Broadcast, int PrefixLength);

    /// <summary>枚举当前活动 IPv4 接口（用于按接口发送发现包及同网段冲突检测）。</summary>
    public IReadOnlyList<LanInterfaceProbe> DescribeActiveInterfaces()
    {
        var list = new List<LanInterfaceProbe>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (!_options.IncludeLoopbackInterfaces && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                int index = 0;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        index = nic.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
                    }
                }
                catch
                {
                }
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }
                    byte[] ip = unicast.Address.GetAddressBytes();
                    byte[] mask = unicast.IPv4Mask.GetAddressBytes();
                    if (ip.Length != 4 || mask.Length != 4)
                    {
                        continue;
                    }
                    var broadcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(ip[i] | (byte)~mask[i]);
                    }
                    int prefix = 0;
                    foreach (byte b in mask)
                    {
                        for (int bit = 7; bit >= 0; bit--)
                        {
                            if ((b & (1 << bit)) != 0)
                            {
                                prefix++;
                            }
                        }
                    }
                    list.Add(new LanInterfaceProbe(nic.Name, index, unicast.Address, unicast.IPv4Mask, new IPAddress(broadcast), prefix));
                }
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>同网段多网卡检测：返回冲突描述（例如两张网卡同为 192.168.1.0/24）。</summary>
    public IReadOnlyList<string> FindSameSubnetConflicts()
    {
        var conflicts = new List<string>();
        var interfaces = DescribeActiveInterfaces();
        var groups = new Dictionary<string, List<LanInterfaceProbe>>(StringComparer.Ordinal);
        foreach (LanInterfaceProbe iface in interfaces)
        {
            byte[] ip = iface.Address.GetAddressBytes();
            byte[] mask = iface.Mask.GetAddressBytes();
            var network = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                network[i] = (byte)(ip[i] & mask[i]);
            }
            string key = $"{new IPAddress(network)}/{iface.PrefixLength}";
            if (!groups.TryGetValue(key, out List<LanInterfaceProbe>? list))
            {
                list = new List<LanInterfaceProbe>();
                groups[key] = list;
            }
            list.Add(iface);
        }
        foreach (KeyValuePair<string, List<LanInterfaceProbe>> kv in groups)
        {
            if (kv.Value.Count > 1)
            {
                conflicts.Add($"{kv.Key}: " + string.Join(" 与 ", kv.Value.Select(i => $"{i.Name}({i.Address}/{i.PrefixLength})")));
            }
        }
        return conflicts;
    }

    public IReadOnlyList<IPEndPoint> BuildDiscoveryEndPoints()
    {
        var list = new List<IPEndPoint>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(IPEndPoint ep)
        {
            if (seen.Add(ep.ToString()))
            {
                list.Add(ep);
            }
        }
        foreach (var extra in _options.ExtraDiscoveryEndpoints)
        {
            Add(extra);
        }
        if (!_options.EnableLan)
        {
            return list;
        }
        int port = DiscoveryPort;
        try
        {
            Add(new IPEndPoint(IPAddress.Parse(LanConstants.MulticastGroup), port));
        }
        catch
        {
        }
        Add(new IPEndPoint(IPAddress.Broadcast, port));
        foreach (IPAddress broadcast in EnumerateDirectedBroadcasts(_options.IncludeLoopbackInterfaces))
        {
            Add(new IPEndPoint(broadcast, port));
        }
        return list;
    }

    /// <summary>诊断用：列出参与 LAN 发现的接口 IPv4 子网（格式 iface:ip/mask→broadcast）。</summary>
    public IReadOnlyList<string> DescribeSubnets()
    {
        var list = new List<string>();
        foreach (LanInterfaceProbe iface in DescribeActiveInterfaces())
        {
            list.Add($"{iface.Name}:{iface.Address}/{iface.Mask}->{iface.Broadcast}");
        }
        return list;
    }

    public async ValueTask<int> SendLanDiscoveryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        int sent = 0;
        bool TrySend(IPEndPoint endPoint)
        {
            try
            {
                _socket.SendTo(payload.Span, SocketFlags.None, endPoint);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        foreach (IPEndPoint extra in _options.ExtraDiscoveryEndpoints)
        {
            if (ct.IsCancellationRequested)
            {
                return sent;
            }
            if (TrySend(extra))
            {
                sent++;
            }
            await Task.Yield();
        }
        if (!_options.EnableLan)
        {
            return sent;
        }
        int port = DiscoveryPort;
        IPEndPoint? multicast = null;
        try
        {
            multicast = new IPEndPoint(IPAddress.Parse(LanConstants.MulticastGroup), port);
        }
        catch
        {
        }
        var interfaces = DescribeActiveInterfaces();
        if (interfaces.Count == 0)
        {
            if (multicast is not null && TrySend(multicast))
            {
                sent++;
            }
            if (TrySend(new IPEndPoint(IPAddress.Broadcast, port)))
            {
                sent++;
            }
            return sent;
        }

        // 按活动接口发送：每个接口发其子网定向广播（/31 及以上点对点跳过），组播通过 IP_MULTICAST_IF 固定出口，
        // 避免多网卡时 255.255.255.255 被系统默认路由只从错误接口发出。
        var seenBroadcast = new HashSet<string>(StringComparer.Ordinal);
        bool multicastSentWithScope = false;
        foreach (LanInterfaceProbe iface in interfaces)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            if (iface.PrefixLength <= 30 && !iface.Broadcast.Equals(iface.Address) && seenBroadcast.Add(iface.Broadcast.ToString()))
            {
                if (TrySend(new IPEndPoint(iface.Broadcast, port)))
                {
                    sent++;
                }
            }
            if (multicast is not null && TrySetMulticastInterface(iface))
            {
                if (TrySend(multicast))
                {
                    sent++;
                }
                multicastSentWithScope = true;
            }
            await Task.Yield();
        }
        if (multicast is not null && !multicastSentWithScope && TrySend(multicast))
        {
            sent++;
        }
        if (sent == 0 && TrySend(new IPEndPoint(IPAddress.Broadcast, port)))
        {
            sent++;
        }
        return sent;
    }

    private bool TrySetMulticastInterface(LanInterfaceProbe iface)
    {
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, iface.Address.GetAddressBytes());
            return true;
        }
        catch
        {
        }
        try
        {
            if (iface.Index > 0)
            {
                _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, iface.Index);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    public ValueTask SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken ct = default)
    {
        if (_disposed != 0)
        {
            return ValueTask.CompletedTask;
        }
        try
        {
            _socket.SendTo(datagram.Span, SocketFlags.None, destination);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
            // UDP 发送失败不抛出：由上层超时/重传兜底。
        }
        return ValueTask.CompletedTask;
    }

    public ChannelReader<ReceivedDatagram> JsonIncoming => _jsonChannel.Reader;

    /// <summary>被控端侧 LAN 消息（lan.query / lan.connect）；与客户端侧通道分开，允许同进程同时作为被控端与控制端。</summary>
    public ChannelReader<ReceivedDatagram> LanHostIncoming => _lanHostChannel.Reader;

    /// <summary>控制端侧 LAN 消息（lan.reply / lan.accept / lan.reject）。</summary>
    public ChannelReader<ReceivedDatagram> LanClientIncoming => _lanClientChannel.Reader;

    /// <summary>Punch 协调使用的链路视图（不拥有 socket）。</summary>
    public UdpMuxLink CreatePunchLink(IPEndPoint punchEndPoint) =>
        new(this, _jsonChannel, UdpLinkKind.Punch, ownsTransport: false, punchEndPoint);

    /// <summary>创建新的直连 ARQ 链路视图，并替换路由目标；旧视图后续收到的包被丢弃。</summary>
    public UdpMuxLink CreateDirectLink(IPEndPoint? remoteEndPoint = null)
    {
        var channel = Channel.CreateUnbounded<ReceivedDatagram>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        Channel<ReceivedDatagram> old;
        lock (_gate)
        {
            old = _directChannel;
            _directChannel = channel;
        }
        old.Writer.TryComplete();
        return new UdpMuxLink(this, channel, UdpLinkKind.Direct, ownsTransport: false, remoteEndPoint);
    }

    /// <summary>创建新的中继链路视图，并替换路由目标。</summary>
    public UdpMuxLink CreateRelayLink(IPEndPoint relayEndPoint)
    {
        RegisterRelayEndPoint(relayEndPoint);
        var channel = Channel.CreateUnbounded<ReceivedDatagram>(
            new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        Channel<ReceivedDatagram> old;
        lock (_gate)
        {
            old = _relayChannel;
            _relayChannel = channel;
        }
        old.Writer.TryComplete();
        return new UdpMuxLink(this, channel, UdpLinkKind.Relay, ownsTransport: false, relayEndPoint);
    }

    internal void CloseDirect(UdpMuxLink link)
    {
        lock (_gate)
        {
            if (link.Channel == _directChannel)
            {
                link.Channel.Writer.TryComplete();
                _directChannel = Channel.CreateUnbounded<ReceivedDatagram>(
                    new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
            }
            else
            {
                link.Channel.Writer.TryComplete();
            }
        }
    }

    internal void CloseRelay(UdpMuxLink link)
    {
        lock (_gate)
        {
            if (link.Channel == _relayChannel)
            {
                link.Channel.Writer.TryComplete();
                _relayChannel = Channel.CreateUnbounded<ReceivedDatagram>(
                    new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
            }
            else
            {
                link.Channel.Writer.TryComplete();
            }
        }
    }

    private void ConfigureLanSocket()
    {
        try
        {
            _socket.EnableBroadcast = true;
        }
        catch
        {
        }
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, (int)LanConstants.MulticastTtl);
        }
        catch
        {
        }
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, _options.MulticastLoopback);
        }
        catch
        {
        }
        JoinMulticastGroups();
    }

    private void JoinMulticastGroups()
    {
        IPAddress group = IPAddress.Parse(LanConstants.MulticastGroup);
        var joinAddresses = new List<IPAddress>();
        try
        {
            if (!_options.BindAddress.Equals(IPAddress.Any))
            {
                joinAddresses.Add(_options.BindAddress);
            }
            else
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }
                    if (!_options.IncludeLoopbackInterfaces && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            joinAddresses.Add(unicast.Address);
                        }
                    }
                }
                if (joinAddresses.Count == 0)
                {
                    joinAddresses.Add(IPAddress.Any);
                }
            }
        }
        catch
        {
            joinAddresses.Add(IPAddress.Any);
        }

        foreach (var address in joinAddresses)
        {
            try
            {
                var option = address.Equals(IPAddress.Any)
                    ? new MulticastOption(group)
                    : new MulticastOption(group, address);
                _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, option);
            }
            catch
            {
                // 某些接口不支持组播/无路由时忽略，仍可通过广播发现。
            }
        }
    }

    private static IEnumerable<IPAddress> EnumerateDirectedBroadcasts(bool includeLoopback)
    {
        var results = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (!includeLoopback && nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }
                    byte[] ip = unicast.Address.GetAddressBytes();
                    byte[] mask = unicast.IPv4Mask.GetAddressBytes();
                    if (ip.Length != 4 || mask.Length != 4)
                    {
                        continue;
                    }
                    var broadcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(ip[i] | (byte)~mask[i]);
                    }
                    results.Add(new IPAddress(broadcast));
                }
            }
        }
        catch
        {
        }
        return results;
    }

    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                var result = await _socket.ReceiveFromAsync(
                    buffer.AsMemory(0, 8192),
                    SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0),
                    ct).ConfigureAwait(false);
                int length = result.ReceivedBytes;
                if (length <= 0)
                {
                    continue;
                }
                byte[] data = new byte[length];
                Buffer.BlockCopy(buffer, 0, data, 0, length);
                Route(new ReceivedDatagram(data, result.RemoteEndPoint));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        _jsonChannel.Writer.TryComplete();
        _lanHostChannel.Writer.TryComplete();
        _lanClientChannel.Writer.TryComplete();
        lock (_gate)
        {
            _directChannel.Writer.TryComplete();
            _relayChannel.Writer.TryComplete();
        }
    }

    private void Route(ReceivedDatagram datagram)
    {
        ReadOnlySpan<byte> span = datagram.Data.Span;
        bool isJson = LanProtocol.TryPeekType(span.ToArray(), out string type);
        if (isJson)
        {
            if (type.StartsWith("lan.", StringComparison.Ordinal))
            {
                bool hostSide = type is LanConstants.Query or LanConstants.Connect;
                (hostSide ? _lanHostChannel : _lanClientChannel).Writer.TryWrite(datagram);
            }
            else
            {
                _jsonChannel.Writer.TryWrite(datagram);
            }
            return;
        }

        bool isArq = span.Length >= ArqMagic.Length && span[0] == ArqMagic[0] && span[1] == ArqMagic[1];
        bool isRelayStatus = span.Length >= 1 && span[0] == 0x03;
        if (isArq || isRelayStatus)
        {
            bool fromRelay;
            lock (_gate)
            {
                fromRelay = datagram.Source is not null && _relayEndPoints.Contains(datagram.Source.ToString()!);
            }
            if (fromRelay)
            {
                _relayChannel.Writer.TryWrite(datagram);
            }
            else if (isArq)
            {
                Channel<ReceivedDatagram>? direct;
                lock (_gate)
                {
                    direct = _directChannel;
                }
                direct.Writer.TryWrite(datagram);
            }
            else
            {
                // 非中继来源的 0x03 帧忽略。
            }
            return;
        }

        // PPRB 探测包等其他二进制交给 PunchClient。
        _jsonChannel.Writer.TryWrite(datagram);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts.Cancel();
        try
        {
            _socket.Dispose();
        }
        catch
        {
        }
        try
        {
            await _receiveTask.ConfigureAwait(false);
        }
        catch
        {
        }
        _jsonChannel.Writer.TryComplete();
        _lanHostChannel.Writer.TryComplete();
        _lanClientChannel.Writer.TryComplete();
        lock (_gate)
        {
            _directChannel.Writer.TryComplete();
            _relayChannel.Writer.TryComplete();
        }
        _cts.Dispose();
    }
}

public enum UdpLinkKind
{
    Punch,
    Direct,
    Relay,
}

/// <summary>统一 socket 上的逻辑链路视图：发送走共享 socket，接收来自对应分类通道。</summary>
public sealed class UdpMuxLink : IDatagramLink
{
    private readonly UnifiedUdpTransport _transport;
    private readonly UdpLinkKind _kind;
    private readonly object _gate = new();
    private EndPoint? _remoteEndPoint;
    private bool _ownsTransport;
    private Action? _onDisposed;
    private int _disposed;

    internal UdpMuxLink(UnifiedUdpTransport transport, Channel<ReceivedDatagram> channel, UdpLinkKind kind, bool ownsTransport, IPEndPoint? remoteEndPoint)
    {
        _transport = transport;
        Channel = channel;
        _kind = kind;
        _ownsTransport = ownsTransport;
        _remoteEndPoint = remoteEndPoint;
    }

    internal Channel<ReceivedDatagram> Channel { get; }

    public EndPoint? LocalEndPoint => _transport.LocalEndPoint;

    public EndPoint? RemoteEndPoint
    {
        get
        {
            lock (_gate)
            {
                return _remoteEndPoint;
            }
        }
        set
        {
            lock (_gate)
            {
                _remoteEndPoint = value;
            }
        }
    }

    public ChannelReader<ReceivedDatagram> Incoming => Channel.Reader;

    /// <summary>会话建立成功后把 socket 生命周期移交给最终 ARQ 连接（失败回退时仍可复用同一 socket）。</summary>
    public void TakeTransportOwnership()
    {
        lock (_gate)
        {
            _ownsTransport = true;
        }
    }

    /// <summary>链路释放时回调（用于释放端点会话租约；共享端点模式下不转移 socket 所有权）。</summary>
    public void SetOnDisposed(Action callback)
    {
        lock (_gate)
        {
            _onDisposed = callback;
        }
    }

    /// <summary>绕过 RemoteEndPoint 直接向指定地址发送（共享 socket 上打洞探测用，不改变控制面默认目标）。</summary>
    public ValueTask SendToAsync(IPEndPoint destination, ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
        => _transport.SendToAsync(datagram, destination, ct);

    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        EndPoint? remote;
        lock (_gate)
        {
            remote = _remoteEndPoint;
        }
        if (remote is null)
        {
            return ValueTask.CompletedTask;
        }
        if (remote is IPEndPoint ipEndPoint)
        {
            return _transport.SendToAsync(datagram, ipEndPoint, ct);
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_kind == UdpLinkKind.Direct)
        {
            _transport.CloseDirect(this);
        }
        else if (_kind == UdpLinkKind.Relay)
        {
            _transport.CloseRelay(this);
        }
        else
        {
            Channel.Writer.TryComplete();
        }
        Action? onDisposed;
        bool owns;
        lock (_gate)
        {
            onDisposed = _onDisposed;
            _onDisposed = null;
            owns = _ownsTransport;
        }
        try
        {
            onDisposed?.Invoke();
        }
        catch
        {
        }
        if (owns)
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
    }
}
