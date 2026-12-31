using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;

namespace P2PRemote.Session.Diagnostics;

/// <summary>诊断日志脱敏规则：设备码保留后 3 位，账号保留首尾，密钥/票据/密码一律隐藏。</summary>
public static partial class DiagnosticMask
{
    public const string Redacted = "<redacted>";

    /// <summary>设备码脱敏：保留后 3 位，其余以 * 代替（例如 123456789 → ******789）。</summary>
    public static string DeviceId(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return "-";
        }
        string trimmed = deviceId.Trim();
        if (trimmed.Length <= 3)
        {
            return new string('*', trimmed.Length);
        }
        return new string('*', trimmed.Length - 3) + trimmed[^3..];
    }

    /// <summary>账号脱敏：保留首尾字符，中间以 *** 代替（例如 laofei → l***i）。</summary>
    public static string Account(string? account)
    {
        if (string.IsNullOrEmpty(account))
        {
            return "-";
        }
        string trimmed = account.Trim();
        if (trimmed.Length <= 1)
        {
            return "*";
        }
        if (trimmed.Length == 2)
        {
            return trimmed[..1] + "*";
        }
        return trimmed[..1] + "***" + trimmed[^1..];
    }

    /// <summary>端点原样展示（IP/端口是诊断必需信息，不属于脱敏范围）。</summary>
    public static string Endpoint(IPEndPoint? endPoint) => endPoint?.ToString() ?? "-";

    /// <summary>密钥/密码/票据类字段一律隐藏。</summary>
    public static string Secret(string? value) => string.IsNullOrEmpty(value) ? "-" : Redacted;

    /// <summary>用于错误消息等自由文本：隐藏长十六进制（票据/密钥）与 32+ 位令牌。</summary>
    public static string SafeText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        string result = LongHexRegex().Replace(text, Redacted);
        result = LongTokenRegex().Replace(result, Redacted);
        return result;
    }

    [GeneratedRegex(@"[A-Fa-f0-9]{32,}", RegexOptions.CultureInvariant)]
    private static partial Regex LongHexRegex();

    [GeneratedRegex(@"[A-Za-z0-9+/_-]{48,}={0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex LongTokenRegex();

    /// <summary>
    /// 自由文本日志脱敏（供日志落盘/导出使用）：隐藏 key=value 形式的密钥字段、9 位设备码（保留后 3 位）、
    /// 账号（保留首尾）和长十六进制票据/令牌。日志消息本身不记录密码/票据/剪贴板内容。
    /// </summary>
    public static string SanitizeLogLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }
        string result = SecretPairRegex().Replace(line, m => $"{m.Groups[1].Value}={Redacted}");
        result = AccountPairRegex().Replace(result, m => $"{m.Groups[1].Value}={Account(m.Groups[2].Value)}");
        result = DevicePairRegex().Replace(result, m => $"{m.Groups[1].Value}={DeviceId(m.Groups[2].Value)}");
        result = UserPathRegex().Replace(result, m => m.Groups[1].Value + Account(m.Groups[2].Value));
        result = NineDigitRegex().Replace(result, m => DeviceId(m.Value));
        result = SafeText(result);
        return result;
    }

    /// <summary>路径展示（脱敏 Windows/Linux 用户目录中的账号段）。</summary>
    public static string PathText(string? path) => string.IsNullOrEmpty(path) ? "-" : SanitizeLogLine(path);

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9_])(password|passwd|pwd|token|ticket|secret|device_secret|account_token|connection_password|authorization)""?\s*[=:]\s*(""[^""]*""|'[^']*'|[^\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPairRegex();

    [GeneratedRegex(@"(账号|username|account|owner)\s*[=:]\s*([^\s,;，。）)=]+)", RegexOptions.CultureInvariant)]
    private static partial Regex AccountPairRegex();

    [GeneratedRegex(@"(?i)\b(device_id|device|target|requester|controller)\s*[=:]\s*([A-Za-z0-9_-]{4,})", RegexOptions.CultureInvariant)]
    private static partial Regex DevicePairRegex();

    [GeneratedRegex(@"(?<![\dA-Za-z])\d{9}(?![\dA-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex NineDigitRegex();

    [GeneratedRegex(@"(?i)([\\/](?:Users|home)[\\/])([^\\/\s""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex UserPathRegex();
}

/// <summary>稳定错误码，供诊断日志与导出归档按码检索。</summary>
public static class DiagnosticCodes
{
    public const string LanNotFound = "LAN_NOT_FOUND";
    public const string LanTimeout = "LAN_TIMEOUT";
    public const string LanAcceptTimeout = "LAN_ACCEPT_TIMEOUT";
    public const string LanPortInUse = "LAN_PORT_IN_USE";
    public const string LanPortBindFailed = "LAN_PORT_BIND_FAILED";
    public const string LanSubnetConflict = "LAN_SUBNET_CONFLICT";
    public const string LanRejected = "LAN_REJECTED";
    public const string LanBusy = "LAN_BUSY";
    public const string LanSecurity = "LAN_SECURITY";
    public const string LanArqTimeout = "LAN_ARQ_TIMEOUT";
    public const string LanArqFailed = "LAN_ARQ_FAILED";

    public const string PunchRegisterTimeout = "PUNCH_REGISTER_TIMEOUT";
    public const string PunchRegisterRejected = "PUNCH_REGISTER_REJECTED";
    public const string PunchRequestTimeout = "PUNCH_REQUEST_TIMEOUT";
    public const string PunchProbeFailed = "PUNCH_PROBE_FAILED";
    public const string PunchTargetOffline = "PUNCH_TARGET_OFFLINE";
    public const string PunchRateLimited = "PUNCH_RATE_LIMITED";
    public const string PunchError = "PUNCH_ERROR";

    public const string AuthPasswordRequired = "AUTH_PASSWORD_REQUIRED";
    public const string AuthInvalidCredentials = "AUTH_INVALID_CREDENTIALS";
    public const string AuthRateLimited = "AUTH_RATE_LIMITED";
    public const string AuthRejected = "AUTH_REJECTED";
    public const string AuthUnavailable = "AUTH_UNAVAILABLE";

    public const string ArqHandshakeTimeout = "ARQ_HANDSHAKE_TIMEOUT";
    public const string ArqHandshakeFailed = "ARQ_HANDSHAKE_FAILED";

    public const string RelayReadyTimeout = "RELAY_READY_TIMEOUT";
    public const string RelayArqTimeout = "RELAY_ARQ_TIMEOUT";
    public const string RelayArqFailed = "RELAY_ARQ_FAILED";
    public const string RelayTcpConnectFailed = "RELAY_TCP_CONNECT_FAILED";

    public const string EndpointBusy = "ENDPOINT_BUSY";
    public const string EndpointRegisterTimeout = "ENDPOINT_REGISTER_TIMEOUT";

    public const string HelloTimeout = "HELLO_TIMEOUT";
    public const string HelloRejected = "HELLO_REJECTED";
    public const string ApprovalTimeout = "APPROVAL_TIMEOUT";
    public const string ApprovalDenied = "APPROVAL_DENIED";
    public const string ApprovalUnavailable = "APPROVAL_UNAVAILABLE";
    public const string FirstFrameTimeout = "FIRST_FRAME_TIMEOUT";
    public const string RenderError = "RENDER_ERROR";
    public const string NetworkUnreachable = "NETWORK_UNREACHABLE";
    public const string ConnectTimeout = "CONNECT_TIMEOUT";
    public const string UnknownError = "UNKNOWN_ERROR";

    /// <summary>按授权接口 HTTP 状态码映射错误码（与 ConnectionAuthorizationFailure 分类一致）。</summary>
    public static string FromHttpStatus(int httpStatus) => httpStatus switch
    {
        429 => AuthRateLimited,
        401 => AuthInvalidCredentials,
        >= 500 or 0 => AuthUnavailable,
        _ => AuthRejected,
    };

    public static string NormalizeHostErrorCode(string? code) => (code ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "approval_timeout" => ApprovalTimeout,
        "approval_denied" => ApprovalDenied,
        "approval_unavailable" => ApprovalUnavailable,
        "approval_failed" => "APPROVAL_FAILED",
        "policy_off" => "HOST_POLICY_OFF",
        var other when other.Length > 0 => other.ToUpperInvariant(),
        _ => UnknownError,
    };

    /// <summary>把连接/认证/传输异常映射为稳定错误码（不修改异常）。</summary>
    public static string FromException(Exception ex)
    {
        switch (ex)
        {
            case ConnectionTimeoutException timeoutWithCode:
                return timeoutWithCode.Code;
            case HostErrorException hostError when !string.IsNullOrWhiteSpace(hostError.Code):
                return NormalizeHostErrorCode(hostError.Code!);
            case LanPortInUseException:
                return LanPortInUse;
            case ConnectionAuthorizationException auth:
                return auth.Failure switch
                {
                    ConnectionAuthorizationFailure.PasswordRequired => AuthPasswordRequired,
                    ConnectionAuthorizationFailure.InvalidCredentials => AuthInvalidCredentials,
                    ConnectionAuthorizationFailure.RateLimited => AuthRateLimited,
                    ConnectionAuthorizationFailure.Rejected => AuthRejected,
                    _ => AuthUnavailable,
                };
            case LanSecurityException:
                return LanSecurity;
            case LanRejectedException rejected:
                return string.Equals(rejected.Reason, "busy", StringComparison.OrdinalIgnoreCase) ? LanBusy : LanRejected;
            case LanConnectException:
                return LanRejected;
            case DeviceEndpointBusyException:
                return EndpointBusy;
            case RelayDisabledException:
                return RelayDisabledException.Code;
            case PunchException punch:
                if (punch.ServerError.Contains("目标设备不在线", StringComparison.Ordinal))
                {
                    return PunchTargetOffline;
                }
                if (punch.ServerError.Contains("凭证", StringComparison.Ordinal))
                {
                    return PunchRegisterRejected;
                }
                if (punch.ServerError.Contains("频繁", StringComparison.Ordinal))
                {
                    return PunchRateLimited;
                }
                return PunchError;
            case HttpRequestException:
            case System.Net.Sockets.SocketException:
                return NetworkUnreachable;
            case TimeoutException timeout:
                if (timeout.Message.Contains("中继会话就绪", StringComparison.Ordinal))
                {
                    return RelayReadyTimeout;
                }
                if (timeout.Message.Contains("打洞", StringComparison.Ordinal))
                {
                    return PunchRegisterTimeout;
                }
                if (timeout.Message.Contains("LAN", StringComparison.Ordinal) ||
                    timeout.Message.Contains("局域网", StringComparison.Ordinal))
                {
                    return LanTimeout;
                }
                if (timeout.Message.Contains("hello", StringComparison.OrdinalIgnoreCase))
                {
                    return HelloTimeout;
                }
                return ConnectTimeout;
            case TransportException transport:
                if (transport.InnerException is TimeoutException)
                {
                    return ArqHandshakeTimeout;
                }
                if (transport.Message.Contains("LAN", StringComparison.Ordinal))
                {
                    return LanArqFailed;
                }
                return ArqHandshakeFailed;
            default:
                return UnknownError;
        }
    }
}

/// <summary>
/// 结构化诊断日志（JSONL）：写入 %LocalAppData%\P2PRemote\logs\p2premote-YYYYMMDD.log（可用 P2PRemote_DIAG_LOG_DIR 覆盖，
/// P2PRemote_DIAG_LOG=0 关闭）。每条固定含 ts / role(controller|host|endpoint) / event，可选 session / code 与业务字段；
/// 调用方负责用 <see cref="DiagnosticMask"/> 脱敏，本类只做序列化与容错写盘（失败静默，不影响连接行为）。
/// </summary>
public static class DiagnosticLog
{
    private const long MaxBytesPerFile = 8 * 1024 * 1024;
    private const int RetentionDays = 7;
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly string LogDirectory = ResolveDirectory();
    private static bool _prunedToday;
    private static string _prunedDate = string.Empty;

    public static bool Enabled { get; } =
        !string.Equals(Environment.GetEnvironmentVariable("P2PRemote_DIAG_LOG"), "0", StringComparison.OrdinalIgnoreCase);

    public static string Directory => LogDirectory;

    public static string? CurrentFilePath { get; private set; }

    /// <summary>写入一条结构化诊断事件；字段值应已脱敏（设备码/账号/密钥）。</summary>
    public static void Write(
        string role,
        string eventName,
        string? session = null,
        string? code = null,
        params (string Key, object? Value)[] fields)
    {
        if (!Enabled)
        {
            return;
        }
        try
        {
            DateTimeOffset now = DateTimeOffset.Now;
            var payload = new Dictionary<string, object?>(4 + fields.Length)
            {
                ["ts"] = now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                ["role"] = role,
                ["event"] = eventName,
            };
            if (!string.IsNullOrEmpty(session))
            {
                payload["session"] = session;
            }
            if (!string.IsNullOrEmpty(code))
            {
                payload["code"] = code;
            }
            foreach ((string key, object? value) in fields)
            {
                if (value is null || string.IsNullOrEmpty(key))
                {
                    continue;
                }
                payload[key] = NormalizeValue(value);
            }
            string line = JsonSerializer.Serialize(payload);
            lock (Gate)
            {
                AppendLocked(now, line);
            }
        }
        catch
        {
            // 诊断日志绝不抛出，避免影响主链路。
        }
    }

    private static object NormalizeValue(object value) => value switch
    {
        string => value,
        bool => (bool)value,
        int => (int)value,
        long => (long)value,
        double d => double.IsFinite(d) ? Math.Round(d, 3) : 0d,
        float f => float.IsFinite(f) ? Math.Round(f, 3) : 0d,
        decimal m => m,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    private static void AppendLocked(DateTimeOffset now, string line)
    {
        string dir = LogDirectory;
        System.IO.Directory.CreateDirectory(dir);
        string date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string path = Path.Combine(dir, $"p2premote-{date}.log");
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length >= MaxBytesPerFile)
                {
                    string rotated = Path.Combine(dir, $"p2premote-{date}-{now:HHmmssfff}.log");
                    File.Move(path, rotated, overwrite: true);
                }
            }
        }
        catch
        {
        }
        byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Write(bytes, 0, bytes.Length);
        }
        CurrentFilePath = path;
        if (!_prunedToday || !string.Equals(_prunedDate, date, StringComparison.Ordinal))
        {
            _prunedToday = true;
            _prunedDate = date;
            PruneOldFiles(dir, now);
        }
    }

    private static void PruneOldFiles(string dir, DateTimeOffset now)
    {
        try
        {
            foreach (string file in System.IO.Directory.EnumerateFiles(dir, "p2premote-*.log"))
            {
                if (now - File.GetLastWriteTime(file) > TimeSpan.FromDays(RetentionDays))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static string ResolveDirectory()
    {
        string? custom = Environment.GetEnvironmentVariable("P2PRemote_DIAG_LOG_DIR");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return Path.GetFullPath(custom);
        }
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "P2PRemote");
        }
        return Path.Combine(root, "P2PRemote", "logs");
    }
}
