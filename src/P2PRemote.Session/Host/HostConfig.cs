using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Session.Auth;

namespace P2PRemote.Session.Host;

/// <summary>被控端会话准入策略：Off 不接受任何连接；Ask 每次入站会话需本机确认；Allow 仅自动接受已通过服务端/LAN 授权的会话。</summary>
public enum HostAccessPolicy
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

/// <summary>被控端剪贴板策略：Auto 表示同账号 Allow、跨账号 Ask。</summary>
public enum HostClipboardMode
{
    Auto = 0,
    Off = 1,
    Ask = 2,
    Allow = 3,
}

/// <summary>被控端远程命令行（信道 4）策略：Auto 表示同账号 Allow、跨账号 Ask。</summary>
public enum HostShellMode
{
    Auto = 0,
    Off = 1,
    Ask = 2,
    Allow = 3,
}

public static class HostPolicyNames
{
    public static HostAccessPolicy ParseAccess(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" => HostAccessPolicy.Off,
        "allow" => HostAccessPolicy.Allow,
        _ => HostAccessPolicy.Ask,
    };

    public static string ToWire(HostAccessPolicy policy) => policy switch
    {
        HostAccessPolicy.Off => "off",
        HostAccessPolicy.Allow => "allow",
        _ => "ask",
    };

    public static HostClipboardMode ParseClipboard(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" => HostClipboardMode.Off,
        "ask" => HostClipboardMode.Ask,
        "allow" => HostClipboardMode.Allow,
        _ => HostClipboardMode.Auto,
    };

    public static string ToWire(HostClipboardMode mode) => mode switch
    {
        HostClipboardMode.Off => "off",
        HostClipboardMode.Ask => "ask",
        HostClipboardMode.Allow => "allow",
        _ => "auto",
    };

    public static HostShellMode ParseShell(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" => HostShellMode.Off,
        "ask" => HostShellMode.Ask,
        "allow" => HostShellMode.Allow,
        _ => HostShellMode.Auto,
    };

    public static string ToWire(HostShellMode mode) => mode switch
    {
        HostShellMode.Off => "off",
        HostShellMode.Ask => "ask",
        HostShellMode.Allow => "allow",
        _ => "auto",
    };
}

