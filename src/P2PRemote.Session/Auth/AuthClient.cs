using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using P2PRemote.Crypto;

namespace P2PRemote.Session.Auth;

/// <summary>认证服务 JSON 响应（字段名以线上服务端实际返回为准，新增 E2E 字段为追加）。</summary>
public sealed class AuthModels
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>错误码（426/version gate、CLIENT_VERSION_TOO_OLD、E2E_CLIENT_VERSION_REQUIRED 等）。</summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("min_client_version")]
    public string? MinClientVersion { get; set; }

    [JsonPropertyName("e2e_min_client_version")]
    public string? E2eMinClientVersion { get; set; }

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

    [JsonPropertyName("identity_pub")]
    public string? IdentityPub { get; set; }

    [JsonPropertyName("ticket")]
    public string? Ticket { get; set; }

    [JsonPropertyName("expires_in")]
    public int? ExpiresIn { get; set; }

    [JsonPropertyName("retry_after")]
    public int? RetryAfter { get; set; }

    [JsonPropertyName("user")]
    public string? User { get; set; }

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
}

public sealed class AuthResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Code { get; init; }
    public string? MinClientVersion { get; init; }
    public int HttpStatus { get; init; }
    public string? Token { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceSecret { get; init; }
}

public sealed class LoginResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Code { get; init; }
    public string? MinClientVersion { get; init; }
    public int HttpStatus { get; init; }
    public string? Token { get; init; }
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

/// <summary>设置/更新设备连接密码（POST /api/device/password）的结果。</summary>
public sealed class DevicePasswordResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Code { get; init; }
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
    public string? Code { get; init; }

    /// <summary>64 位 hex 短时票据（默认 120 秒有效、一次性）。</summary>
    public string? Ticket { get; init; }

    public int ExpiresInSeconds { get; init; }
    public string? DeviceId { get; init; }
    public int HttpStatus { get; init; }

    /// <summary>429（失败锁定或来源限速）时建议等待的秒数。</summary>
    public int? RetryAfterSeconds { get; init; }

    public bool RateLimited => HttpStatus == 429;
}

/// <summary>GET /api/meta 结果。</summary>
public sealed class MetaResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public int HttpStatus { get; init; }
    public int Protocol { get; init; }
    public string? MinClientVersion { get; init; }
    public string? E2eMinClientVersion { get; init; }
    public bool FeatureE2e { get; init; }
    public bool FeatureDeviceIdentity { get; init; }
    public bool AuthHttps { get; init; }
    public string? CertSha256 { get; init; }
}

/// <summary>POST/GET /api/device/identity 结果。</summary>
public sealed class DeviceIdentityResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Code { get; init; }
    public string? DeviceId { get; init; }
    public string? IdentityPub { get; init; }
    public bool Updated { get; init; }
    public int HttpStatus { get; init; }
    public string? MinClientVersion { get; init; }
    public string? E2eMinClientVersion { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public bool ClientVersionRequired => HttpStatus == 426;
}

