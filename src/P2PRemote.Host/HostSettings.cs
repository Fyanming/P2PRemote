using System.IO;
namespace P2PRemote.Host;

/// <summary>
/// 被控端本机设置（仅本机 UI 可修改；API/控制端不能修改这些值）。
/// 保守默认（D5/D7）：允许 Agent 操作默认关、逐条确认强制开、管理员默认关、无人值守恒关。
/// </summary>
public sealed class HostSettings
{
    public string HostId { get; set; } = string.Empty;
    public string HostVersion { get; set; } = "0.3.0";

    /// <summary>允许 Agent 操作（默认关，需本机用户显式开启）。</summary>
    public bool AgentEnabled { get; set; }

    /// <summary>逐条确认强制开启，不提供关闭入口（D5）。</summary>
    public bool RequirePerCommandConfirm => true;

    private volatile bool _adminAllowed;

    /// <summary>允许管理员权限请求（默认关，仅本机设置页可开；开启后仍需每次会话本机确认）。关闭立即通知活动会话撤销管理员模式。</summary>
    public bool AdminAllowed
    {
        get => _adminAllowed;
        set
        {
            bool changed = _adminAllowed != value;
            _adminAllowed = value;
            if (changed)
            {
                try
                {
                    AdminAllowedChanged?.Invoke(value);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>AdminAllowed 变更通知（P0-03：关闭后会话级管理员模式立即失效）。</summary>
    public event Action<bool>? AdminAllowedChanged;

    /// <summary>仅测试/诊断：覆盖 Host 提权判定（生产为 null，始终读取进程令牌 TokenElevation；标准用户/降权令牌不可授予管理员能力）。</summary>
    public bool? ElevatedOverride { get; set; }

    /// <summary>无人值守恒为 false（MVP 禁止）。</summary>
    public bool UnattendedAllowed => false;

    /// <summary>单条命令确认超时（毫秒，默认 60s；超时拒绝）。</summary>
    public int ConfirmTimeoutMs { get; set; } = 60_000;

    public int MaxConcurrentJobs { get; set; } = 1;
    public int MaxOutputBytes { get; set; } = 1024 * 1024;
    public int MaxTimeoutMs { get; set; } = 300_000;
    public int DefaultTimeoutMs { get; set; } = 60_000;
    public int MaxCommandBytes { get; set; } = 16 * 1024;
    public int PolicyVersion { get; set; } = 1;

    /// <summary>审计目录：默认 %ProgramData%\P2PRemote\audit（测试可覆盖）。</summary>
    public string AuditDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "P2PRemote",
        "audit");

    public int AuditRetentionDays { get; set; } = 90;

    /// <summary>取消宽限（毫秒）：先优雅停止，超时后强杀进程树（默认 3s）。</summary>
    public int CancelGraceMs { get; set; } = 3000;
}
