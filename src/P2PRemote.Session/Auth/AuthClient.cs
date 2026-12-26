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
    public string? Token { get; init; }
    public string? DeviceId { get; init; }
    public string? DeviceSecret { get; init; }
}

public sealed class LoginResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Token { get; init; }
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

/// <summary>
/// 登录/注册服务客户端：8.163.29.60 TCP 10163（服务端内部 8080，经 frp 映射），HTTP JSON API：
/// POST /api/register、POST /api/login、POST /api/device（申请并绑定设备，需 Bearer token）、
/// GET /api/device（设备列表，需 Bearer token）。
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
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new AuthModels { Ok = false, Error = $"认证服务返回空响应 (HTTP {(int)response.StatusCode})" };
        }

        AuthModels? model;
        try
        {
            model = JsonSerializer.Deserialize<AuthModels>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return new AuthModels { Ok = false, Error = $"认证服务响应无法解析 (HTTP {(int)response.StatusCode})" };
        }
        if (model is null)
        {
            return new AuthModels { Ok = false, Error = $"认证服务响应为空 (HTTP {(int)response.StatusCode})" };
        }
        if (!model.Ok && string.IsNullOrEmpty(model.Error) && !response.IsSuccessStatusCode)
        {
            model.Error = $"HTTP {(int)response.StatusCode}";
        }
        return model;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
