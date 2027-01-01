using P2PRemote.Session;
using P2PRemote.Session.Auth;
using DeviceInfo = P2PRemote.Session.Auth.DeviceInfo;

namespace P2PRemote.Mobile.Services;

/// <summary>本机设备身份（登录后创建/复用），持久化到 Preferences。</summary>
public sealed class AccountState
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceSecret { get; set; } = string.Empty;
    public bool Remember { get; set; }
}

/// <summary>账号与设备身份存取（Preferences 明文保存 Token/Secret，与 Windows 端 devices.json 等价）。</summary>
public static class SessionStore
{
    private const string Prefix = "p2p.";

    public static AccountState Load()
    {
        var state = new AccountState
        {
            Token = Microsoft.Maui.Storage.Preferences.Get(Prefix + "token", string.Empty),
            Username = Microsoft.Maui.Storage.Preferences.Get(Prefix + "username", string.Empty),
            DeviceId = Microsoft.Maui.Storage.Preferences.Get(Prefix + "device_id", string.Empty),
            DeviceSecret = Microsoft.Maui.Storage.Preferences.Get(Prefix + "device_secret", string.Empty),
            Remember = Microsoft.Maui.Storage.Preferences.Get(Prefix + "remember", false),
        };
        return state;
    }

    public static void Save(AccountState state, bool persist)
    {
        if (!persist)
        {
            Clear();
            return;
        }
        Microsoft.Maui.Storage.Preferences.Set(Prefix + "token", state.Token);
        Microsoft.Maui.Storage.Preferences.Set(Prefix + "username", state.Username);
        Microsoft.Maui.Storage.Preferences.Set(Prefix + "device_id", state.DeviceId);
        Microsoft.Maui.Storage.Preferences.Set(Prefix + "device_secret", state.DeviceSecret);
        Microsoft.Maui.Storage.Preferences.Set(Prefix + "remember", true);
    }

    public static void Clear()
    {
        Microsoft.Maui.Storage.Preferences.Remove(Prefix + "token");
        Microsoft.Maui.Storage.Preferences.Remove(Prefix + "username");
        Microsoft.Maui.Storage.Preferences.Remove(Prefix + "device_id");
        Microsoft.Maui.Storage.Preferences.Remove(Prefix + "device_secret");
        Microsoft.Maui.Storage.Preferences.Remove(Prefix + "remember");
    }
}

/// <summary>认证服务：登录（用户名/密码）→ 拉设备列表 → 确保本机设备身份。</summary>
public sealed class AuthService
{
    private AuthClient? _client;

    private AuthClient Client => _client ??= new AuthClient(ServerEndpoints.Default);

    public AccountState State { get; } = SessionStore.Load();

    /// <summary>登录并确保本机有设备身份；返回错误信息（成功为 null）。</summary>
    public async Task<string?> LoginAsync(string username, string password, bool remember, CancellationToken ct = default)
    {
        try
        {
            var login = await Client.LoginAsync(username, password, ct).ConfigureAwait(false);
            if (!login.Ok || string.IsNullOrEmpty(login.Token))
            {
                return string.IsNullOrWhiteSpace(login.Error) ? "登录失败，请检查账号与密码" : login.Error;
            }
            string resolved = string.IsNullOrWhiteSpace(login.Username) ? username : login.Username!;
            State.Token = login.Token;
            State.Username = resolved;
            State.Remember = remember;
            var devices = login.Devices;
            await EnsureLocalDeviceAsync(devices, ct).ConfigureAwait(false);
            SessionStore.Save(State, remember);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"无法连接认证服务：{ex.Message}";
        }
    }

    public async Task<IReadOnlyList<DeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        var devices = await Client.GetDevicesAsync(State.Token, ct).ConfigureAwait(false);
        await EnsureLocalDeviceAsync(devices, ct).ConfigureAwait(false);
        SessionStore.Save(State, State.Remember);
        return devices;
    }

    public bool HasSession => !string.IsNullOrEmpty(State.Token);

    private async Task EnsureLocalDeviceAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        // 本机设备身份已完整（首次创建时服务端返回 secret 并持久化）→ 直接复用
        if (!string.IsNullOrEmpty(State.DeviceId) && !string.IsNullOrEmpty(State.DeviceSecret))
        {
            return;
        }
        // 设备列表无法取回 secret，只能新建一台移动端设备
        var created = await Client.CreateDeviceAsync(State.Token, ct).ConfigureAwait(false);
        if (created.Ok && !string.IsNullOrEmpty(created.DeviceId) && !string.IsNullOrEmpty(created.DeviceSecret))
        {
            State.DeviceId = created.DeviceId;
            State.DeviceSecret = created.DeviceSecret;
        }
    }

}
