using P2PRemote.Crypto;

namespace P2PRemote.Session.Auth;

/// <summary>客户端版本过低 / 服务端版本门控 426 时抛出，调用方应提示用户升级，不再重试。</summary>
public sealed class ClientVersionGateException : Exception
{
    public ClientVersionGateException(int httpStatus, string? code, string? message, string? minVersion = null)
        : base(message ?? "客户端版本过低，请升级")
    {
        HttpStatus = httpStatus;
        Code = code;
        MinVersion = minVersion;
    }

    public int HttpStatus { get; }
    public string? Code { get; }
    public string? MinVersion { get; }
}

/// <summary>
/// 设备身份公钥登记器（§9.3 #2）：设备首次生成密钥后 / 每次启动幂等调用 POST /api/device/identity；
/// 失败按 1s/2s/4s/8s/16s/32s（上限 60s）指数退避重试；**不重新生成密钥**；
/// 426（E2E_CLIENT_VERSION_REQUIRED / CLIENT_VERSION_TOO_OLD）立即停止并抛 <see cref="ClientVersionGateException"/>。
/// 登记成功前 <see cref="Registered"/> 为 false，Agent 会话应 fail-closed 拒绝（PEER_AUTH_FAILED）。
/// </summary>
public sealed class DeviceIdentityRegistrar
{
    private readonly AuthClient _auth;
    private readonly string _deviceId;
    private readonly string _deviceSecret;
    private readonly DeviceIdentity _identity;
    private readonly Action<string>? _log;

    public DeviceIdentityRegistrar(
        AuthClient auth,
        string deviceId,
        string deviceSecret,
        DeviceIdentity identity,
        Action<string>? log = null)
    {
        _auth = auth;
        _deviceId = deviceId;
        _deviceSecret = deviceSecret;
        _identity = identity;
        _log = log;
    }

    public bool Registered { get; private set; }

    public DeviceIdentityResult? LastResult { get; private set; }

    /// <summary>执行一次登记（幂等）；不抛网络异常（除取消），结果通过返回值与 LastResult 观察。</summary>
    public async Task<DeviceIdentityResult> RegisterOnceAsync(CancellationToken ct = default)
    {
        DeviceIdentityResult result;
        try
        {
            result = await _auth.RegisterDeviceIdentityAsync(_deviceId, _deviceSecret, _identity.PublicKeyBase64Url, "ed25519", ct)
                .ConfigureAwait(false);
        }
        catch (AuthTlsPinMismatchException)
        {
            Registered = false;
            throw;
        }
        catch (HttpRequestException ex)
        {
            Registered = false;
            result = new DeviceIdentityResult { Ok = false, Error = ex.Message, HttpStatus = 0 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not AuthTlsPinMismatchException)
        {
            Registered = false;
            result = new DeviceIdentityResult { Ok = false, Error = ex.Message, HttpStatus = 0 };
        }
        LastResult = result;
        Registered = result.Ok;
        if (result.Ok)
        {
            _log?.Invoke($"[identity] 设备身份公钥已登记 device={_deviceId} updated={result.Updated}");
        }
        else if (result.HttpStatus == 426)
        {
            string? min = result.MinClientVersion ?? result.E2eMinClientVersion;
            throw new ClientVersionGateException(426, result.Code, result.Error, min);
        }
        else
        {
            _log?.Invoke($"[identity] 登记失败 http={result.HttpStatus} code={result.Code} err={result.Error}");
        }
        return result;
    }

    /// <summary>指数退避重试登记，直到成功、遇到 426 或取消（backoff: 1s/2s/4s/8s/16s/32s，上限 60s）。</summary>
    private static int CompareVersion(string version, string min)
    {
        string[] a = version.Split('.');
        string[] b = min.Split('.');
        for (int i = 0; i < 3; i++)
        {
            int av = i < a.Length && int.TryParse(a[i], out int x) ? x : 0;
            int bv = i < b.Length && int.TryParse(b[i], out int y) ? y : 0;
            if (av != bv)
            {
                return av < bv ? -1 : 1;
            }
        }
        return 0;
    }

    public async Task<bool> RegisterWithBackoffAsync(CancellationToken ct = default, Func<int, TimeSpan>? backoff = null)
    {
        TimeSpan DelayFor(int attempt)
        {
            if (backoff is not null)
            {
                return backoff(attempt);
            }
            int seconds = Math.Min(60, 1 << Math.Min(attempt, 6));
            return TimeSpan.FromSeconds(seconds);
        }

        // 启动自检：/api/meta 必须声明支持 E2E 且版本门控可满足，否则 fail-closed
        try
        {
            MetaResult meta = await _auth.GetMetaAsync(ct).ConfigureAwait(false);
            if (!meta.Ok)
            {
                _log?.Invoke($"[identity] /api/meta 不可用: {meta.Error}");
                return false;
            }
            if (!meta.FeatureE2e)
            {
                throw new PeerE2eUnavailableException("认证服务未声明支持端到端认证（/api/meta features.e2e=false）");
            }
            if (meta.MinClientVersion is not null && CompareVersion(P2PClientInfo.ClientVersion, meta.MinClientVersion) < 0)
            {
                throw new ClientVersionGateException(426, "CLIENT_VERSION_TOO_OLD", "客户端版本过低，请升级", meta.MinClientVersion);
            }
        }
        catch (AuthTlsPinMismatchException)
        {
            throw;
        }
        catch (PeerE2eUnavailableException)
        {
            throw;
        }
        catch (ClientVersionGateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"[identity] /api/meta 检查失败: {ex.Message}");
        }
        for (int attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            DeviceIdentityResult result = await RegisterOnceAsync(ct).ConfigureAwait(false);
            if (result.Ok)
            {
                return true;
            }
            try
            {
                await Task.Delay(DelayFor(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }
}