/// <summary>
/// 被控端 Host 配置（默认持久化到 %LocalAppData%\P2PRemote\host.json）。
/// 设备凭证用于 Punch 注册/心跳与 Auth 设备校验；连接密码本地保留一份用于本机界面展示（服务端仅存 scrypt 哈希）。
/// </summary>
public sealed class HostConfig
{
    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("device_secret")]
    public string DeviceSecret { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    /// <summary>登录 token（仅本地配置保存，用于 LAN 同账号 token 准入/调试；设备凭证才是常驻身份）。</summary>
    [JsonPropertyName("account_token")]
    public string AccountToken { get; set; } = string.Empty;

    [JsonPropertyName("connection_password")]
    public string ConnectionPassword { get; set; } = string.Empty;

    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>off / ask / allow，默认 ask（不静默后台接受连接）。</summary>
    [JsonPropertyName("access_policy")]
    public string AccessPolicy { get; set; } = "ask";

    /// <summary>auto / off / ask / allow，默认 auto（同账号允许、跨账号询问）。</summary>
    [JsonPropertyName("clipboard_policy")]
    public string ClipboardPolicy { get; set; } = "auto";

    /// <summary>远程命令行（信道 4）：auto / off / ask / allow，默认 auto（同账号允许、跨账号询问）。</summary>
    [JsonPropertyName("shell_policy")]
    public string ShellPolicy { get; set; } = "auto";

    /// <summary>Windows 被控端 shell 种类：powershell（默认）/ cmd；非 Windows 固定 /bin/sh。</summary>
    [JsonPropertyName("shell_kind")]
    public string ShellKind { get; set; } = "powershell";

    /// <summary>会话结束是否还原被控端屏幕缩放（DPI 档位）；默认还原，防止远控改乱被控端显示。</summary>
    [JsonPropertyName("restore_display_scaling")]
    public bool RestoreDisplayScaling { get; set; } = true;

    [JsonPropertyName("clipboard_allow_sensitive")]
    public bool ClipboardAllowSensitive { get; set; }

    /// <summary>是否允许被控端经信道 2 注入远程键盘鼠标（默认开启；仅交互式桌面会话实际可用）。</summary>
    [JsonPropertyName("input_injection_enabled")]
    public bool InputInjectionEnabled { get; set; } = true;

    /// <summary>是否允许音频采集回传（信道 6 WASAPI loopback，默认开启）。</summary>
    [JsonPropertyName("audio_capture_enabled")]
    public bool AudioCaptureEnabled { get; set; } = true;

    /// <summary>是否允许控制端请求被控端主输出静音（host.mute，默认开启；会话结束按 restore_host_audio_on_exit 还原）。</summary>
    [JsonPropertyName("allow_host_mute")]
    public bool AllowHostMute { get; set; } = true;

    /// <summary>会话结束是否还原被控端静音状态（默认还原；false 时保持控制端设置的静音）。</summary>
    [JsonPropertyName("restore_host_audio_on_exit")]
    public bool RestoreHostAudioOnExit { get; set; } = true;

    /// <summary>是否允许控制端锁定被控端键鼠（host.lock，默认关闭——安全敏感功能，需被控端显式允许）。</summary>
    [JsonPropertyName("allow_input_lock")]
    public bool AllowInputLock { get; set; }

    /// <summary>是否允许隐私屏请求（privacy.screen，默认关闭；完整隐私屏需 IddCx 虚拟屏驱动支持，规划中）。</summary>
    [JsonPropertyName("allow_privacy_screen")]
    public bool AllowPrivacyScreen { get; set; }

    /// <summary>隐私屏尽力而为策略：lock（锁定工作站，默认）/ monitor_off（关闭显示器，本地输入会重新点亮）。</summary>
    [JsonPropertyName("privacy_screen_mode")]
    public string PrivacyScreenMode { get; set; } = "lock";

    [JsonPropertyName("file_transfer_enabled")]
    public bool FileTransferEnabled { get; set; } = true;

    /// <summary>文件传输根目录；为空时使用配置目录下 files。</summary>
    [JsonPropertyName("file_transfer_root")]
    public string FileTransferRoot { get; set; } = string.Empty;

    [JsonPropertyName("file_transfer_allow_upload")]
    public bool FileTransferAllowUpload { get; set; } = true;

    [JsonPropertyName("file_transfer_allow_download")]
    public bool FileTransferAllowDownload { get; set; } = true;

    [JsonPropertyName("file_transfer_allow_mkdir")]
    public bool FileTransferAllowMkdir { get; set; } = true;

    [JsonPropertyName("port_mapping_allow_non_loopback_targets")]
    public bool PortMappingAllowNonLoopbackTargets { get; set; }

    [JsonPropertyName("port_mapping_allowed_hosts")]
    public string PortMappingAllowedHosts { get; set; } = string.Empty;

    /// <summary>auto（专用网络开/公用网络关） / on / off。</summary>
    [JsonPropertyName("lan_mode")]
    public string LanMode { get; set; } = "auto";

    [JsonPropertyName("lan_admission_policy")]
    public string LanAdmissionPolicy { get; set; } = "same_account_and_device_code";

    [JsonPropertyName("lan_bind_address")]
    public string LanBindAddress { get; set; } = "0.0.0.0";

    [JsonPropertyName("lan_port")]
    public int LanPort { get; set; } = Lan.LanConstants.DefaultPort;

    [JsonPropertyName("lan_extra_discovery")]
    public List<string> LanExtraDiscovery { get; set; } = new();

    [JsonPropertyName("lan_include_loopback_interfaces")]
    public bool LanIncludeLoopbackInterfaces { get; set; }

    [JsonPropertyName("display_control_enabled")]
    public bool DisplayControlEnabled { get; set; } = true;

    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 60;

    [JsonPropertyName("bitrate_bps")]
    public int BitRate { get; set; } = 20_000_000;

    [JsonPropertyName("start_minimized")]
    public bool StartMinimized { get; set; }

    // 自动更新偏好单独存放于 update/preferences.json（见 UpdatePreferencesStore），不塞进 Host 配置。

    // 可选服务端端点覆盖（默认线上地址；测试/内网部署可覆盖）
    [JsonPropertyName("auth_host")]
    public string? AuthHost { get; set; }

    [JsonPropertyName("auth_port")]
    public int? AuthPort { get; set; }

    [JsonPropertyName("punch_host")]
    public string? PunchHost { get; set; }

    [JsonPropertyName("punch_port")]
    public int? PunchPort { get; set; }

    [JsonPropertyName("relay_host")]
    public string? RelayHost { get; set; }

    [JsonPropertyName("relay_port")]
    public int? RelayPort { get; set; }

    [JsonPropertyName("relay_tcp_host")]
    public string? RelayTcpHost { get; set; }

    [JsonPropertyName("relay_tcp_port")]
    public int? RelayTcpPort { get; set; }

    // 中继传输优先级：tcp_first（默认）/ udp_first / tcp_only / udp_only
    [JsonPropertyName("relay_transport")]
    public string? RelayTransport { get; set; }

    /// <summary>
    /// 是否允许中继回退（allow_relay）。默认 false：中继服务器带宽受限（frp 出口 ~1Mbps），
    /// LAN/打洞直连失败时直接报错（RELAY_DISABLED），不回退中继；true 时保持 LAN &gt; WAN &gt; Relay 回退。
    /// </summary>
    [JsonPropertyName("allow_relay")]
    public bool AllowRelay { get; set; }

    public HostAccessPolicy AccessPolicyValue => HostPolicyNames.ParseAccess(AccessPolicy);

    public HostClipboardMode ClipboardModeValue => HostPolicyNames.ParseClipboard(ClipboardPolicy);

    public HostShellMode ShellModeValue => HostPolicyNames.ParseShell(ShellPolicy);

    public ServerEndpoints BuildEndpoints()
    {
        ServerEndpoints d = ServerEndpoints.Default;
        return new ServerEndpoints
        {
            AuthHost = string.IsNullOrWhiteSpace(AuthHost) ? d.AuthHost : AuthHost!.Trim(),
            AuthPort = AuthPort is > 0 ? AuthPort.Value : d.AuthPort,
            PunchHost = string.IsNullOrWhiteSpace(PunchHost) ? d.PunchHost : PunchHost!.Trim(),
            PunchPort = PunchPort is > 0 ? PunchPort.Value : d.PunchPort,
            RelayHost = string.IsNullOrWhiteSpace(RelayHost) ? d.RelayHost : RelayHost!.Trim(),
            RelayPort = RelayPort is > 0 ? RelayPort.Value : d.RelayPort,
            RelayTcpHost = string.IsNullOrWhiteSpace(RelayTcpHost) ? d.RelayTcpHost : RelayTcpHost!.Trim(),
            RelayTcpPort = RelayTcpPort is > 0 ? RelayTcpPort.Value : d.RelayTcpPort,
        };
    }

    /// <summary>解析 relay_transport 配置（udp_first/tcp_first/tcp_only/udp_only）；非法或为空时 UdpFirst（TCP 中继 63188 实测不可用，TcpFirst 会白白耗 5s 并推迟 UDP 中继会合）。</summary>
    public RelayTransportPreference ResolveRelayTransportPreference() => (RelayTransport ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "tcp_first" => RelayTransportPreference.TcpFirst,
        "tcp-first" => RelayTransportPreference.TcpFirst,
        "udp_first" => RelayTransportPreference.UdpFirst,
        "udp-first" => RelayTransportPreference.UdpFirst,
        "tcp_only" => RelayTransportPreference.TcpOnly,
        "tcp-only" => RelayTransportPreference.TcpOnly,
        "udp_only" => RelayTransportPreference.UdpOnly,
        "udp-only" => RelayTransportPreference.UdpOnly,
        _ => RelayTransportPreference.UdpFirst,
    };

    public string ResolveFileRoot(string configDirectory)
    {
        if (!string.IsNullOrWhiteSpace(FileTransferRoot))
        {
            return FileTransferRoot.Trim();
        }
        return Path.Combine(configDirectory, "files");
    }

    public HostConfig Clone()
    {
        HostConfig copy = (HostConfig)MemberwiseClone();
        copy.LanExtraDiscovery = new List<string>(LanExtraDiscovery ?? new List<string>());
        return copy;
    }
}

