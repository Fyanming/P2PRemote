using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.App.Services;

/// <summary>通用 API 调用结果（携带离线标记，供调用方降级本地持久化）。</summary>
public class ApiResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public int HttpStatus { get; init; }

    /// <summary>true 表示服务端不可达（网络异常），调用方应降级本地持久化。</summary>
    public bool Offline { get; init; }
}

public sealed class FavoritesResult : ApiResult
{
    public IReadOnlyList<string> DeviceIds { get; init; } = Array.Empty<string>();
}

public sealed class NotificationsResult : ApiResult
{
    public IReadOnlyList<NotificationItem> Items { get; init; } = Array.Empty<NotificationItem>();
}

public sealed class NotificationItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    /// <summary>Unix 毫秒时间戳（0 表示服务端未提供）。</summary>
    [JsonPropertyName("ts")]
    public long TimestampUnixMs { get; set; }

    [JsonPropertyName("read")]
    public bool Read { get; set; }
}

public sealed class HistoryItem
{
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("ts")]
    public long TimestampUnixMs { get; set; }
}

public sealed class HistoryResult : ApiResult
{
    public IReadOnlyList<HistoryItem> Items { get; init; } = Array.Empty<HistoryItem>();
}

public sealed class PasswordResetRequestResult : ApiResult
{
    /// <summary>true 表示重置令牌已发送（或已在服务端生成待用户取回）。</summary>
    public bool ResetTokenSent { get; init; }

    /// <summary>true 表示本次申请走邮箱验证码通道（服务端经萝卜芽代发）。</summary>
    public bool ViaEmail { get; init; }
}

public sealed class PasswordResetVerifyCodeResult : ApiResult
{
    /// <summary>验码通过后解析出的 P2PRemote 账号名（用于随后的 confirm 步骤）。</summary>
    public string? Account { get; init; }

    /// <summary>一次性重置令牌（10 分钟有效），交由 password-reset-confirm 使用。</summary>
    public string? ResetToken { get; init; }
}

public sealed class AccountEmailResult : ApiResult
{
    /// <summary>当前账号绑定的邮箱；未绑定为 null。</summary>
    public string? Email { get; init; }
}

public sealed class AccountContactResult : ApiResult
{
    /// <summary>当前账号绑定的邮箱；未绑定为 null。</summary>
    public string? Email { get; init; }

    /// <summary>当前账号绑定的手机号；未绑定为 null。</summary>
    public string? Phone { get; init; }
}

