using P2PRemote.App.Infrastructure;

namespace P2PRemote.App.Models;

public enum DevicePresence
{
    Unknown,
    Online,
    Offline,
}

/// <summary>
/// 设备列表条目。同账号设备来自认证服务 GET /api/device；
/// 在线状态与分辨率/系统信息需打洞服务/被控端上报能力（尚未接入），因此非本机设备初始显示“同账号”而非伪造在线状态。
/// </summary>
public sealed class DeviceModel : ObservableObject
{
    private bool _isSelected;
    private DevicePresence _presence;
    private string? _wallpaperUri;

    private string _displayName = string.Empty;

    public string DeviceId { get; init; } = string.Empty;
    public bool IsLocal { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetProperty(ref _displayName, value))
            {
                OnPropertyChanged(nameof(Initial));
            }
        }
    }
    public string WallpaperKey { get; init; } = "home";
    public string SpecText { get; init; } = string.Empty;
    public string SecondaryText { get; init; } = string.Empty;
    public string Initial => string.IsNullOrEmpty(DisplayName) ? "P" : DisplayName[..1];

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public DevicePresence Presence
    {
        get => _presence;
        set
        {
            if (SetProperty(ref _presence, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(IsOnline));
                OnPropertyChanged(nameof(IsOffline));
                OnPropertyChanged(nameof(IsUnknown));
                OnPropertyChanged(nameof(IsConnectable));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(HeroCapsuleText));
                OnPropertyChanged(nameof(HeroCtaText));
            }
        }
    }

    public string? WallpaperUri
    {
        get => _wallpaperUri;
        set
        {
            if (SetProperty(ref _wallpaperUri, value))
            {
                OnPropertyChanged(nameof(HasWallpaper));
            }
        }
    }

    public bool HasWallpaper => !string.IsNullOrEmpty(WallpaperUri);

    public bool IsOnline => Presence == DevicePresence.Online;
    public bool IsOffline => Presence == DevicePresence.Offline;
    public bool IsUnknown => Presence == DevicePresence.Unknown;

    /// <summary>在线状态仅作提示，不再因一次失败禁用连接入口（离线也可点击重试）。</summary>
    public bool IsConnectable => !IsLocal;
    public bool CanConnect => !IsLocal;

    public string StatusKind => Presence switch
    {
        DevicePresence.Online => "online",
        DevicePresence.Offline => "offline",
        _ => "unknown",
    };

    public string StatusText => Presence switch
    {
        DevicePresence.Online => "在线",
        DevicePresence.Offline => "离线",
        _ => "同账号",
    };

    public string FormattedCode => FormatDeviceCode(DeviceId);

    public string HeroCapsuleText => IsLocal
        ? $"本机设备 · {FormattedCode}"
        : Presence switch
        {
            DevicePresence.Online => "在线 · 可发起远控",
            DevicePresence.Offline => "离线 · 点击可重试",
            _ => "同账号 · 检测中",
        };

    public string HeroCtaText => !IsLocal && IsOffline ? "重试连接  →" : "进入桌面  →";

    public static string FormatDeviceCode(string deviceId)
    {
        string digits = new(deviceId.Where(char.IsDigit).ToArray());
        if (digits.Length == 9)
        {
            return $"{digits[..3]} {digits[3..6]} {digits[6..]}";
        }
        return deviceId;
    }

    /// <summary>
    /// TODO(壁纸服务)：设计基线要求卡片背景 = 被控端当前桌面壁纸（由被控端上报 1600x900 JPEG）。服务端 /wallpaper/{deviceId} 接口已实现（见 server/auth §2.5），
    /// 客户端上报/拉取接线待后续任务；当前按设备码映射到仓库内置演示壁纸占位，开关关闭或未映射时返回 null 由界面回退品牌渐变。
    /// </summary>
    public void ApplyWallpaper(bool enabled, bool useLocalOnly = false)
    {
        if (!enabled)
        {
            WallpaperUri = null;
            return;
        }
        if (IsLocal)
        {
            WallpaperUri = WallpaperPack("home");
            return;
        }
        string[] keys = { "cabin", "company", "studio", "study", "home" };
        int hash = 17;
        foreach (char c in DeviceId)
        {
            hash = unchecked(hash * 31 + c);
        }
        int index = Math.Abs(hash) % keys.Length;
        WallpaperUri = WallpaperPack(keys[index]);
    }

    private static string WallpaperPack(string key) => $"pack://application:,,,/Assets/Wallpapers/wallpaper-{key}.jpg";
}
