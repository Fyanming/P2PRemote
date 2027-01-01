using P2PRemote.App.Models;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Lan;

namespace P2PRemote.App.Services;

public sealed class RestoreResult
{
    public required AccountSession Session { get; init; }
    public required IReadOnlyList<DeviceInfo> Devices { get; init; }
}

/// <summary>认证与账号设备服务：封装 AuthClient，并维护本机设备身份与本地会话存储。</summary>
public sealed class AuthService : IAsyncDisposable
{
    private readonly AuthClient _client = new();
    private readonly SessionStore _store;

    public AuthService(SessionStore store)
    {
        _store = store;
    }

    public AccountSession? Session => _store.Current;

    /// <summary>被控端 host.json 已绑定的设备身份：App 登录同账号时优先复用，避免同一机器生成两个设备码。</summary>
    public Func<string, (string DeviceId, string DeviceSecret)?>? HostIdentityLookup { get; set; }

    /// <summary>本机 LAN Ed25519 身份（随设备码持久化到 %LocalAppData%\P2PRemote\lan_identity.json）。</summary>
    public LanIdentity? LanIdentity { get; private set; }

    public async Task<RestoreResult?> TryRestoreAsync(CancellationToken ct = default)
    {
        var saved = _store.Load();
        if (saved is null || string.IsNullOrWhiteSpace(saved.Token))
        {
            return null;
        }
        try
        {
            var devices = await _client.GetDevicesAsync(saved.Token, ct).ConfigureAwait(false);
            await EnsureLocalDeviceAsync(saved, devices, ct).ConfigureAwait(false);
            EnsureLanIdentity(saved);
            _store.Save(saved, persist: saved.Remember);
            return new RestoreResult { Session = saved, Devices = devices };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _store.Clear();
            return null;
        }
    }

