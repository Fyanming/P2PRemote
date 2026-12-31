namespace P2PRemote.App.Models;

/// <summary>本机设置（持久化到 %LocalAppData%\P2PRemote\settings.json）。</summary>
public sealed class AppSettings
{
    // 显示与画质
    public int ResolutionIndex { get; set; } = 0;   // 0 自适应 / 1 1920x1080 / 2 2560x1600 / 3 3840x2160
    public int ScaleIndex { get; set; } = 0;        // 0 适应窗口 / 1 100% / 2 125% / 3 150% / 4 200%
    public int Fps { get; set; } = 60;              // 30 / 60 / 120
    public int QualityIndex { get; set; } = 2;      // 0 自动 / 1 流畅 / 2 高清 / 3 真彩
    public bool HardwareAcceleration { get; set; } = true;

    // 远控与安全（本机持久化策略开关；与账号同步需服务端支持，见 TODO）
    public bool AutoConnectSameAccount { get; set; } = true;
    public bool AllowCrossAccount { get; set; } = true;
    public bool ConfirmBeforeControl { get; set; }
    public bool KeepCaptureOnMonitorOff { get; set; } = true;
    public bool VirtualDisplayEnabled { get; set; } = true;
    public bool ShowDesktopWallpaperOnCards { get; set; } = true;
    public bool FileTransferEnabled { get; set; } = true;
    public bool ClipboardSyncEnabled { get; set; } = true;
    // 0 自动（同账号允许/跨账号询问） / 1 始终允许 / 2 始终询问 / 3 关闭
    public int ClipboardHostPolicy { get; set; }
    public bool ClipboardAllowSensitiveContent { get; set; }
    public bool PortMappingAllowNonLoopback { get; set; }
    public string PortMappingAllowedHosts { get; set; } = string.Empty;
    public bool AutoLockOnDisconnect { get; set; }
    public bool ShowNetworkStatus { get; set; } = true;
    public bool HideFloatingOrbOnFullscreen { get; set; }

    // LAN 直连：auto=专用网络开/公用网络关；on/off 显式覆盖
    public string LanMode { get; set; } = "auto";
    // LAN 准入策略：off / same_account_only / same_account_and_device_code
    public string LanAdmissionPolicy { get; set; } = "same_account_and_device_code";

    // 中继回退开关：默认关闭（中继服务器带宽受限，建议直连）；开启后保持 LAN > WAN > Relay 回退
    public bool RelayEnabled { get; set; }

    // 自动更新偏好单独存放于 update/preferences.json（见 UpdatePreferencesStore），不写入本设置文件。

    // 远控快捷键（动作 → 组合键字符串，如 "全屏 / 退出全屏" → "Ctrl+Alt+F"）
    public Dictionary<string, string> ShortcutKeys { get; set; } = DefaultShortcutKeys();

    public static Dictionary<string, string> DefaultShortcutKeys() => new(StringComparer.Ordinal)
    {
        ["全屏 / 退出全屏"] = "Ctrl+Alt+F",
        ["显示 / 隐藏控制中心"] = "Ctrl+Alt+C",
        ["切换显示屏"] = "Ctrl+Alt+Right",
        ["创建 / 切换虚拟屏"] = "Ctrl+Alt+V",
        ["锁定被控端键鼠"] = "Ctrl+Alt+L",
        ["静音 / 取消静音"] = "Ctrl+Alt+M",
        ["截取远程屏幕"] = "Ctrl+Alt+S",
    };

    // 主窗口尺寸/位置记忆（缺失时使用紧凑默认尺寸并居中）
    public WindowPlacement Window { get; set; } = new();

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}
