using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace P2PRemote.Session.Auth;

public sealed class AuthModels
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("devices")]
    public List<DeviceInfo>? Devices { get; set; }
}

public sealed class DeviceInfo
{
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("online")]
    public bool Online { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("lastSeen")]
    public long? LastSeen { get; set; }
}

public sealed class AuthResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Token { get; init; }
    public string? DeviceId { get; init; }
}

public sealed class LoginResult
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Token { get; init; }
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

/// <summary>
/// 登录/注册服务客户端：8.163.29.60 TCP 10163，按“一行一个 JSON 请求/响应”实现。
///
/// 注意：服务端源码未入库，以下消息字段是依据项目档案（注册/登录/设备申领/设备列表、
/// scrypt 密码哈希、9 位设备码、30 天 token）推断的假设协议，尚未与线上服务联调验证。
/// 联调时若字段不一致，只需调整本文件与 <see cref="AuthModels"/>。
/// </summary>
public sealed class AuthClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ServerEndpoints _endpoints;

    public AuthClient(ServerEndpoints? endpoints = null)
    {
        _endpoints = endpoints ?? ServerEndpoints.Default;
    }

    public Task<AuthResult> RegisterAsync(string username, string password, string deviceName, CancellationToken ct = default) =>
        SendExpectAuthAsync(new Dictionary<string, object?>
        {
            ["type"] = "register",
            ["username"] = username,
            ["password"] = password,
            ["deviceName"] = deviceName,
        }, ct);

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        var response = await SendAsync(new Dictionary<string, object?>
        {
            ["type"] = "login",
            ["username"] = username,
            ["password"] = password,
        }, ct).ConfigureAwait(false);

        return new LoginResult
        {
            Ok = response.Ok,
            Error = response.Error,
            Token = response.Token,
            Devices = response.Devices ?? new List<DeviceInfo>(),
        };
    }

    public async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(string token, CancellationToken ct = default)
    {
        var response = await SendAsync(new Dictionary<string, object?>
        {
            ["type"] = "devices",
            ["token"] = token,
        }, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            throw new InvalidOperationException($"获取设备列表失败: {response.Error}");
        }
        return response.Devices ?? new List<DeviceInfo>();
    }

    public Task<AuthResult> ClaimDeviceAsync(string token, string deviceId, string name, CancellationToken ct = default) =>
        SendExpectAuthAsync(new Dictionary<string, object?>
        {
            ["type"] = "claim_device",
            ["token"] = token,
            ["deviceId"] = deviceId,
            ["name"] = name,
        }, ct);

    private async Task<AuthResult> SendExpectAuthAsync(Dictionary<string, object?> request, CancellationToken ct)
    {
        var response = await SendAsync(request, ct).ConfigureAwait(false);
        return new AuthResult { Ok = response.Ok, Error = response.Error, Token = response.Token, DeviceId = response.DeviceId };
    }

    private async Task<AuthModels> SendAsync(Dictionary<string, object?> request, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(_endpoints.AuthHost, _endpoints.AuthPort, ct).ConfigureAwait(false);
        using var stream = client.GetStream();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

        string json = JsonSerializer.Serialize(request, JsonOptions);
        await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);

        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line))
        {
            throw new IOException("认证服务返回空响应（可能服务端或隧道异常）");
        }
        return JsonSerializer.Deserialize<AuthModels>(line, JsonOptions)
               ?? throw new InvalidDataException("认证服务响应无法解析");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