/// <summary>Host 配置读写（原子写入，损坏时回退默认配置）。</summary>
public sealed class HostConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public HostConfigStore(string? path = null)
    {
        FilePath = string.IsNullOrWhiteSpace(path) ? DefaultPath() : Path.GetFullPath(path);
    }

    public string FilePath { get; }

    public string DirectoryPath
    {
        get
        {
            string? dir = Path.GetDirectoryName(FilePath);
            return string.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir;
        }
    }

    public string LanIdentityPath => Path.Combine(DirectoryPath, "lan_identity.json");

    public string LanTrustPath => Path.Combine(DirectoryPath, "lan_trust.json");

    public static string DefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        return Path.Combine(root, "P2PRemote", "host.json");
    }

    public HostConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                HostConfig? config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(FilePath, Encoding.UTF8), JsonOptions);
                if (config is not null)
                {
                    Normalize(config);
                    return config;
                }
            }
        }
        catch
        {
            // 损坏的配置回退默认值，不覆盖原文件，便于用户手工修复。
        }
        var created = new HostConfig();
        Normalize(created);
        return created;
    }

    public void Save(HostConfig config)
    {
        Normalize(config);
        Directory.CreateDirectory(DirectoryPath);
        string json = JsonSerializer.Serialize(config, JsonOptions);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static void Normalize(HostConfig config)
    {
        config.DeviceId = (config.DeviceId ?? string.Empty).Trim();
        config.DeviceSecret = (config.DeviceSecret ?? string.Empty).Trim();
        config.Username = (config.Username ?? string.Empty).Trim();
        config.AccountToken = config.AccountToken ?? string.Empty;
        config.ConnectionPassword = config.ConnectionPassword ?? string.Empty;
        config.DeviceName = string.IsNullOrWhiteSpace(config.DeviceName) ? Environment.MachineName : config.DeviceName.Trim();
        config.AccessPolicy = HostPolicyNames.ToWire(HostPolicyNames.ParseAccess(config.AccessPolicy));
        config.ClipboardPolicy = HostPolicyNames.ToWire(HostPolicyNames.ParseClipboard(config.ClipboardPolicy));
        config.ShellPolicy = HostPolicyNames.ToWire(HostPolicyNames.ParseShell(config.ShellPolicy));
        config.ShellKind = string.IsNullOrWhiteSpace(config.ShellKind)
            ? "powershell"
            : (config.ShellKind.Trim().ToLowerInvariant() == "cmd" ? "cmd" : "powershell");
        config.FileTransferRoot = (config.FileTransferRoot ?? string.Empty).Trim();
        config.PortMappingAllowedHosts = config.PortMappingAllowedHosts ?? string.Empty;
        config.LanMode = string.IsNullOrWhiteSpace(config.LanMode) ? "auto" : config.LanMode.Trim().ToLowerInvariant();
        config.LanAdmissionPolicy = string.IsNullOrWhiteSpace(config.LanAdmissionPolicy)
            ? "same_account_and_device_code"
            : config.LanAdmissionPolicy.Trim().ToLowerInvariant();
        config.LanBindAddress = string.IsNullOrWhiteSpace(config.LanBindAddress) ? "0.0.0.0" : config.LanBindAddress.Trim();
        config.LanPort = config.LanPort is > 0 and <= 65535 ? config.LanPort : Lan.LanConstants.DefaultPort;
        config.LanExtraDiscovery ??= new List<string>();
        config.Fps = Math.Clamp(config.Fps <= 0 ? 60 : config.Fps, 1, 240);
        config.BitRate = config.BitRate <= 0 ? 20_000_000 : config.BitRate;
        config.PrivacyScreenMode = string.IsNullOrWhiteSpace(config.PrivacyScreenMode)
            ? "lock"
            : (config.PrivacyScreenMode.Trim().ToLowerInvariant() == "monitor_off" ? "monitor_off" : "lock");
    }
}