/// <summary>
/// 设备/账号扩展 API 客户端（与服务端 auth 服务共同契约，Bearer token 鉴权）：
/// POST /api/device/{id}/rename {name}、POST /api/device/{id}/remove、POST /api/device/{id}/favorite {on}、
/// GET /api/device/favorites、POST /api/device/history {deviceId,action,ts}、GET /api/device/history、
/// GET /api/notifications、POST /api/notifications/read {ids}、
/// POST /api/account/password-reset-request {account}、POST /api/account/password-reset-confirm {account,token,newPassword}。
/// 服务端不可达时结果携带 Offline=true，由调用方降级本地持久化。
/// </summary>
public sealed class ApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;

    public ApiClient(string? baseAddress = null, HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        if (baseAddress is not null)
        {
            _http.BaseAddress = new Uri(baseAddress);
        }
        else
        {
            var endpoints = P2PRemote.Session.ServerEndpoints.Default;
            _http.BaseAddress = new Uri($"http://{endpoints.AuthHost}:{endpoints.AuthPort}/");
        }
        _http.Timeout = TimeSpan.FromSeconds(8);
    }

    public async Task<ApiResult> RenameDeviceAsync(string token, string deviceId, string name, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, $"api/device/{Uri.EscapeDataString(deviceId)}/rename",
            new Dictionary<string, object?> { ["name"] = name }, ct).ConfigureAwait(false);

    public async Task<ApiResult> RemoveDeviceAsync(string token, string deviceId, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, $"api/device/{Uri.EscapeDataString(deviceId)}/remove", null, ct).ConfigureAwait(false);

    public async Task<ApiResult> SetFavoriteAsync(string token, string deviceId, bool on, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, $"api/device/{Uri.EscapeDataString(deviceId)}/favorite",
            new Dictionary<string, object?> { ["on"] = on }, ct).ConfigureAwait(false);

    public async Task<FavoritesResult> GetFavoritesAsync(string token, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(token, HttpMethod.Get, "api/device/favorites", null, ct).ConfigureAwait(false);
        using (payload)
        {
            var ids = payload is not null && payload.RootElement.TryGetProperty("devices", out JsonElement fav) && fav.ValueKind == JsonValueKind.Array
                ? fav.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("device_id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetProperty("device_id").GetString() ?? string.Empty)
                    .ToList()
                : new List<string>();
            return new FavoritesResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                DeviceIds = ids,
            };
        }
    }

    public async Task<ApiResult> AddHistoryAsync(string token, string deviceId, string action, long timestampUnixMs, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, "api/device/history", new Dictionary<string, object?>
        {
            ["deviceId"] = deviceId,
            ["action"] = action,
            ["ts"] = timestampUnixMs,
        }, ct).ConfigureAwait(false);

    public async Task<HistoryResult> GetHistoryAsync(string token, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(token, HttpMethod.Get, "api/device/history", null, ct).ConfigureAwait(false);
        using (payload)
        {
            var items = new List<HistoryItem>();
            if (payload is not null && payload.RootElement.TryGetProperty("items", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in arr.EnumerateArray())
                {
                    items.Add(new HistoryItem
                    {
                        DeviceId = e.TryGetProperty("device_id", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty,
                        Action = e.TryGetProperty("action", out JsonElement a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : string.Empty,
                        TimestampUnixMs = e.TryGetProperty("ts", out JsonElement t) && t.TryGetInt64(out long ts) ? ts : 0,
                    });
                }
            }
            return new HistoryResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                Items = items,
            };
        }
    }

    public async Task<NotificationsResult> GetNotificationsAsync(string token, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(token, HttpMethod.Get, "api/notifications", null, ct).ConfigureAwait(false);
        using (payload)
        {
            var items = new List<NotificationItem>();
            if (payload is not null && payload.RootElement.TryGetProperty("items", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in arr.EnumerateArray())
                {
                    items.Add(new NotificationItem
                    {
                        Id = e.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? string.Empty : string.Empty,
                        Title = e.TryGetProperty("title", out JsonElement title) && title.ValueKind == JsonValueKind.String ? title.GetString() ?? string.Empty : string.Empty,
                        Body = e.TryGetProperty("body", out JsonElement body) && body.ValueKind == JsonValueKind.String ? body.GetString() ?? string.Empty : string.Empty,
                        TimestampUnixMs = e.TryGetProperty("ts", out JsonElement ts) && ts.TryGetInt64(out long t) ? t : 0,
                        Read = e.TryGetProperty("read", out JsonElement read) && read.ValueKind == JsonValueKind.True,
                    });
                }
            }
            return new NotificationsResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                Items = items,
            };
        }
    }

    public async Task<ApiResult> MarkNotificationsReadAsync(string token, IEnumerable<string> ids, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, "api/notifications/read",
            new Dictionary<string, object?> { ["ids"] = ids.ToArray() }, ct).ConfigureAwait(false);

    public async Task<PasswordResetRequestResult> PasswordResetRequestAsync(string account, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(null, HttpMethod.Post, "api/account/password-reset-request",
            new Dictionary<string, object?> { ["account"] = account }, ct).ConfigureAwait(false);
        using (payload)
        {
            return new PasswordResetRequestResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                ResetTokenSent = payload is not null && payload.RootElement.TryGetProperty("resetTokenSent", out JsonElement sent) && sent.ValueKind == JsonValueKind.True,
                ViaEmail = payload is not null && payload.RootElement.TryGetProperty("viaEmail", out JsonElement via) && via.ValueKind == JsonValueKind.True,
            };
        }
    }

    /// <summary>发送验证码（contact=邮箱或手机号；purpose=bind 需登录态，reset/login/register 公开）。</summary>
    public async Task<ApiResult> ContactSendCodeAsync(string? token, string contact, string purpose, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, "api/account/contact/send-code", new Dictionary<string, object?>
        {
            ["contact"] = contact,
            ["purpose"] = purpose,
        }, ct).ConfigureAwait(false);

    /// <summary>兼容旧调用：发送邮箱验证码。</summary>
    public async Task<ApiResult> EmailSendCodeAsync(string? token, string email, string purpose, CancellationToken ct = default)
        => await ContactSendCodeAsync(token, email, purpose, ct).ConfigureAwait(false);

    /// <summary>绑定邮箱/手机号确认（需登录态）：服务端经萝卜芽代验验证码后写入账号。</summary>
    public async Task<ApiResult> ContactBindConfirmAsync(string token, string contact, string code, CancellationToken ct = default)
        => await SendAsync(token, HttpMethod.Post, "api/account/contact/bind-confirm", new Dictionary<string, object?>
        {
            ["contact"] = contact,
            ["code"] = code,
        }, ct).ConfigureAwait(false);

    /// <summary>兼容旧调用：绑定邮箱确认。</summary>
    public async Task<ApiResult> EmailBindConfirmAsync(string token, string email, string code, CancellationToken ct = default)
        => await ContactBindConfirmAsync(token, email, code, ct).ConfigureAwait(false);

    /// <summary>查询当前账号绑定的邮箱/手机号（需登录态）。</summary>
    public async Task<AccountContactResult> GetAccountContactAsync(string token, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(token, HttpMethod.Get, "api/account/contact", null, ct).ConfigureAwait(false);
        using (payload)
        {
            string? GetStr(string name) => payload is not null && payload.RootElement.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;
            return new AccountContactResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                Email = GetStr("email"),
                Phone = GetStr("phone"),
            };
        }
    }

    /// <summary>兼容旧调用：查询绑定的邮箱。</summary>
    public async Task<AccountEmailResult> GetAccountEmailAsync(string token, CancellationToken ct = default)
    {
        var r = await GetAccountContactAsync(token, ct).ConfigureAwait(false);
        return new AccountEmailResult { Ok = r.Ok, Error = r.Error, HttpStatus = r.HttpStatus, Offline = r.Offline, Email = r.Email };
    }

    /// <summary>邮箱验证码验码换重置令牌（公开；服务端经萝卜芽代验）。</summary>
    public async Task<PasswordResetVerifyCodeResult> PasswordResetVerifyCodeAsync(string email, string code, CancellationToken ct = default)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(null, HttpMethod.Post, "api/account/password-reset-verify-code",
            new Dictionary<string, object?> { ["email"] = email, ["code"] = code }, ct).ConfigureAwait(false);
        using (payload)
        {
            string? GetStr(string name) => payload is not null && payload.RootElement.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;
            return new PasswordResetVerifyCodeResult
            {
                Ok = result.Ok,
                Error = result.Error,
                HttpStatus = result.HttpStatus,
                Offline = result.Offline,
                Account = GetStr("account"),
                ResetToken = GetStr("resetToken"),
            };
        }
    }

    public async Task<ApiResult> PasswordResetConfirmAsync(string account, string token, string newPassword, CancellationToken ct = default)
        => await SendAsync(null, HttpMethod.Post, "api/account/password-reset-confirm", new Dictionary<string, object?>
        {
            ["account"] = account,
            ["token"] = token,
            ["newPassword"] = newPassword,
        }, ct).ConfigureAwait(false);

    private async Task<ApiResult> SendAsync(string? token, HttpMethod method, string path, Dictionary<string, object?>? body, CancellationToken ct)
    {
        (ApiResult result, JsonDocument? payload) = await SendForPayloadAsync(token, method, path, body, ct).ConfigureAwait(false);
        payload?.Dispose();
        return result;
    }

    private async Task<(ApiResult Result, JsonDocument? Payload)> SendForPayloadAsync(
        string? token, HttpMethod method, string path, Dictionary<string, object?>? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
            }
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonDocument? payload = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    payload = JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                }
            }
            bool ok = response.IsSuccessStatusCode &&
                      (payload is null || !payload.RootElement.TryGetProperty("ok", out JsonElement okEl) || okEl.ValueKind != JsonValueKind.False);
            string? error = null;
            if (!ok)
            {
                if (payload is not null && payload.RootElement.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String)
                {
                    error = errEl.GetString();
                }
                error ??= $"HTTP {status}";
            }
            // payload 交由调用方提取数据后释放（SendAsync 路径立即释放）。
            return (new ApiResult { Ok = ok, Error = error, HttpStatus = status, Offline = false }, payload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (new ApiResult { Ok = false, Error = $"服务端不可达：{ex.Message}", HttpStatus = 0, Offline = true }, null);
        }
    }
}
