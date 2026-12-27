using P2PRemote.Crypto;

namespace P2PRemote.Session.Auth;

/// <summary>
/// NEW-R5-01：WAN 控制端设备身份辅助（App WPF 远控与回归共用）。
/// 生成/加载本机 Ed25519 身份（%LocalAppData%\P2PRemote\keys\device_identity.key，Windows DPAPI），
/// 并在发起 WAN 打洞前登记公钥到 Auth (/api/device/identity)，保证 Punch offer e2e=true 且可执行 PPE1 握手。
/// </summary>
public static class ClientWanIdentity
{
    public static DeviceIdentity LoadOrCreate(string? keyPath = null, IKeyProtector? protector = null)
        => DeviceIdentityStore.LoadOrCreate(keyPath, protector);

    public static async Task<DeviceIdentity> EnsureRegisteredAsync(
        ServerEndpoints endpoints,
        string deviceId,
        string deviceSecret,
        DeviceIdentity identity,
        CancellationToken ct = default,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(identity);
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(deviceSecret))
        {
            throw new ArgumentException("设备身份登记需要 deviceId 与 deviceSecret");
        }
        Exception? last = null;
        DeviceIdentityResult? lastResult = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var auth = new AuthClient(endpoints);
                var registrar = new DeviceIdentityRegistrar(auth, deviceId, deviceSecret, identity, log);
                DeviceIdentityResult result = await registrar.RegisterOnceAsync(ct).ConfigureAwait(false);
                lastResult = result;
                if (result.Ok)
                {
                    return identity;
                }
                last = new InvalidOperationException($"设备身份公钥登记失败（HTTP {result.HttpStatus}）：{result.Error}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ClientVersionGateException)
            {
                throw;
            }
            catch (AuthTlsPinMismatchException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
            }
            if (attempt < 2)
            {
                await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw last ?? new InvalidOperationException($"设备身份公钥登记失败：{lastResult?.Error ?? "未知错误"}");
    }
}
