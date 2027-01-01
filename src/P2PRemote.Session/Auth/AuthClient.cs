using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Auth;

/// <summary>认证服务 JSON 响应（字段名以线上服务端实际返回为准）。</summary>
public sealed class AuthModels
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("device_id")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("device_secret")]
    public string? DeviceSecret { get; set; }

    [JsonPropertyName("devices")]
    public List<DeviceInfo>? Devices { get; set; }

    [JsonPropertyName("updated")]
    public bool? Updated { get; set; }

    [JsonPropertyName("ticket")]
    public string? Ticket { get; set; }

    [JsonPropertyName("expires_in")]
    public int? ExpiresIn { get; set; }

    [JsonPropertyName("retry_after")]
    public int? RetryAfter { get; set; }

    // user 字段双形态：/api/verify 返回字符串用户名；登录接口返回 {username,...} 对象
    [JsonPropertyName("user")]
    public System.Text.Json.JsonElement? UserRaw { get; set; }

    [JsonIgnore]
    public string? UserAsString => UserRaw.HasValue && UserRaw.Value.ValueKind == System.Text.Json.JsonValueKind.String
        ? UserRaw.Value.GetString() : null;

    [JsonIgnore]
    public string? UserUsername => UserRaw.HasValue && UserRaw.Value.ValueKind == System.Text.Json.JsonValueKind.Object
        && UserRaw.Value.TryGetProperty("username", out var un) && un.ValueKind == System.Text.Json.JsonValueKind.String
            ? un.GetString() : null;

    [JsonPropertyName("owner")]
    public string? Owner { get; set; }

    /// <summary>HTTP 状态码（非 JSON 字段）。</summary>
    [JsonIgnore]
    public int HttpStatus { get; set; }

    /// <summary>429 时距可重试的秒数：优先 JSON retry_after，其次 Retry-After 响应头（非 JSON 字段）。</summary>
    [JsonIgnore]
    public int? RetryAfterSeconds { get; set; }
}

public sealed class DeviceInfo
{
    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>设备创建时间（Unix 毫秒）。</summary>
    [JsonPropertyName("created")]
    public long Created { get; set; }

    /// <summary>设备自定义名称（POST /api/device/{id}/rename 后由服务端返回；缺省为空，客户端回退本地名称）。</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class AuthResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Token { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceSecret { get; init; }
}

public sealed class LoginResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Token { get; init; }

    /// <summary>服务端解析出的账号名（验证码登录/萝卜芽代验登录时可能与入参不同，如手机号→用户名）。</summary>
    public string? Username { get; init; }
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

/// <summary>设置/更新设备连接密码（POST /api/device/password）的结果。</summary>
public sealed class DevicePasswordResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? DeviceId { get; init; }

    /// <summary>true 表示覆盖已有密码，false 表示首次设置。</summary>
    public bool Updated { get; init; }

    public int HttpStatus { get; init; }
    public int? RetryAfterSeconds { get; init; }
}

/// <summary>凭设备码 + 连接密码申请授权票据（POST /api/device/authorize）的结果。</summary>
/// <summary>校验账号 token（POST /api/verify）的结果。</summary>
public sealed class TokenVerifyResult
{
    public bool Ok { get; init; }
    public string? User { get; init; }
    public string? Error { get; init; }
    public int HttpStatus { get; init; }
}

/// <summary>校验设备凭证（POST /api/device/verify）的结果。</summary>
public sealed class DeviceVerifyResult
{
    public bool Ok { get; init; }
    public string? Owner { get; init; }
    public string? Error { get; init; }
    public int HttpStatus { get; init; }
}

public sealed class AuthorizeResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }

    /// <summary>64 位 hex 短时票据（默认 120 秒有效、一次性）。</summary>
    public string? Ticket { get; init; }

    public int ExpiresInSeconds { get; init; }
    public string? DeviceId { get; init; }
    public int HttpStatus { get; init; }

    /// <summary>429（失败锁定或来源限速）时建议等待的秒数。</summary>
    public int? RetryAfterSeconds { get; init; }

    public bool RateLimited => HttpStatus == 429;
}

