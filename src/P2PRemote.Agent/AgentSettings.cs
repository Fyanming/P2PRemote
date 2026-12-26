using System.Text.Json.Serialization;

namespace P2PRemote.Agent;

/// <summary>控制端本机 API 设置（§4.3.4）。只读字段仅客户端设置页可改；PATCH 仅允许改 allowedDeviceIds 等控制端约束。</summary>
public sealed class AgentSettings
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; } = 47821;
    public bool ApiEnabled { get; set; }
    public bool TokenConfigured { get; set; }

    /// <summary>允许操作的设备列表；空数组表示不允许任何设备（保守默认）。</summary>
    public List<string> AllowedDeviceIds { get; set; } = new();

    public int MaxConcurrentSessions { get; set; } = 4;
    public int DefaultTimeoutMs { get; set; } = 60_000;
    public int MaxOutputBytes { get; set; } = 1024 * 1024;

    /// <summary>管理员请求总开关：仅设置页可改，API PATCH 不可修改（默认 false）。</summary>
    public bool AllowAdminRequest { get; set; }

    public int RateLimitPerRequestMinute { get; set; } = 120;
    public int DefaultWaitMs { get; set; } = 20_000;
    public int MaxBodyBytes { get; set; } = 64 * 1024;
    public int WsMaxBufferedBytes { get; set; } = 4 * 1024 * 1024;
    public int MaxWsConnections { get; set; } = 32;
    public int MaxTotalOutputBufferBytes { get; set; } = 8 * 1024 * 1024;
    public int AuditRetentionDays { get; set; } = 90;
    public string AuditDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "P2PRemote",
        "audit");
    public string CurrentDeviceId { get; set; } = string.Empty;
    public int ReconnectMaxAttempts { get; set; } = 4;
    public int[] ReconnectBackoffMs { get; set; } = [1000, 2000, 4000, 8000];

    /// <summary>API 不允许修改的只读字段名（PATCH 出现即 400 VALIDATION_ERROR）。</summary>
    public static readonly string[] ReadOnlyFieldNames =
    [
        "apiEnabled", "listen", "tokenConfigured", "allowAdminRequest",
    ];

    public bool IsDeviceAllowed(string deviceId)
    {
        lock (AllowedDeviceIds)
        {
            return AllowedDeviceIds.Contains(deviceId, StringComparer.Ordinal);
        }
    }

    public AgentSettingsSnapshot Snapshot()
    {
        lock (AllowedDeviceIds)
        {
            return new AgentSettingsSnapshot
            {
                ApiEnabled = ApiEnabled,
                Listen = new ListenInfo { Host = ListenHost, Port = ListenPort },
                TokenConfigured = TokenConfigured,
                AllowedDeviceIds = AllowedDeviceIds.ToArray(),
                MaxConcurrentSessions = MaxConcurrentSessions,
                DefaultTimeoutMs = DefaultTimeoutMs,
                MaxOutputBytes = MaxOutputBytes,
                AllowAdminRequest = AllowAdminRequest,
            };
        }
    }

    public sealed class ListenInfo
    {
        [JsonPropertyName("host")] public string Host { get; set; } = "127.0.0.1";
        [JsonPropertyName("port")] public int Port { get; set; } = 47821;
    }

    public sealed class AgentSettingsSnapshot
    {
        [JsonPropertyName("apiEnabled")] public bool ApiEnabled { get; init; }
        [JsonPropertyName("listen")] public ListenInfo Listen { get; init; } = new();
        [JsonPropertyName("tokenConfigured")] public bool TokenConfigured { get; init; }
        [JsonPropertyName("allowedDeviceIds")] public string[] AllowedDeviceIds { get; init; } = Array.Empty<string>();
        [JsonPropertyName("maxConcurrentSessions")] public int MaxConcurrentSessions { get; init; }
        [JsonPropertyName("defaultTimeoutMs")] public int DefaultTimeoutMs { get; init; }
        [JsonPropertyName("maxOutputBytes")] public int MaxOutputBytes { get; init; }
        [JsonPropertyName("allowAdminRequest")] public bool AllowAdminRequest { get; init; }
    }
}