/// <summary>被控端当前/最近会话摘要（供本机最小 UI 与日志展示）。</summary>
public sealed class HostSessionInfo
{
    public string ControllerDeviceId { get; init; } = string.Empty;
    public string? ControllerName { get; init; }
    public string Path { get; init; } = "unknown";
    public string AuthMode { get; init; } = string.Empty;
    public bool SameAccount { get; init; }
    public string? PeerEndPoint { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    public string DisplayController =>
        string.IsNullOrEmpty(ControllerDeviceId) || ControllerDeviceId == "未知（WAN）"
            ? $"未知设备（{(string.IsNullOrEmpty(PeerEndPoint) ? "对端" : PeerEndPoint)}）"
            : ControllerDeviceId;
}

public sealed class HostSessionRunResult
{
    public HostSessionStats Video { get; init; } = new();
    public int InputEventsReceived { get; init; }
    public int InputEventsInjected { get; init; }
}

/// <summary>被控端运行状态快照。</summary>
public sealed class HostRuntimeInfo
{
    public string DeviceId { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string ConnectionPassword { get; init; } = string.Empty;
    public HostAccessPolicy Policy { get; init; }
    public bool Listening { get; init; }
    public HostSessionInfo? CurrentSession { get; init; }
    public string? LastError { get; init; }
    public HostSessionRunResult? LastSession { get; init; }
    public int SessionsServed { get; init; }
    public string? LastPath { get; init; }
    public bool ClipboardAvailable { get; init; }
    public bool InputInjectionAvailable { get; init; }
    public bool Provisioned { get; init; }
    public bool Busy => CurrentSession is not null;
}

/// <summary>本机 Ask 策略确认请求（仅包含连接元信息，不包含内容/密码）。</summary>
public sealed class HostApprovalRequest
{
    public string DeviceId { get; init; } = string.Empty;
    public string ControllerDeviceId { get; init; } = string.Empty;
    public string? PeerEndPoint { get; init; }
    public string Path { get; init; } = "unknown";
    public string AuthMode { get; init; } = string.Empty;
    public bool SameAccount { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class HostProvisionResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public HostConfig? Config { get; init; }
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

/// <summary>
/// Host 首次绑定/重新登录：Auth 登录 → 复用或创建本机设备 → 同步连接密码到服务端 → 保存配置。
/// 常驻运行时使用保存的设备凭证注册打洞/心跳与校验，不需要保存账号密码。
/// </summary>
public static class HostProvisioner
{
    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";

    public static string GenerateConnectionPassword(int length = 10)
    {
        length = Math.Clamp(length, 6, 128);
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = PasswordAlphabet[Random.Shared.Next(PasswordAlphabet.Length)];
        }
        return new string(chars);
    }

    public static async Task<HostProvisionResult> ProvisionAsync(
        HostConfig config,
        HostConfigStore store,
        string username,
        string accountPassword,
        string? connectionPassword = null,
        bool register = false,
        ServerEndpoints? endpoints = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(accountPassword))
        {
            return new HostProvisionResult { Ok = false, Error = "账号与密码不能为空" };
        }
        username = username.Trim();
        ServerEndpoints ep = endpoints ?? config.BuildEndpoints();
        await using var auth = new AuthClient(ep);
        try
        {
            if (register)
            {
                AuthResult reg = await auth.RegisterAsync(username, accountPassword, null, null, ct).ConfigureAwait(false);
                if (!reg.Ok && !string.IsNullOrEmpty(reg.Error) && !reg.Error.Contains("已存在", StringComparison.Ordinal))
                {
                    return new HostProvisionResult { Ok = false, Error = reg.Error };
                }
                log?.Invoke(reg.Ok ? $"[setup] 账号 {username} 注册成功" : $"[setup] 账号 {username} 已存在，继续登录");
            }

            LoginResult login = await auth.LoginAsync(username, accountPassword, ct).ConfigureAwait(false);
            if (!login.Ok || string.IsNullOrEmpty(login.Token))
            {
                return new HostProvisionResult { Ok = false, Error = login.Error ?? "登录失败" };
            }

            IReadOnlyList<DeviceInfo> devices = login.Devices;
            bool storedValid = !string.IsNullOrEmpty(config.DeviceId) && !string.IsNullOrEmpty(config.DeviceSecret);
            bool storedInAccount = storedValid && devices.Any(d => d.DeviceId == config.DeviceId);
            if (!storedInAccount)
            {
                AuthResult created = await auth.CreateDeviceAsync(login.Token, ct).ConfigureAwait(false);
                if (!created.Ok || string.IsNullOrEmpty(created.DeviceId) || string.IsNullOrEmpty(created.DeviceSecret))
                {
                    return new HostProvisionResult { Ok = false, Error = created.Error ?? "申请本机设备失败" };
                }
                config.DeviceId = created.DeviceId;
                config.DeviceSecret = created.DeviceSecret;
                log?.Invoke($"[setup] 已为账号 {username} 创建并绑定本机设备 {config.DeviceId}");
            }

            config.Username = username;
            config.AccountToken = login.Token;
            if (string.IsNullOrWhiteSpace(config.DeviceName))
            {
                config.DeviceName = Environment.MachineName;
            }

            string password = !string.IsNullOrEmpty(connectionPassword) ? connectionPassword : config.ConnectionPassword;
            if (string.IsNullOrEmpty(password))
            {
                password = GenerateConnectionPassword();
            }
            if (password.Length is < 6 or > 128)
            {
                return new HostProvisionResult { Ok = false, Error = "连接密码需为 6-128 位" };
            }

            DevicePasswordResult setPassword = await auth.SetDevicePasswordAsync(config.DeviceId, config.DeviceSecret, password, ct).ConfigureAwait(false);
            if (!setPassword.Ok)
            {
                string suffix = setPassword.HttpStatus == 429 && setPassword.RetryAfterSeconds is int sec ? $"（请 {sec} 秒后重试）" : string.Empty;
                return new HostProvisionResult { Ok = false, Error = $"同步连接密码失败: {setPassword.Error}{suffix}" };
            }
            config.ConnectionPassword = password;
            store.Save(config);
            log?.Invoke($"[setup] 设备 {config.DeviceId} 已绑定账号 {username}，连接密码已同步到服务端");
            return new HostProvisionResult { Ok = true, Config = config, Devices = devices };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HostProvisionResult { Ok = false, Error = $"认证服务不可用: {ex.Message}" };
        }
    }

    public static IReadOnlyList<string> ParseHostList(string? text)
    {
        return (text ?? string.Empty)
            .Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    public static IReadOnlyList<IPEndPoint> ParseEndpoints(IEnumerable<string> values)
    {
        var result = new List<IPEndPoint>();
        foreach (string value in values)
        {
            if (IPEndPoint.TryParse(value.Trim(), out IPEndPoint? ep) && ep is not null)
            {
                result.Add(ep);
            }
        }
        return result;
    }
}