/// <summary>
/// 登录/注册服务客户端：8.163.29.60 TCP 10163（服务端内部 8080，经 frp 映射），HTTP JSON API：
/// POST /api/register、POST /api/login、POST /api/device（申请并绑定设备，需 Bearer token）、
/// GET /api/device（设备列表，需 Bearer token）、
/// POST /api/device/password（设备凭证认证，设置/更新 6–128 位连接密码）、
/// POST /api/device/authorize（设备码 + 连接密码换取 120 秒一次性票据，支持 429 Retry-After）。
/// </summary>
public sealed class AuthClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ServerEndpoints _endpoints;
    private readonly HttpClient _http;

    public AuthClient(ServerEndpoints? endpoints = null, HttpMessageHandler? handler = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri($"http://{_endpoints.AuthHost}:{_endpoints.AuthPort}/");
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    /// <summary>注册用户（POST /api/register；2027-01-01 起全面接入萝卜芽：需手机号+短信验证码）。</summary>
    public async Task<AuthResult> RegisterAsync(string username, string password, string? phone = null, string? smsCode = null, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/register", new Dictionary<string, object?>
        {
            ["username"] = username,
            ["password"] = password,
            ["phone"] = phone,
            ["code"] = smsCode,
        });
        return ToAuthResult(await SendAsync(request, ct).ConfigureAwait(false));
    }

    /// <summary>注册发码（POST /api/register/send-code：经萝卜芽 register sendCode 发短信验证码）。</summary>
    public async Task<AuthResult> RegisterSendCodeAsync(string phone, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/register/send-code", new Dictionary<string, object?>
        {
            ["phone"] = phone,
        });
        return ToAuthResult(await SendAsync(request, ct).ConfigureAwait(false));
    }

    /// <summary>通用发码（POST /api/account/contact/send-code：contact=手机号/邮箱；bind 需登录态）。</summary>
    public async Task<AuthResult> ContactSendCodeAsync(string contact, string purpose, string? token = null, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/account/contact/send-code", new Dictionary<string, object?>
        {
            ["contact"] = contact,
            ["purpose"] = purpose,
        });
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return ToAuthResult(await SendAsync(request, ct).ConfigureAwait(false));
    }

    /// <summary>验证码登录（POST /api/login-code：手机号/邮箱 + 验证码，经萝卜芽代验，自动映射/建号）。</summary>
    public async Task<LoginResult> LoginCodeAsync(string contact, string code, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/login-code", new Dictionary<string, object?>
        {
            ["account"] = contact,
            ["code"] = code,
        });
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new LoginResult
        {
            Ok = response.Ok,
            Error = response.Error,
            Token = response.Token,
            Username = response.UserUsername,
            Devices = response.Devices ?? new List<DeviceInfo>(),
        };
    }

    /// <summary>登录并获取 token 与已有设备列表（POST /api/login）。</summary>
    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/login", new Dictionary<string, object?>
        {
            ["username"] = username,
            ["password"] = password,
        });
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new LoginResult
        {
            Ok = response.Ok,
            Error = response.Error,
            Token = response.Token,
            Username = response.UserUsername,
            Devices = response.Devices ?? new List<DeviceInfo>(),
        };
    }

    /// <summary>申请并绑定一台新设备（POST /api/device）：服务端生成 9 位 device_id 与 device_secret。</summary>
    public async Task<AuthResult> CreateDeviceAsync(string token, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/device");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return ToAuthResult(await SendAsync(request, ct).ConfigureAwait(false));
    }

    /// <summary>查询当前用户名下的设备列表（GET /api/device）。</summary>
    public async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(string token, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/device");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            throw new InvalidOperationException($"获取设备列表失败: {response.Error}");
        }
        return response.Devices ?? new List<DeviceInfo>();
    }

    /// <summary>校验账号 token（POST /api/verify，Bearer token），返回所属用户名；供 LAN 同账号准入校验。</summary>
    public async Task<TokenVerifyResult> VerifyTokenAsync(string token, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/verify");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new TokenVerifyResult
        {
            Ok = response.Ok,
            User = response.UserAsString,
            Error = response.Error,
            HttpStatus = response.HttpStatus,
        };
    }

    /// <summary>校验设备凭证（POST /api/device/verify），返回设备所属账号；供 LAN 同账号准入与设备身份校验。</summary>
    public async Task<DeviceVerifyResult> VerifyDeviceAsync(string deviceId, string deviceSecret, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/device/verify", new Dictionary<string, object?>
        {
            ["device_id"] = deviceId,
            ["device_secret"] = deviceSecret,
        });
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new DeviceVerifyResult
        {
            Ok = response.Ok,
            Owner = response.Owner,
            Error = response.Error,
            HttpStatus = response.HttpStatus,
        };
    }

    /// <summary>
    /// 被控端设置/更新连接密码（POST /api/device/password）：使用 device_id + device_secret 认证，
    /// 密码长度 6–128 位；更新后服务端会撤销该设备此前签发的所有未使用票据。
    /// 常见失败：400 参数/长度不合法、401 设备凭证无效。
    /// </summary>
    public async Task<DevicePasswordResult> SetDevicePasswordAsync(
        string deviceId,
        string deviceSecret,
        string password,
        CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/device/password", new Dictionary<string, object?>
        {
            ["device_id"] = deviceId,
            ["device_secret"] = deviceSecret,
            ["password"] = password,
        });
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new DevicePasswordResult
        {
            Ok = response.Ok,
            Error = response.Error,
            DeviceId = response.DeviceId,
            Updated = response.Updated ?? false,
            HttpStatus = response.HttpStatus,
            RetryAfterSeconds = response.RetryAfterSeconds,
        };
    }

    /// <summary>
    /// 控制端凭目标设备码 + 连接密码申请短时授权票据（POST /api/device/authorize）。
    /// requester_device_id 可选但推荐传入（须为 9 位数字），传入后票据会绑定发起设备，Punch connect 时必须是该设备使用。
    /// 失败：400 参数错误、401 设备码或密码错误、429 触发失败锁定或来源限速（RetryAfterSeconds 给出等待秒数）。
    /// </summary>
    public async Task<AuthorizeResult> AuthorizeAsync(
        string deviceId,
        string password,
        string? requesterDeviceId = null,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["device_id"] = deviceId,
            ["password"] = password,
        };
        if (!string.IsNullOrEmpty(requesterDeviceId))
        {
            body["requester_device_id"] = requesterDeviceId;
        }
        using var request = BuildJsonRequest(HttpMethod.Post, "api/device/authorize", body);
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new AuthorizeResult
        {
            Ok = response.Ok,
            Error = response.Error,
            Ticket = response.Ticket,
            ExpiresInSeconds = response.ExpiresIn ?? 0,
            DeviceId = response.DeviceId,
            HttpStatus = response.HttpStatus,
            RetryAfterSeconds = response.RetryAfterSeconds,
        };
    }

    private static HttpRequestMessage BuildJsonRequest(HttpMethod method, string path, object body)
    {
        string json = JsonSerializer.Serialize(body, JsonOptions);
        return new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private static AuthResult ToAuthResult(AuthModels response) => new()
    {
        Ok = response.Ok,
        Error = response.Error,
        Token = response.Token,
        DeviceId = response.DeviceId,
        DeviceSecret = response.DeviceSecret,
    };

    private async Task<AuthModels> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        int? headerRetryAfter = ParseRetryAfterSeconds(response);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new AuthModels
            {
                Ok = false,
                Error = $"认证服务返回空响应 (HTTP {status})",
                HttpStatus = status,
                RetryAfterSeconds = headerRetryAfter,
            };
        }

        AuthModels? model;
        try
        {
            model = JsonSerializer.Deserialize<AuthModels>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return new AuthModels
            {
                Ok = false,
                Error = $"认证服务响应无法解析 (HTTP {status})",
                HttpStatus = status,
                RetryAfterSeconds = headerRetryAfter,
            };
        }
        if (model is null)
        {
            return new AuthModels
            {
                Ok = false,
                Error = $"认证服务响应为空 (HTTP {status})",
                HttpStatus = status,
                RetryAfterSeconds = headerRetryAfter,
            };
        }
        model.HttpStatus = status;
        model.RetryAfterSeconds = model.RetryAfter ?? headerRetryAfter;
        if (!model.Ok && string.IsNullOrEmpty(model.Error) && !response.IsSuccessStatusCode)
        {
            model.Error = $"HTTP {status}";
        }
        return model;
    }

    private static int? ParseRetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return Math.Max(0, (int)Math.Ceiling(delta.TotalSeconds));
            }
            if (retryAfter.Date is { } date)
            {
                return Math.Max(0, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
            }
        }
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            foreach (string value in values)
            {
                if (int.TryParse(value.Trim(), out int seconds))
                {
                    return Math.Max(0, seconds);
                }
            }
        }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
