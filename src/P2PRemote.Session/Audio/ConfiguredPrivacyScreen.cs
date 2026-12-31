namespace P2PRemote.Session.Audio;

/// <summary>
/// 按 HostConfig（privacy_screen_mode）应用模式的隐私屏包装；无平台实现时如实返回不支持。
/// 完整隐私屏需 IddCx 虚拟屏驱动支持（规划中）；当前仅为尽力而为策略：
/// lock=锁定工作站（远端抓屏将切换到锁屏/登录界面），monitor_off=关闭显示器（本地输入会重新点亮）。
/// </summary>
public sealed class ConfiguredPrivacyScreen : IHostPrivacyScreen
{
    private readonly IHostPrivacyScreen? _inner;
    private readonly string _mode;

    public ConfiguredPrivacyScreen(IHostPrivacyScreen? inner, string mode)
    {
        _inner = inner;
        _mode = string.IsNullOrWhiteSpace(mode) ? "lock" : mode.Trim().ToLowerInvariant();
    }

    public string Mode => _mode;

    public Task<PrivacyScreenResult> ApplyAsync(bool enable, string? mode, CancellationToken ct)
    {
        if (_inner is null)
        {
            return Task.FromResult(new PrivacyScreenResult(false, _mode, null, "被控端平台不支持隐私屏"));
        }
        return _inner.ApplyAsync(enable, mode ?? _mode, ct);
    }
}