/// <summary>
/// 登录/注册服务客户端：Auth HTTP(S) JSON API。
/// - 默认使用 HTTPS（ServerEndpoints.AuthUseTls=true）+ 自签证书 DER SHA-256 指纹固定；
///   指纹不匹配/未配置固定指纹时抛 <see cref="AuthTlsPinMismatchException"/>（AUTH_TLS_PIN_MISMATCH），不回退 HTTP。
/// - 每个请求携带 X-P2P-Client-Version / X-P2P-Client-Protocol: 2。
/// - 支持既有接口与 E2E 新接口：GET /api/meta、POST/GET /api/device/identity、426 版本门控解析。
/// </summary>
public sealed class AuthClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ServerEndpoints _endpoints;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _pinMismatch;

    public AuthClient(ServerEndpoints? endpoints = null, HttpMessageHandler? handler = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler();
            if (_endpoints.AuthUseTls)
            {
                sockets.SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = ValidatePinnedCertificate,
                };
            }
            _http = new HttpClient(sockets);
        }
        else
        {
            _http = new HttpClient(handler);
        }
        string scheme = _endpoints.AuthUseTls ? "https" : "http";
        _http.BaseAddress = new Uri($"{scheme}://{_endpoints.AuthHost}:{_endpoints.AuthPort}/");
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public bool UsingTls => _endpoints.AuthUseTls;

    private bool ValidatePinnedCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
        {
            Interlocked.Exchange(ref _pinMismatch, 1);
            return false;
        }
        byte[] actual = SHA256.HashData(certificate.GetRawCertData());
        string actualHex = Convert.ToHexString(actual).ToLowerInvariant();
        foreach (string pin in _endpoints.AuthCertSha256Pins)
        {
            string normalized = pin.Replace(":", string.Empty).Trim().ToLowerInvariant();
            if (normalized.Length == actualHex.Length &&
                CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualHex),
                    Encoding.ASCII.GetBytes(normalized)))
            {
                return true;
            }
        }
        // 未配置固定指纹或全部不匹配：fail-closed，不回退 HTTP。
        Interlocked.Exchange(ref _pinMismatch, 1);
        return false;
    }

    /// <summary>注册用户（POST /api/register，服务端仅接受 username/password）。</summary>
    public async Task<AuthResult> RegisterAsync(string username, string password, CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/register", new Dictionary<string, object?>
        {
            ["username"] = username,
            ["password"] = password,
        });
        return ToAuthResult(await SendAsync(request, ct).ConfigureAwait(false));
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
            Code = response.Code,
            MinClientVersion = response.MinClientVersion,
            HttpStatus = response.HttpStatus,
            Token = response.Token,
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

    /// <summary>读取服务端元数据/版本门控/HTTPS 状态（GET /api/meta，无鉴权）。</summary>
    public async Task<MetaResult> GetMetaAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/meta");
        var response = await SendRawAsync(request, ct).ConfigureAwait(false);
        if (response.Root is { ValueKind: JsonValueKind.Object } root)
        {
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            bool e2e = false, deviceIdentity = false, https = false;
            if (root.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Object)
            {
                e2e = features.TryGetProperty("e2e", out var e) && e.ValueKind == JsonValueKind.True;
                deviceIdentity = features.TryGetProperty("device_identity", out var di) && di.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("auth_tls", out var tls) && tls.ValueKind == JsonValueKind.Object)
            {
                https = tls.TryGetProperty("https", out var h) && h.ValueKind == JsonValueKind.True;
            }
            string? metaCertPin = tls.ValueKind == JsonValueKind.Object ? GetString(tls, "cert_sha256") : null;
            if (UsingTls && ok && !string.IsNullOrEmpty(metaCertPin) && !MatchesAnyConfiguredPin(metaCertPin))
            {
                throw new AuthTlsPinMismatchException("AUTH_TLS_PIN_MISMATCH: /api/meta 返回的证书指纹与固定指纹不匹配");
            }
            return new MetaResult
            {
                Ok = ok,
                Error = GetString(root, "error"),
                HttpStatus = response.Status,
                Protocol = GetInt(root, "protocol") ?? 0,
                MinClientVersion = GetString(root, "min_client_version"),
                E2eMinClientVersion = GetString(root, "e2e_min_client_version"),
                FeatureE2e = e2e,
                FeatureDeviceIdentity = deviceIdentity,
                AuthHttps = https,
                CertSha256 = metaCertPin,
            };
        }
        return new MetaResult
        {
            Ok = false,
            Error = response.Error ?? $"HTTP {response.Status}",
            HttpStatus = response.Status,
        };
    }

    /// <summary>
    /// 登记/轮换设备 Ed25519 身份公钥（POST /api/device/identity，设备凭证认证，不要求账号 token）。
    /// 版本门控不满足时返回 426（Code=E2E_CLIENT_VERSION_REQUIRED / CLIENT_VERSION_TOO_OLD）。
    /// </summary>
    public async Task<DeviceIdentityResult> RegisterDeviceIdentityAsync(
        string deviceId,
        string deviceSecret,
        string identityPubBase64Url,
        string alg = "ed25519",
        CancellationToken ct = default)
    {
        using var request = BuildJsonRequest(HttpMethod.Post, "api/device/identity", new Dictionary<string, object?>
        {
            ["device_id"] = deviceId,
            ["device_secret"] = deviceSecret,
            ["identity_pub"] = identityPubBase64Url,
            ["alg"] = alg,
        });
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new DeviceIdentityResult
        {
            Ok = response.Ok,
            Error = response.Error,
            Code = response.Code,
            DeviceId = response.DeviceId,
            IdentityPub = response.IdentityPub,
            Updated = response.Updated ?? false,
            HttpStatus = response.HttpStatus,
            MinClientVersion = response.MinClientVersion,
            E2eMinClientVersion = response.E2eMinClientVersion,
            RetryAfterSeconds = response.RetryAfterSeconds,
        };
    }

    /// <summary>查询设备登记的身份公钥（GET /api/device/identity?device_id=，无鉴权，内部/测试接口）。</summary>
    public async Task<DeviceIdentityResult> GetDeviceIdentityAsync(string deviceId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/device/identity?device_id={Uri.EscapeDataString(deviceId)}");
        var response = await SendRawAsync(request, ct).ConfigureAwait(false);
        if (response.Root is { ValueKind: JsonValueKind.Object } root)
        {
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            return new DeviceIdentityResult
            {
                Ok = ok,
                Error = GetString(root, "error"),
                DeviceId = GetString(root, "device_id"),
                IdentityPub = GetString(root, "identity_pub"),
                HttpStatus = response.Status,
            };
        }
        return new DeviceIdentityResult
        {
            Ok = false,
            Error = response.Error ?? $"HTTP {response.Status}",
            HttpStatus = response.Status,
        };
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
            User = response.User,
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
            Code = response.Code,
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
            Code = response.Code,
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
        Code = response.Code,
        MinClientVersion = response.MinClientVersion,
        HttpStatus = response.HttpStatus,
        Token = response.Token,
        DeviceId = response.DeviceId,
        DeviceSecret = response.DeviceSecret,
    };

    private async Task<AuthModels> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ApplyVersionHeaders(request);
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _pinMismatch, 0);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (Volatile.Read(ref _pinMismatch) != 0)
            {
                throw new AuthTlsPinMismatchException(
                    $"AUTH_TLS_PIN_MISMATCH: 认证服务 TLS 证书指纹不匹配 ({ex.Message})");
            }
            using (response)
            {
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
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private sealed record RawResponse(int Status, JsonElement? Root, string? Error);

    private async Task<RawResponse> SendRawAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ApplyVersionHeaders(request);
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _pinMismatch, 0);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (Volatile.Read(ref _pinMismatch) != 0)
            {
                throw new AuthTlsPinMismatchException(
                    $"AUTH_TLS_PIN_MISMATCH: 认证服务 TLS 证书指纹不匹配 ({ex.Message})");
            }
            using (response)
            {
                int status = (int)response.StatusCode;
                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                {
                    return new RawResponse(status, null, $"HTTP {status}");
                }
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    return new RawResponse(status, doc.RootElement.Clone(), null);
                }
                catch (JsonException)
                {
                    return new RawResponse(status, null, $"响应无法解析 (HTTP {status})");
                }
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static void ApplyVersionHeaders(HttpRequestMessage request)
    {
        request.Headers.Remove("X-P2P-Client-Version");
        request.Headers.Remove("X-P2P-Client-Protocol");
        request.Headers.Add("X-P2P-Client-Version", P2PClientInfo.ClientVersion);
        request.Headers.Add("X-P2P-Client-Protocol", P2PClientInfo.ClientProtocol.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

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

    private bool MatchesAnyConfiguredPin(string hex)
    {
        string actual = hex.Replace(":", string.Empty).Trim().ToLowerInvariant();
        foreach (string pin in _endpoints.AuthCertSha256Pins)
        {
            string normalized = pin.Replace(":", string.Empty).Trim().ToLowerInvariant();
            if (normalized.Length == actual.Length && normalized.Length > 0 &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(normalized)))
            {
                return true;
            }
        }
        return false;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        _sendGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
