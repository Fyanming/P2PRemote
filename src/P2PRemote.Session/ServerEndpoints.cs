using System.Net;

namespace P2PRemote.Session;

/// <summary>
/// 服务端地址（8.163.29.60 提供 HTTP 认证 TCP 10163，47.114.87.165 提供打洞协调 UDP 3478 与应急中继）。
/// 中继默认直连公网 47.114.87.165（UDP 63187 / TCP 63188，不经 frp）；原 8.163.29.60:63187(UDP)/10164(TCP)
/// 走 frp 隧道、带宽 ~1Mbps，仅保留为显式配置/命令行覆盖值，不再作为默认。
/// 未配置/服务端未启用 TCP 中继时客户端自动回退 UDP 中继。
/// </summary>
public sealed class ServerEndpoints
{
    public string AuthHost { get; init; } = "8.163.29.60";
    public int AuthPort { get; init; } = 10163;

    public string PunchHost { get; init; } = "47.114.87.165";
    public int PunchPort { get; init; } = 3478;

    public string RelayHost { get; init; } = "47.114.87.165";
    public int RelayPort { get; init; } = 63187;

    public string RelayTcpHost { get; init; } = "47.114.87.165";
    public int RelayTcpPort { get; init; } = 63188;

    /// <summary>
    /// 遗留中继主机（8.163.29.60，经 frp）。该中继已停用且实测无响应；
    /// 旧版打洞服务器未设置 P2P_RELAY_PUBLIC_HOST 时会把它作为 relay_host 下发，
    /// 客户端识别到该地址时回退到配置默认中继（47.114.87.165:63187）。
    /// </summary>
    public const string LegacyRelayHost = "8.163.29.60";

    public static ServerEndpoints Default { get; } = new();

    public IPEndPoint PunchEndPoint => new(IPAddress.Parse(PunchHost), PunchPort);
    public IPEndPoint RelayEndPoint => new(IPAddress.Parse(RelayHost), RelayPort);
    public IPEndPoint RelayTcpEndPoint => new(IPAddress.Parse(RelayTcpHost), RelayTcpPort);
}
