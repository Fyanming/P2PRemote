namespace P2PRemote.App.Models;

public sealed class AccountSession
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceSecret { get; set; } = string.Empty;
    /// <summary>本机是否已通过设置密码接口写入过连接密码（服务端不提供查询接口，仅本地记录）。</summary>
    public bool LocalPasswordSet { get; set; }
    /// <summary>登录时是否勾选“30 天内免登录”。</summary>
    public bool Remember { get; set; } = true;
}