    public async Task<(bool Ok, string? Error)> LoginAsync(string username, string password, bool remember, CancellationToken ct = default)
    {
        try
        {
            var login = await _client.LoginAsync(username, password, ct).ConfigureAwait(false);
            if (!login.Ok || string.IsNullOrEmpty(login.Token))
            {
                return (false, string.IsNullOrWhiteSpace(login.Error) ? "登录失败，请检查账号与密码" : login.Error);
            }

            // 服务端可能解析出与入参不同的账号名（手机号→用户名映射/萝卜芽代验建号）
            var resolvedName = string.IsNullOrWhiteSpace(login.Username) ? username : login.Username!;
            var saved = _store.Load();
            var session = new AccountSession
            {
                Token = login.Token,
                Username = resolvedName,
                Remember = remember,
                DeviceId = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) ? saved.DeviceId : string.Empty,
                DeviceSecret = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) ? saved.DeviceSecret : string.Empty,
                LocalPasswordSet = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) && saved.LocalPasswordSet,
            };
            if (string.IsNullOrEmpty(session.DeviceId) && HostIdentityLookup?.Invoke(resolvedName) is { } preferred)
            {
                session.DeviceId = preferred.DeviceId;
                session.DeviceSecret = preferred.DeviceSecret;
            }

            var devices = login.Devices;
            await EnsureLocalDeviceAsync(session, devices, ct).ConfigureAwait(false);
            EnsureLanIdentity(session);
            _store.Save(session, persist: remember);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"无法连接认证服务：{ex.Message}");
        }
    }

    public async Task<(bool Ok, string? Error)> RegisterAsync(string username, string password, string phone, string smsCode, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.RegisterAsync(username, password, phone, smsCode, ct).ConfigureAwait(false);
            return result.Ok
                ? (true, null)
                : (false, string.IsNullOrWhiteSpace(result.Error) ? "注册失败" : result.Error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"无法连接认证服务：{ex.Message}");
        }
    }

    /// <summary>注册发码（经萝卜芽发短信验证码到手机号）。</summary>
    public async Task<(bool Ok, string? Error)> RegisterSendCodeAsync(string phone, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.RegisterSendCodeAsync(phone, ct).ConfigureAwait(false);
            return result.Ok
                ? (true, null)
                : (false, string.IsNullOrWhiteSpace(result.Error) ? "验证码发送失败" : result.Error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"无法连接认证服务：{ex.Message}");
        }
    }

    /// <summary>验证码登录（手机号/邮箱 + 验证码，经萝卜芽代验；账号不存在时服务端自动建号）。</summary>
    public async Task<(bool Ok, string? Error)> LoginCodeAsync(string contact, string code, bool remember, CancellationToken ct = default)
    {
        try
        {
            var login = await _client.LoginCodeAsync(contact, code, ct).ConfigureAwait(false);
            if (!login.Ok || string.IsNullOrEmpty(login.Token))
            {
                return (false, string.IsNullOrWhiteSpace(login.Error) ? "验证码登录失败" : login.Error);
            }
            var resolvedName = string.IsNullOrWhiteSpace(login.Username) ? contact : login.Username!;
            var saved = _store.Load();
            var session = new AccountSession
            {
                Token = login.Token,
                Username = resolvedName,
                Remember = remember,
                DeviceId = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) ? saved.DeviceId : string.Empty,
                DeviceSecret = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) ? saved.DeviceSecret : string.Empty,
                LocalPasswordSet = saved is not null && string.Equals(saved.Username, resolvedName, StringComparison.Ordinal) && saved.LocalPasswordSet,
            };
            if (string.IsNullOrEmpty(session.DeviceId) && HostIdentityLookup?.Invoke(resolvedName) is { } preferred)
            {
                session.DeviceId = preferred.DeviceId;
                session.DeviceSecret = preferred.DeviceSecret;
            }
            await EnsureLocalDeviceAsync(session, login.Devices, ct).ConfigureAwait(false);
            EnsureLanIdentity(session);
            _store.Save(session, persist: remember);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"无法连接认证服务：{ex.Message}");
        }
    }

    /// <summary>发验证码（contact=手机号/邮箱；purpose=register/login 公开，bind 需登录态传 token）。</summary>
    public async Task<(bool Ok, string? Error)> SendCodeAsync(string contact, string purpose, string? token = null, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.ContactSendCodeAsync(contact, purpose, token, ct).ConfigureAwait(false);
            return result.Ok
                ? (true, null)
                : (false, string.IsNullOrWhiteSpace(result.Error) ? "验证码发送失败" : result.Error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"无法连接认证服务：{ex.Message}");
        }
    }

    public async Task<IReadOnlyList<DeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        var session = _store.Current ?? throw new InvalidOperationException("尚未登录");
        var devices = await _client.GetDevicesAsync(session.Token, ct).ConfigureAwait(false);
        await EnsureLocalDeviceAsync(session, devices, ct).ConfigureAwait(false);
        EnsureLanIdentity(session);
        _store.Save(session, persist: session.Remember);
        return devices;
    }

    public async Task<DevicePasswordResult> SetLocalDevicePasswordAsync(string password, CancellationToken ct = default)
    {
        var session = _store.Current ?? throw new InvalidOperationException("尚未登录");
        if (string.IsNullOrEmpty(session.DeviceId) || string.IsNullOrEmpty(session.DeviceSecret))
        {
            return new DevicePasswordResult { Ok = false, Error = "本机设备尚未注册到账号" };
        }
        var result = await _client.SetDevicePasswordAsync(session.DeviceId, session.DeviceSecret, password, ct).ConfigureAwait(false);
        if (result.Ok)
        {
            session.LocalPasswordSet = true;
            _store.Save(session, persist: session.Remember);
        }
        return result;
    }

    /// <summary>本机连接密码在服务端更新成功后由 Host 侧回调，保持 App 会话中的状态一致。</summary>
    public void MarkLocalPasswordSet()
    {
        var session = _store.Current;
        if (session is null)
        {
            return;
        }
        session.LocalPasswordSet = true;
        _store.Save(session, persist: session.Remember);
    }

    public void Logout() => _store.Clear();

    private void EnsureLanIdentity(AccountSession session)
    {
        if (string.IsNullOrEmpty(session.DeviceId))
        {
            return;
        }
        try
        {
            if (LanIdentity is null || LanIdentity.DeviceId != session.DeviceId)
            {
                LanIdentity = LanIdentity.LoadOrCreate(LanIdentityStore.DefaultPath(), session.DeviceId);
            }
        }
        catch
        {
        }
    }

    private async Task EnsureLocalDeviceAsync(AccountSession session, IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        bool hasStoredIdentity = !string.IsNullOrEmpty(session.DeviceId) && !string.IsNullOrEmpty(session.DeviceSecret);
        bool storedInList = hasStoredIdentity && devices.Any(d => d.DeviceId == session.DeviceId);
        if (storedInList)
        {
            return;
        }
        if (hasStoredIdentity && devices.Count == 0)
        {
            // 服务端列表为空但本地有设备凭证：保留本地身份，后续请求会给出明确错误。
            return;
        }
        if (!hasStoredIdentity && HostIdentityLookup?.Invoke(session.Username) is { } preferred
            && !string.IsNullOrEmpty(preferred.DeviceId) && !string.IsNullOrEmpty(preferred.DeviceSecret)
            && (devices.Count == 0 || devices.Any(d => d.DeviceId == preferred.DeviceId)))
        {
            session.DeviceId = preferred.DeviceId;
            session.DeviceSecret = preferred.DeviceSecret;
            return;
        }
        try
        {
            var created = await _client.CreateDeviceAsync(session.Token, ct).ConfigureAwait(false);
            if (created.Ok && !string.IsNullOrEmpty(created.DeviceId) && !string.IsNullOrEmpty(created.DeviceSecret))
            {
                session.DeviceId = created.DeviceId;
                session.DeviceSecret = created.DeviceSecret;
                session.LocalPasswordSet = false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 设备注册失败不阻断进入设备页；界面会提示本机设备码不可用。
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync().ConfigureAwait(false);
    }
}
