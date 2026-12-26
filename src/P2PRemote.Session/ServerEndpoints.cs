using System.Net;

namespace P2PRemote.Session;

/// <summary>
/// 服务端地址（与线上一致：8.163.29.60 提供 HTTP 认证 TCP 10163 与中继 UDP 63187，47.114.87.165 提供打洞协调 UDP 3478）。
/// </summary>
public sealed class ServerEndpoints
{
    public string AuthHost { get; init; } = "8.163.29.60";
    public int AuthPort { get; init; } = 10163;

    public string PunchHost { get; init; } = "47.114.87.165";
    public int PunchPort { get; init; } = 3478;

    public string RelayHost { get; init; } = "8.163.29.60";
    public int RelayPort { get; init; } = 63187;

    public static ServerEndpoints Default { get; } = new();

    public IPEndPoint PunchEndPoint => new(IPAddress.Parse(PunchHost), PunchPort);
    public IPEndPoint RelayEndPoint => new(IPAddress.Parse(RelayHost), RelayPort);
}
