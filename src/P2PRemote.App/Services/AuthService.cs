using P2PRemote.App.Models;
using P2PRemote.Crypto;
using P2PRemote.Session;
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

    /// <summary>本机 LAN Ed25519 身份（随设备码持久化到 %LocalAppData%\P2PRemote\lan_identity.json）。</summary>
    public LanIdentity? LanIdentity { get; private set; }

    /// <summary>NEW-R5-01：本机 E2E WAN 设备身份（与 Punch/PPE1 共用；同一密钥文件）。</summary>
    public DeviceIdentity? DeviceIdentity { get; private set; }

    /// <summary>加载（或首次生成）本机 E2E 设备身份私钥。</summary>
    public DeviceIdentity GetOrLoadDeviceIdentity()
    {
        return DeviceIdentity ??= ClientWanIdentity.LoadOrCreate();
    }

    /// <summary>NEW-R5-01：确保本机设备公钥已登记到 Auth（Punch offer e2e=true 前置）；返回本机身份供 Negotiator 使用。</summary>
    public async Task<DeviceIdentity> EnsureDeviceIdentityAsync(CancellationToken ct = default)
    {
        var session = _store.Current ?? throw new InvalidOperationException("尚未登录");
        if (string.IsNullOrEmpty(session.DeviceId) || string.IsNullOrEmpty(session.DeviceSecret))
        {
            throw new InvalidOperationException("本机设备未注册到账号，无法登记 E2E 设备身份");
        }
        DeviceIdentity identity = GetOrLoadDeviceIdentity();
        await ClientWanIdentity.EnsureRegisteredAsync(
            ServerEndpoints.Default,
            session.DeviceId,
            session.DeviceSecret,
            identity,
            ct).ConfigureAwait(false);
        return identity;
    }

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
            await TryRegisterIdentityAsync(ct).ConfigureAwait(false);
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

            var saved = _store.Load();
            var session = new AccountSession
            {
                Token = login.Token,
                Username = username,
                Remember = remember,
                DeviceId = saved is not null && string.Equals(saved.Username, username, StringComparison.Ordinal) ? saved.DeviceId : string.Empty,
                DeviceSecret = saved is not null && string.Equals(saved.Username, username, StringComparison.Ordinal) ? saved.DeviceSecret : string.Empty,
                LocalPasswordSet = saved is not null && string.Equals(saved.Username, username, StringComparison.Ordinal) && saved.LocalPasswordSet,
            };

            var devices = login.Devices;
            await EnsureLocalDeviceAsync(session, devices, ct).ConfigureAwait(false);
            EnsureLanIdentity(session);
            _store.Save(session, persist: remember);
            await TryRegisterIdentityAsync(ct).ConfigureAwait(false);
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

    public async Task<(bool Ok, string? Error)> RegisterAsync(string username, string password, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.RegisterAsync(username, password, ct).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<DeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        var session = _store.Current ?? throw new InvalidOperationException("尚未登录");
        var devices = await _client.GetDevicesAsync(session.Token, ct).ConfigureAwait(false);
        await EnsureLocalDeviceAsync(session, devices, ct).ConfigureAwait(false);
        EnsureLanIdentity(session);
        _store.Save(session, persist: session.Remember);
        await TryRegisterIdentityAsync(ct).ConfigureAwait(false);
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

    public void Logout() => _store.Clear();

    private async Task TryRegisterIdentityAsync(CancellationToken ct)
    {
        try
        {
            await EnsureDeviceIdentityAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 登录/刷新阶段网络抖动不阻断登录；发起远控前 EnsureDeviceIdentityAsync 会 fail-closed 重试
        }
    }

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
