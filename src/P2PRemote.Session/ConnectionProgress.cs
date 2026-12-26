namespace P2PRemote.Session;

/// <summary>连接协商阶段（客户端本地观察，不进入线协议）。</summary>
public enum ConnectionStage
{
    /// <summary>本地准备/凭证校验；UI 占位显示“连接中”，不属于四个主阶段。</summary>
    Preparing,

    /// <summary>WAN 打洞：登记、授权取票、请求、探测。</summary>
    Punching,

    /// <summary>LAN 发现/建链 或 WAN 直连 ARQ 握手。</summary>
    Direct,

    /// <summary>中继会话就绪 + 中继 ARQ 握手。</summary>
    Relay,

    /// <summary>ARQ 已建立，等待 start_video / hello / 首帧。</summary>
    WaitingFirstFrame,
}

/// <summary>实际或候选的连接路径；UI 显示 LAN Direct / WAN Direct / Relay。</summary>
public enum ConnectionPath
{
    Unknown,
    LanDirect,
    WanDirect,
    Relay,
}

/// <summary>
/// 连接进度快照：由 ConnectionNegotiator 在协商线程同步回调产生。
/// 不包含设备密钥、票据、密码、IP 等敏感信息；仅用于客户端本地展示与等待状态机。
/// </summary>
public sealed record ConnectionProgress(
    long Sequence,
    ConnectionStage Stage,
    ConnectionPath CandidatePath,
    ConnectionPath? ConfirmedPath,
    string Detail);

public static class ConnectionPathExtensions
{
    /// <summary>路径展示名（等待画面/路径 chip）：LAN Direct / WAN Direct / Relay。</summary>
    public static string ToDisplayName(this ConnectionPath path) => path switch
    {
        ConnectionPath.LanDirect => "LAN Direct",
        ConnectionPath.WanDirect => "WAN Direct",
        ConnectionPath.Relay => "Relay",
        _ => "链路选择中",
    };

    /// <summary>顶层工具栏连接类型文案，与等待画面使用同一类型化路径来源。</summary>
    public static string ToConnectionTypeText(this ConnectionPath path) => path switch
    {
        ConnectionPath.LanDirect => "LAN Direct",
        ConnectionPath.WanDirect => "WAN Direct",
        ConnectionPath.Relay => "Relay",
        _ => "连接中",
    };

    /// <summary>兼容既有 LastPath 字符串（lan / direct / relay）。</summary>
    public static ConnectionPath FromLastPath(string? lastPath) => lastPath switch
    {
        "lan" => ConnectionPath.LanDirect,
        "direct" => ConnectionPath.WanDirect,
        "relay" => ConnectionPath.Relay,
        _ => ConnectionPath.Unknown,
    };
}
