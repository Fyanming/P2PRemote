using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using P2PRemote.Crypto;

namespace P2PRemote.ProtocolIT;

/// <summary>
/// 与线上服务端源码（C:\p2p-relay\auth-server.js / relay-server.js、C:\p2p-punch\punch-server.js）
/// 行为一致的本地协议桩，仅用于 Linux 本地双进程协议联调。
/// </summary>
internal sealed class MockAuthState
{
    private sealed class DeviceRecord
    {
        public required string DeviceId { get; init; }
        public required string Secret { get; init; }
        public required string Owner { get; init; }
        public long Created { get; init; }
        public PasswordRecord? Password { get; set; }
        public string? IdentityPub { get; set; }
        public long? IdentityUpdated { get; set; }
    }

    private sealed record PasswordRecord(string Salt, string Hash, long Updated);

    private sealed record TicketRecord(string DeviceId, string? RequesterDeviceId, long Created, long Expires);

    private sealed class FailureRecord
    {
        public List<long> Failures { get; } = new();
        public long LockedUntil { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _users = new();
    private readonly Dictionary<string, string> _tokens = new();
    private readonly Dictionary<string, DeviceRecord> _devices = new();
    private readonly Dictionary<string, TicketRecord> _tickets = new(); // sha256(ticket) -> 票据
    private readonly Dictionary<string, FailureRecord> _passwordFailures = new();
    private readonly Dictionary<string, List<long>> _authorizeRate = new();
    private readonly int _authorizeRateMax;
    private readonly long _ticketTtlMs;
    private readonly int _maxFailures;
    private readonly long _failureWindowMs;
    private readonly long _lockMs;
    private const long AuthorizeRateWindowMs = 60 * 1000;

    public MockAuthState(
        int authorizeRateMax = 120,
        long ticketTtlMs = 120_000,
        int maxFailures = 5,
        long failureWindowMs = 10 * 60 * 1000,
        long lockMs = 5 * 60 * 1000)
    {
        _authorizeRateMax = authorizeRateMax;
        _ticketTtlMs = ticketTtlMs;
        _maxFailures = maxFailures;
        _failureWindowMs = failureWindowMs;
        _lockMs = lockMs;
    }

    /// <summary>测试钩子：为 true 时下一张签发的票据立即过期，用于验证客户端票据过期后的重新取票重试。</summary>
    public bool ExpireNextTicketOnce { get; set; }

    public (int Status, Dictionary<string, object?> Body) Register(string? username, string? password)
    {
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return (400, Error("需要 username 和 password"));
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[a-zA-Z0-9_\\-]{3,32}$"))
        {
            return (400, Error("用户名只能是 3-32 位字母/数字/下划线/横线"));
        }
        if (password.Length < 6)
        {
            return (400, Error("密码至少 6 位"));
        }
        lock (_gate)
        {
            if (_users.ContainsKey(username))
            {
                return (409, Error("用户已存在"));
            }
            _users[username] = password;
        }
        return (200, Ok());
    }

    public (int Status, Dictionary<string, object?> Body) Login(string? username, string? password)
    {
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return (400, Error("需要 username 和 password"));
        }
        lock (_gate)
        {
            if (!_users.TryGetValue(username, out string? stored) || stored != password)
            {
                return (401, Error("用户名或密码错误"));
            }
            string token = RandomHex(24);
            _tokens[token] = username;
            var devices = _devices.Values
                .Where(d => d.Owner == username)
                .Select(d => new Dictionary<string, object?> { ["device_id"] = d.DeviceId, ["created"] = d.Created })
                .ToList();
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["token"] = token,
                ["devices"] = devices,
            });
        }
    }

    public (int Status, Dictionary<string, object?> Body) CreateDevice(string? token)
    {
        lock (_gate)
        {
            if (!ValidateTokenLocked(token, out string? user))
            {
                return (401, Error("token 无效或过期"));
            }
            string deviceId;
            do
            {
                deviceId = RandomNumberGenerator.GetInt32(100000000, 1000000000).ToString();
            } while (_devices.ContainsKey(deviceId));
            string secret = RandomHex(24);
            _devices[deviceId] = new DeviceRecord { DeviceId = deviceId, Secret = secret, Owner = user!, Created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["device_id"] = deviceId,
                ["device_secret"] = secret,
            });
        }
    }

    public (int Status, Dictionary<string, object?> Body) ListDevices(string? token)
    {
        lock (_gate)
        {
            if (!ValidateTokenLocked(token, out string? user))
            {
                return (401, Error("token 无效或过期"));
            }
            var devices = _devices.Values
                .Where(d => d.Owner == user)
                .Select(d => new Dictionary<string, object?> { ["device_id"] = d.DeviceId, ["created"] = d.Created })
                .ToList();
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["devices"] = devices,
            });
        }
    }

    public bool VerifyDevice(string? deviceId, string? secret, out string? owner)
    {
        owner = null;
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(secret))
        {
            return false;
        }
        lock (_gate)
        {
            if (_devices.TryGetValue(deviceId, out DeviceRecord? d) && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(d.Secret), Encoding.UTF8.GetBytes(secret)))
            {
                owner = d.Owner;
                return true;
            }
        }
        return false;
    }

    public string? GetDeviceOwner(string deviceId)
    {
        lock (_gate)
        {
            return _devices.TryGetValue(deviceId, out DeviceRecord? d) ? d.Owner : null;
        }
    }

    public string? GetIdentityPub(string deviceId)
    {
        lock (_gate)
        {
            return _devices.TryGetValue(deviceId, out DeviceRecord? d) ? d.IdentityPub : null;
        }
    }

    /// <summary>POST /api/device/identity 状态逻辑（版本门控/参数校验由 MockAuthServer 处理）。</summary>
    public (int Status, Dictionary<string, object?> Body) SetIdentity(string? deviceId, string? secret, string? identityPub, string? alg)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(identityPub))
        {
            return (400, Error("需要 device_id、device_secret 和 identity_pub"));
        }
        if (!string.IsNullOrEmpty(alg) && alg != "ed25519")
        {
            return (400, Error("不支持的算法"));
        }
        if (!Base64Url.TryDecode(identityPub, out byte[] pub) || pub.Length != Ed25519.PublicKeySize)
        {
            return (400, Error("identity_pub 必须为 32 字节 Ed25519 公钥"));
        }
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out DeviceRecord? d) || !FixedTimeEquals(d.Secret, secret))
            {
                return (401, Error("设备凭证无效"));
            }
            bool updated = !string.IsNullOrEmpty(d.IdentityPub) && d.IdentityPub != identityPub;
            bool changed = d.IdentityPub != identityPub;
            d.IdentityPub = identityPub;
            d.IdentityUpdated = NowMs();
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["device_id"] = deviceId,
                ["identity_pub"] = identityPub,
                ["updated"] = updated,
                ["changed"] = changed,
            });
        }
    }

    public (bool Ok, string? IdentityPub) GetIdentity(string deviceId)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out DeviceRecord? d))
            {
                return (false, null);
            }
            return (true, d.IdentityPub);
        }
    }

    public (int Status, Dictionary<string, object?> Body, int? RetryAfterSeconds) SetDevicePassword(
        string? deviceId,
        string? secret,
        string? password)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(secret))
        {
            return (400, Error("需要 device_id 和 device_secret"), null);
        }
        if (password is null || password.Length < 6 || password.Length > 128)
        {
            return (400, Error("连接密码需为 6-128 位"), null);
        }
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out DeviceRecord? d) || !FixedTimeEquals(d.Secret, secret))
            {
                return (401, Error("设备凭证无效"), null);
            }
            long now = NowMs();
            string salt = RandomHex(16);
            bool updated = d.Password is not null;
            d.Password = new PasswordRecord(salt, HashPassword(password, salt), now);
            PruneTicketsLocked(now);
            RevokeTicketsForDeviceLocked(deviceId);
            _passwordFailures.Remove(deviceId);
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["device_id"] = deviceId,
                ["updated"] = updated,
            }, null);
        }
    }

    public (int Status, Dictionary<string, object?> Body, int? RetryAfterSeconds) Authorize(
        string? deviceId,
        string? password,
        string? requesterDeviceId,
        string source)
    {
        long now = NowMs();
        lock (_gate)
        {
            if (!CheckAuthorizeRateLocked(source, now, out int rateRetryAfter))
            {
                return (429, Error("请求过于频繁，请稍后再试"), rateRetryAfter);
            }
            if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(password))
            {
                return (400, Error("需要 device_id 和 password"), null);
            }
            string? requesterId = null;
            if (!string.IsNullOrEmpty(requesterDeviceId))
            {
                requesterId = requesterDeviceId;
                if (!System.Text.RegularExpressions.Regex.IsMatch(requesterId, "^[0-9]{9}$"))
                {
                    return (400, Error("requester_device_id 必须为 9 位数字"), null);
                }
            }
            int lockRetryAfter = GetDeviceLockLocked(deviceId, now);
            if (lockRetryAfter > 0)
            {
                return (429, Error("尝试过于频繁，请稍后再试"), lockRetryAfter);
            }
            _devices.TryGetValue(deviceId, out DeviceRecord? d);
            bool ok = d?.Password is { } pw && FixedTimeEquals(HashPassword(password, pw.Salt), pw.Hash);
            if (!ok)
            {
                bool locked = RecordPasswordFailureLocked(deviceId, now);
                if (locked)
                {
                    return (429, Error("尝试过于频繁，请稍后再试"), (int)Math.Ceiling(_lockMs / 1000.0));
                }
                return (401, Error("设备码或密码错误"), null);
            }
            _passwordFailures.Remove(deviceId);
            PruneTicketsLocked(now);
            string ticket = RandomHex(32);
            long expires = now + _ticketTtlMs;
            if (ExpireNextTicketOnce)
            {
                ExpireNextTicketOnce = false;
                expires = now - 1;
            }
            _tickets[Sha256Hex(ticket)] = new TicketRecord(deviceId, requesterId, now, expires);
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["ticket"] = ticket,
                ["expires_in"] = (int)Math.Floor(_ticketTtlMs / 1000.0),
                ["device_id"] = deviceId,
            }, null);
        }
    }

    public (int Status, Dictionary<string, object?> Body) VerifyTicket(
        string? ticket,
        string? deviceId,
        string? requesterDeviceId)
    {
        if (string.IsNullOrEmpty(ticket) || string.IsNullOrEmpty(deviceId))
        {
            return (400, Error("需要 ticket 和 device_id"));
        }
        long now = NowMs();
        lock (_gate)
        {
            string key = Sha256Hex(ticket);
            if (!_tickets.TryGetValue(key, out TicketRecord? rec))
            {
                return (200, Error("票据无效或已过期"));
            }
            if (now > rec.Expires)
            {
                _tickets.Remove(key);
                return (200, Error("票据无效或已过期"));
            }
            if (!string.Equals(deviceId, rec.DeviceId, StringComparison.Ordinal))
            {
                return (200, Error("票据与目标设备不匹配"));
            }
            string? requester = string.IsNullOrEmpty(requesterDeviceId) ? null : requesterDeviceId;
            if (!string.IsNullOrEmpty(rec.RequesterDeviceId) &&
                !string.Equals(rec.RequesterDeviceId, requester, StringComparison.Ordinal))
            {
                return (200, Error("票据与发起设备不匹配"));
            }
            _tickets.Remove(key);
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["device_id"] = rec.DeviceId,
                ["requester_device_id"] = rec.RequesterDeviceId ?? requester,
            });
        }
    }

    private bool CheckAuthorizeRateLocked(string source, long now, out int retryAfterSeconds)
    {
        long winStart = now - AuthorizeRateWindowMs;
        if (!_authorizeRate.TryGetValue(source, out List<long>? arr))
        {
            arr = new List<long>();
            _authorizeRate[source] = arr;
        }
        arr.RemoveAll(t => t <= winStart);
        if (arr.Count >= _authorizeRateMax)
        {
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((arr[0] + AuthorizeRateWindowMs - now) / 1000.0));
            return false;
        }
        arr.Add(now);
        retryAfterSeconds = 0;
        return true;
    }

    private int GetDeviceLockLocked(string deviceId, long now)
    {
        if (!_passwordFailures.TryGetValue(deviceId, out FailureRecord? fr))
        {
            return 0;
        }
        if (fr.LockedUntil > now)
        {
            return Math.Max(1, (int)Math.Ceiling((fr.LockedUntil - now) / 1000.0));
        }
        if (fr.LockedUntil > 0)
        {
            _passwordFailures.Remove(deviceId);
        }
        return 0;
    }

    private bool RecordPasswordFailureLocked(string deviceId, long now)
    {
        if (!_passwordFailures.TryGetValue(deviceId, out FailureRecord? fr))
        {
            fr = new FailureRecord();
            _passwordFailures[deviceId] = fr;
        }
        fr.Failures.RemoveAll(t => t <= now - _failureWindowMs);
        fr.Failures.Add(now);
        if (fr.Failures.Count >= _maxFailures)
        {
            fr.LockedUntil = now + _lockMs;
            return true;
        }
        return false;
    }

    private void PruneTicketsLocked(long now)
    {
        foreach (string key in _tickets.Where(kv => now > kv.Value.Expires).Select(kv => kv.Key).ToList())
        {
            _tickets.Remove(key);
        }
    }

    private void RevokeTicketsForDeviceLocked(string deviceId)
    {
        foreach (string key in _tickets.Where(kv => kv.Value.DeviceId == deviceId).Select(kv => kv.Key).ToList())
        {
            _tickets.Remove(key);
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static bool FixedTimeEquals(string a, string b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    private static string HashPassword(string password, string saltHex)
    {
        byte[] salt = Convert.FromHexString(saltHex);
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
        byte[] input = new byte[salt.Length + passwordBytes.Length];
        salt.CopyTo(input, 0);
        passwordBytes.CopyTo(input, salt.Length);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public bool ValidateToken(string? token, out string? user)
    {
        lock (_gate)
        {
            return ValidateTokenLocked(token, out user);
        }
    }

    private bool ValidateTokenLocked(string? token, out string? user)
    {
        user = null;
        return !string.IsNullOrEmpty(token) && _tokens.TryGetValue(token, out user);
    }

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static Dictionary<string, object?> Ok() => new() { ["ok"] = true };

    private static Dictionary<string, object?> Error(string error) => new() { ["ok"] = false, ["error"] = error };
}

internal sealed class MockAuthOptions
{
    public bool UseTls { get; init; }
    public bool FeatureE2e { get; init; } = true;
    public string E2eMinClientVersion { get; init; } = "0.3.0";
    public string? MinClientVersion { get; init; }
    public int IdentityRateLimitPerMinute { get; init; } = 60;
}

internal sealed class MockAuthServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly MockAuthState _state;
    private readonly MockAuthOptions _options;
    private readonly X509Certificate2? _tlsCertificate;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Dictionary<string, List<long>> _identityRate = new();

    public MockAuthServer(MockAuthState state, MockAuthOptions? options = null)
    {
        _state = state;
        _options = options ?? new MockAuthOptions();
        if (_options.UseTls)
        {
            _tlsCertificate = CreateSelfSignedCertificate();
            CertPinSha256 = Convert.ToHexString(SHA256.HashData(_tlsCertificate.RawData)).ToLowerInvariant();
        }
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }
    public string? CertPinSha256 { get; }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=P2PRemote Mock Auth", ecdsa, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        SslStream? sslStream = null;
        try
        {
            using (client)
            {
                Stream stream = client.GetStream();
                if (_tlsCertificate is not null)
                {
                    sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
                    await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _tlsCertificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, _cts.Token).ConfigureAwait(false);
                    stream = sslStream;
                }
                var headerBytes = new List<byte>(512);
                int matched = 0;
                byte[] one = new byte[1];
                while (matched < 4)
                {
                    int n = await stream.ReadAsync(one, _cts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return;
                    }
                    byte v = one[0];
                    headerBytes.Add(v);
                    if ((matched == 0 || matched == 2) && v == (byte)'\r')
                    {
                        matched++;
                    }
                    else if ((matched == 1 || matched == 3) && v == (byte)'\n')
                    {
                        matched++;
                    }
                    else
                    {
                        matched = v == (byte)'\r' ? 1 : 0;
                    }
                    if (headerBytes.Count > 64 * 1024)
                    {
                        return;
                    }
                }

                string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    return;
                }
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    return;
                }
                string method = requestLine[0];
                string rawTarget = requestLine[1];
                string path = rawTarget.Split('?')[0];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }
                int contentLength = headers.TryGetValue("Content-Length", out string? cl) && int.TryParse(cl, out int len) ? len : 0;
                if (contentLength > 64 * 1024)
                {
                    await WriteMockResponseAsync(stream, 413, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "请求体过大" }, null).ConfigureAwait(false);
                    return;
                }
                byte[] bodyBytes = new byte[contentLength];
                if (contentLength > 0)
                {
                    try
                    {
                        await stream.ReadExactlyAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
                    }
                    catch (EndOfStreamException)
                    {
                        return;
                    }
                }
                JsonElement? body = null;
                if (contentLength > 0)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(bodyBytes);
                        body = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return;
                    }
                }
                string? token = null;
                if (headers.TryGetValue("Authorization", out string? auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    token = auth["Bearer ".Length..].Trim();
                }

                string source = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
                string? clientVersion = headers.TryGetValue("X-P2P-Client-Version", out string? cv) ? cv : null;
                (int status, Dictionary<string, object?> response, int? retryAfter) = Route(method, path, rawTarget, token, body, source, clientVersion);
                await WriteMockResponseAsync(stream, status, response, retryAfter).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (sslStream is not null)
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteMockResponseAsync(Stream stream, int status, Dictionary<string, object?> response, int? retryAfter)
    {
        string json = JsonSerializer.Serialize(response);
        byte[] payload = Encoding.UTF8.GetBytes(json);
        string retryHeader = retryAfter is int ra ? $"Retry-After: {ra}\r\n" : string.Empty;
        string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "ERR")}\r\n" +
                      "Content-Type: application/json; charset=utf-8\r\n" +
                      retryHeader +
                      $"Content-Length: {payload.Length}\r\n" +
                      "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static int CompareVersion(string? version, string? min)
    {
        if (string.IsNullOrEmpty(min))
        {
            return 1;
        }
        if (string.IsNullOrEmpty(version))
        {
            return -1;
        }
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

    private static (int Status, Dictionary<string, object?> Body, int? RetryAfterSeconds) NoRetry(
        (int Status, Dictionary<string, object?> Body) result) => (result.Status, result.Body, null);

    private (int Status, Dictionary<string, object?> Body, int? RetryAfterSeconds) Route(
        string method,
        string path,
        string rawTarget,
        string? token,
        JsonElement? body,
        string source,
        string? clientVersion)
    {
        string? GetStr(string name) =>
            body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        // 版本硬性下限（排除 /api/meta 与内部接口/GET identity）
        bool isInternal = path is "/api/meta" or "/api/device/verify" or "/api/ticket/verify" ||
                          (method == "GET" && path == "/api/device/identity");
        if (!isInternal && !string.IsNullOrEmpty(_options.MinClientVersion) &&
            CompareVersion(clientVersion, _options.MinClientVersion) < 0)
        {
            return (426, new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["code"] = "CLIENT_VERSION_TOO_OLD",
                ["error"] = "客户端版本过低，请升级",
                ["min_client_version"] = _options.MinClientVersion,
            }, null);
        }

        if (method == "GET" && path == "/api/meta")
        {
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["protocol"] = 2,
                ["min_client_version"] = _options.MinClientVersion,
                ["e2e_min_client_version"] = _options.E2eMinClientVersion,
                ["features"] = new Dictionary<string, object?>
                {
                    ["e2e"] = _options.FeatureE2e,
                    ["device_identity"] = true,
                    ["ticket"] = true,
                    ["password"] = true,
                },
                ["auth_tls"] = new Dictionary<string, object?>
                {
                    ["https"] = _options.UseTls,
                    ["cert_sha256"] = CertPinSha256,
                },
            }, null);
        }
        if (method == "POST" && path == "/api/device/identity")
        {
            lock (_identityRate)
            {
                long now = NowMs();
                if (!_identityRate.TryGetValue(source, out List<long>? list))
                {
                    list = new List<long>();
                    _identityRate[source] = list;
                }
                list.RemoveAll(t => now - t >= 60_000);
                if (list.Count >= _options.IdentityRateLimitPerMinute)
                {
                    return (429, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "请求过于频繁，请稍后再试" }, 60);
                }
                list.Add(now);
            }
            if (CompareVersion(clientVersion, _options.E2eMinClientVersion) < 0)
            {
                return (426, new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["code"] = "E2E_CLIENT_VERSION_REQUIRED",
                    ["error"] = "当前客户端版本不支持端到端认证，请升级",
                    ["e2e_min_client_version"] = _options.E2eMinClientVersion,
                }, null);
            }
            var result = _state.SetIdentity(GetStr("device_id"), GetStr("device_secret"), GetStr("identity_pub"), GetStr("alg"));
            if (result.Status == 200)
            {
                // 返回体按契约不含 changed 内部字段
                result.Body.Remove("changed");
            }
            return (result.Status, result.Body, null);
        }
        if (method == "GET" && path == "/api/device/identity")
        {
            string? deviceId = null;
            int q = rawTarget.IndexOf('?');
            if (q >= 0)
            {
                foreach (string pair in rawTarget[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0 && pair[..eq] == "device_id")
                    {
                        deviceId = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    }
                }
            }
            if (string.IsNullOrEmpty(deviceId) || deviceId.Length != 9 || !deviceId.All(char.IsDigit))
            {
                return (400, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "需要 9 位 device_id" }, null);
            }
            var (exists, pub) = _state.GetIdentity(deviceId);
            if (!exists)
            {
                return (200, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "设备不存在" }, null);
            }
            return (200, new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["device_id"] = deviceId,
                ["identity_pub"] = pub,
            }, null);
        }

        if (method == "POST" && path == "/api/register")
        {
            return NoRetry(_state.Register(GetStr("username"), GetStr("password")));
        }
        if (method == "POST" && path == "/api/login")
        {
            return NoRetry(_state.Login(GetStr("username"), GetStr("password")));
        }
        if (method == "POST" && path == "/api/device")
        {
            return NoRetry(_state.CreateDevice(token));
        }
        if (method == "GET" && path == "/api/device")
        {
            return NoRetry(_state.ListDevices(token));
        }
        if (method == "POST" && path == "/api/device/verify")
        {
            string? deviceId = GetStr("device_id");
            string? secret = GetStr("device_secret");
            if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(secret))
            {
                return (400, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "需要 device_id 和 device_secret" }, null);
            }
            if (_state.VerifyDevice(deviceId, secret, out string? owner))
            {
                return (200, new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["owner"] = owner,
                    ["identity_pub"] = _state.GetIdentityPub(deviceId),
                }, null);
            }
            return (200, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "设备不存在" }, null);
        }
        if (method == "POST" && path == "/api/device/password")
        {
            return _state.SetDevicePassword(GetStr("device_id"), GetStr("device_secret"), GetStr("password"));
        }
        if (method == "POST" && path == "/api/device/authorize")
        {
            return _state.Authorize(GetStr("device_id"), GetStr("password"), GetStr("requester_device_id"), source);
        }
        if (method == "POST" && path == "/api/ticket/verify")
        {
            return NoRetry(_state.VerifyTicket(GetStr("ticket"), GetStr("device_id"), GetStr("requester_device_id")));
        }
        if (method == "POST" && path == "/api/verify")
        {
            if (!_state.ValidateToken(token, out string? user))
            {
                return (401, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "token 无效或过期" }, null);
            }
            return (200, new Dictionary<string, object?> { ["ok"] = true, ["user"] = user }, null);
        }
        return (404, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "未知接口" }, null);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}

internal enum MockPunchOfferMode
{
    Normal,
    Legacy,
    TamperPeerIdentity,
    Expired,
    UnknownKeyId,
    BadSignature,
    BadRelayHost,
    FarFutureExpiry,
    SigningUnavailable,
    VersionTooOld,
}

internal sealed class MockPunchOptions
{
    public string SigningKeyId { get; init; } = "test-k1";
    public byte[]? SigningSeed { get; init; }
}

internal sealed class MockPunchServer : IAsyncDisposable
{
    private sealed record DeviceRecord(IPEndPoint EndPoint, long LastSeen, string? ClientVersion, string[] Caps);

    private readonly Socket _socket;
    private readonly MockAuthState _auth;
    private readonly HttpClient _http;
    private bool _directFail;
    private readonly bool _asymmetricProbe;
    private readonly DeviceIdentity _signingIdentity;
    private readonly string _signingKeyId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Dictionary<string, DeviceRecord> _devices = new();

    /// <summary>测试中可切换强制中继（true 时 Punch 下发不可达直连地址，迫使回退中继）。</summary>
    public bool DirectFail { get => _directFail; set => _directFail = value; }

    public MockPunchServer(MockAuthState auth, int authPort, IPEndPoint relayEndPoint, bool directFail, bool asymmetricProbe, MockPunchOptions? options = null)
    {
        _auth = auth;
        _directFail = directFail;
        _asymmetricProbe = asymmetricProbe;
        options ??= new MockPunchOptions();
        _signingKeyId = options.SigningKeyId;
        _signingIdentity = options.SigningSeed is { Length: 32 } seed ? DeviceIdentity.FromSeed(seed) : DeviceIdentity.Create();
        RelayEndPoint = relayEndPoint;
        _http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{authPort}/"),
            Timeout = TimeSpan.FromSeconds(3),
        };
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(LoopAsync);
    }

    public IPEndPoint EndPoint { get; }
    public IPEndPoint RelayEndPoint { get; }
    public DeviceIdentity SigningIdentity => _signingIdentity;
    public string SigningPublicKeyBase64Url => _signingIdentity.PublicKeyBase64Url;
    public string SigningKeyId => _signingKeyId;

    /// <summary>测试注入：切换下一次 connect 下发的 offer 行为（正常/篡改/过期/未知 key/签名不可用/e2e:false 等）。</summary>
    public MockPunchOfferMode OfferMode { get; set; } = MockPunchOfferMode.Normal;
    public bool RejectRegisterVersion { get; set; }
    public string? FixedSession { get; set; }

    private async Task LoopAsync()
    {
        byte[] buffer = new byte[4096];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
                var span = buffer.AsSpan(0, result.ReceivedBytes);
                var source = (IPEndPoint)result.RemoteEndPoint;
                await HandleMessageAsync(span.ToArray(), source).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
            }
        }
    }

    private static int CompareVersion(string? version, string min)
    {
        if (string.IsNullOrEmpty(version))
        {
            return -1;
        }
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

    private static string[] ParseCaps(JsonElement root)
    {
        if (root.TryGetProperty("caps", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in capsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? v = item.GetString();
                    if (!string.IsNullOrEmpty(v) && v.Length <= 32)
                    {
                        list.Add(v);
                    }
                }
            }
            return list.ToArray();
        }
        return Array.Empty<string>();
    }

    private async Task HandleMessageAsync(byte[] data, IPEndPoint source)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            string? type = GetString(root, "type");
            if (type == "heartbeat")
            {
                string deviceId = GetString(root, "device_id") ?? string.Empty;
                if (!_devices.TryGetValue(deviceId, out var record))
                {
                    SendJson(new Dictionary<string, object?>
                    {
                        ["type"] = "heartbeat_ack",
                        ["online_devices"] = 0,
                        ["need_register"] = true,
                    }, source);
                    return;
                }
                _devices[deviceId] = record with { EndPoint = source, LastSeen = Environment.TickCount64 };
                SendJson(new Dictionary<string, object?>
                {
                    ["type"] = "heartbeat_ack",
                    ["online_devices"] = _devices.Count,
                }, source);
                return;
            }
            if (type == "register")
            {
                string deviceId = GetString(root, "device_id") ?? string.Empty;
                string secret = GetString(root, "device_secret") ?? string.Empty;
                if (deviceId.Length == 0 || secret.Length == 0)
                {
                    SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "缺少 device_id/device_secret" }, source);
                    return;
                }
                if (RejectRegisterVersion)
                {
                    SendJson(new Dictionary<string, object?>
                    {
                        ["type"] = "error",
                        ["code"] = "CLIENT_VERSION_TOO_OLD",
                        ["error"] = "客户端版本过低，请升级",
                        ["min_client_version"] = "0.3.0",
                    }, source);
                    return;
                }
                if (!_auth.VerifyDevice(deviceId, secret, out _))
                {
                    SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "设备凭证校验失败" }, source);
                    return;
                }
                string? clientVersion = GetString(root, "client_version");
                string[] caps = ParseCaps(root);
                _devices[deviceId] = new DeviceRecord(source, Environment.TickCount64, clientVersion, caps);
                SendJson(new Dictionary<string, object?>
                {
                    ["type"] = "registered",
                    ["your_ip"] = source.Address.ToString(),
                    ["your_port"] = source.Port,
                    ["server_protocol"] = 2,
                    ["e2e_available"] = true,
                    ["e2e_min_client_version"] = "0.3.0",
                }, source);
                return;
            }
            if (type == "connect")
            {
                string srcId = GetString(root, "device_id") ?? string.Empty;
                string dstId = GetString(root, "dst_id") ?? string.Empty;
                if (!_devices.TryGetValue(srcId, out var src) || Environment.TickCount64 - src.LastSeen > 30_000)
                {
                    SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "本机未注册或已离线，请先 register" }, source);
                    return;
                }
                if (!_devices.TryGetValue(dstId, out var dst) || Environment.TickCount64 - dst.LastSeen > 30_000)
                {
                    SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "目标设备不在线" }, source);
                    return;
                }
                src = src with { EndPoint = source, LastSeen = Environment.TickCount64 };
                _devices[srcId] = src;
                bool sameOwner = _auth.GetDeviceOwner(srcId) is { } srcOwner && srcOwner == _auth.GetDeviceOwner(dstId);
                if (!sameOwner)
                {
                    string ticket = GetString(root, "ticket")?.Trim() ?? string.Empty;
                    if (ticket.Length == 0)
                    {
                        SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "跨账号连接需要设备密码授权票据" }, source);
                        return;
                    }
                    var (ticketOk, authUnavailable) = await VerifyTicketAsync(ticket, dstId, srcId).ConfigureAwait(false);
                    if (!ticketOk)
                    {
                        SendJson(new Dictionary<string, object?>
                        {
                            ["type"] = "error",
                            ["error"] = authUnavailable ? "授权服务暂不可用" : "连接授权无效或已过期",
                        }, source);
                        return;
                    }
                }
                string session = FixedSession ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                IPEndPoint initiatorPeer = _directFail || _asymmetricProbe ? new IPEndPoint(IPAddress.Loopback, 1) : dst.EndPoint;
                IPEndPoint receiverPeer = _directFail ? new IPEndPoint(IPAddress.Loopback, 1) : source;

                MockPunchOfferMode mode = OfferMode;
                if (mode == MockPunchOfferMode.VersionTooOld)
                {
                    SendJson(new Dictionary<string, object?>
                    {
                        ["type"] = "error",
                        ["code"] = "CLIENT_VERSION_TOO_OLD",
                        ["error"] = "客户端版本过低，请升级",
                        ["min_client_version"] = "0.3.0",
                    }, source);
                    return;
                }
                if (mode == MockPunchOfferMode.SigningUnavailable)
                {
                    SendJson(new Dictionary<string, object?>
                    {
                        ["type"] = "error",
                        ["code"] = "E2E_SIGNING_UNAVAILABLE",
                        ["error"] = "端到端认证服务暂不可用",
                    }, source);
                    return;
                }

                string? srcIdentity = _auth.GetIdentityPub(srcId);
                string? dstIdentity = _auth.GetIdentityPub(dstId);
                bool e2e = mode != MockPunchOfferMode.Legacy &&
                           srcIdentity is not null && dstIdentity is not null &&
                           src.Caps.Contains("e2e", StringComparer.Ordinal) && dst.Caps.Contains("e2e", StringComparer.Ordinal) &&
                           CompareVersion(src.ClientVersion, "0.3.0") >= 0 && CompareVersion(dst.ClientVersion, "0.3.0") >= 0;

                string relayHostSent = mode == MockPunchOfferMode.BadRelayHost ? "evil-relay.example" : RelayEndPoint.Address.ToString();
                Dictionary<string, object?> punch = new()
                {
                    ["type"] = "punch",
                    ["session"] = session,
                    ["same_owner"] = sameOwner,
                    ["peer_ip"] = initiatorPeer.Address.ToString(),
                    ["peer_port"] = initiatorPeer.Port,
                    ["relay_host"] = relayHostSent,
                    ["relay_port"] = RelayEndPoint.Port,
                    ["initiator"] = true,
                };
                Dictionary<string, object?> incoming = new()
                {
                    ["type"] = "incoming",
                    ["session"] = session,
                    ["same_owner"] = sameOwner,
                    ["peer_ip"] = receiverPeer.Address.ToString(),
                    ["peer_port"] = receiverPeer.Port,
                    ["relay_host"] = relayHostSent,
                    ["relay_port"] = RelayEndPoint.Port,
                    ["initiator"] = false,
                };
                if (!e2e)
                {
                    punch["e2e"] = false;
                    incoming["e2e"] = false;
                }
                else
                {
                    long expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 120_000;
                    if (mode == MockPunchOfferMode.Expired)
                    {
                        expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 10 * 60 * 1000;
                    }
                    else if (mode == MockPunchOfferMode.FarFutureExpiry)
                    {
                        expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600_000;
                    }
                    string sigKeyId = mode == MockPunchOfferMode.UnknownKeyId ? "unknown-k9" : _signingKeyId;
                    SignAndAppendOffer(punch, "punch", session, srcId, dstId, srcIdentity!, dstIdentity!, sameOwner, dstId, dstIdentity!, initiatorPeer, expires, sigKeyId, mode, relayHostSent);
                    SignAndAppendOffer(incoming, "incoming", session, srcId, dstId, srcIdentity!, dstIdentity!, sameOwner, srcId, srcIdentity!, receiverPeer, expires, sigKeyId, mode, relayHostSent);
                }
                SendJson(punch, source);
                SendJson(incoming, dst.EndPoint);
                return;
            }
        }
    }

    private void SignAndAppendOffer(
        Dictionary<string, object?> message,
        string messageType,
        string session,
        string initiatorDeviceId,
        string responderDeviceId,
        string initiatorIdentity,
        string responderIdentity,
        bool sameOwner,
        string peerDeviceId,
        string peerIdentity,
        IPEndPoint peer,
        long expires,
        string sigKeyId,
        MockPunchOfferMode mode,
        string relayHostSent)
    {
        string peerIp = peer.Address.ToString();
        int peerPort = peer.Port;
        var fields = new PunchIdentityFields(
            messageType,
            session,
            initiatorDeviceId,
            responderDeviceId,
            initiatorIdentity,
            responderIdentity,
            sameOwner,
            peerDeviceId,
            peerIdentity,
            peerIp,
            peerPort,
            relayHostSent,
            RelayEndPoint.Port,
            messageType == "punch",
            E2e: true,
            expires,
            PunchIdentityVerifier.SigAlgEd25519,
            sigKeyId,
            string.Empty);
        string canonical = PunchIdentityVerifier.BuildCanonicalString(fields);
        string signature = _signingIdentity.SignBase64Url(Encoding.UTF8.GetBytes(canonical));
        if (mode == MockPunchOfferMode.BadSignature)
        {
            byte[] sigBytes = Base64Url.Decode(signature);
            sigBytes[0] ^= 0x01;
            signature = Base64Url.Encode(sigBytes);
        }
        string sentPeerIdentity = peerIdentity;
        if (mode == MockPunchOfferMode.TamperPeerIdentity)
        {
            // 签名后篡改 peer_identity（有效公钥但签名不匹配）
            sentPeerIdentity = DeviceIdentity.Create().PublicKeyBase64Url;
        }
        message["e2e"] = true;
        message["peer_device_id"] = peerDeviceId;
        message["peer_identity"] = sentPeerIdentity;
        message["expires"] = expires;
        message["sig_alg"] = PunchIdentityVerifier.SigAlgEd25519;
        message["sig_key_id"] = sigKeyId;
        message["server_sig"] = signature;
    }

    private async Task<(bool Ok, bool AuthUnavailable)> VerifyTicketAsync(string ticket, string targetDeviceId, string requesterDeviceId)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            string json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["ticket"] = ticket,
                ["device_id"] = targetDeviceId,
                ["requester_device_id"] = requesterDeviceId,
            });
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("api/ticket/verify", content, timeoutCts.Token).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            bool ok = doc.RootElement.ValueKind == JsonValueKind.Object &&
                      doc.RootElement.TryGetProperty("ok", out var okEl) &&
                      okEl.ValueKind == JsonValueKind.True;
            return (ok, false);
        }
        catch (OperationCanceledException)
        {
            return (false, true);
        }
        catch (HttpRequestException)
        {
            return (false, true);
        }
        catch (JsonException)
        {
            return (false, true);
        }
    }

    private void SendJson(Dictionary<string, object?> obj, IPEndPoint to)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
        _socket.SendTo(bytes, SocketFlags.None, to);
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _http.Dispose();
        _socket.Dispose();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}

internal sealed class MockRelayServer : IAsyncDisposable
{
    private sealed class SessionState
    {
        public IPEndPoint? A;
        public IPEndPoint? B;
    }

    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Dictionary<string, SessionState> _sessions = new();
    private long _forwarded;

    public MockRelayServer()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(LoopAsync);
    }

    public IPEndPoint EndPoint { get; }
    public long ForwardedPackets => Interlocked.Read(ref _forwarded);

    private async Task LoopAsync()
    {
        byte[] buffer = new byte[4096];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
                var span = buffer.AsSpan(0, result.ReceivedBytes);
                if (span.Length == 0)
                {
                    continue;
                }
                var source = (IPEndPoint)result.RemoteEndPoint;
                if (span[0] == 1)
                {
                    HandleRegister(span[1..], source);
                }
                else if (span[0] == 2)
                {
                    HandleData(span, source);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
            }
        }
    }

    private void HandleRegister(ReadOnlySpan<byte> jsonSpan, IPEndPoint source)
    {
        string? session;
        try
        {
            using var doc = JsonDocument.Parse(jsonSpan.ToArray());
            session = doc.RootElement.TryGetProperty("session", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch (JsonException)
        {
            return;
        }
        if (string.IsNullOrEmpty(session))
        {
            return;
        }
        if (!_sessions.TryGetValue(session, out var state))
        {
            state = new SessionState();
            _sessions[session] = state;
        }
        bool initiator;
        if (state.A is not null && state.A.Equals(source))
        {
            initiator = true;
        }
        else if (state.B is not null && state.B.Equals(source))
        {
            initiator = false;
        }
        else if (state.A is null)
        {
            state.A = source;
            initiator = true;
        }
        else if (state.B is null)
        {
            state.B = source;
            initiator = false;
        }
        else
        {
            state.B = source;
            initiator = false;
        }
        int ready = (state.A is null ? 0 : 1) + (state.B is null ? 0 : 1);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["ready"] = ready,
            ["initiator"] = initiator,
        });
        byte[] reply = new byte[1 + json.Length];
        reply[0] = 3;
        json.CopyTo(reply, 1);
        _socket.SendTo(reply, SocketFlags.None, source);
    }

    private void HandleData(ReadOnlySpan<byte> span, IPEndPoint source)
    {
        if (span.Length < 3)
        {
            return;
        }
        int sLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(1, 2));
        if (span.Length < 3 + sLen)
        {
            return;
        }
        string session = Encoding.UTF8.GetString(span.Slice(3, sLen));
        if (!_sessions.TryGetValue(session, out var state) || state.A is null || state.B is null)
        {
            return;
        }
        IPEndPoint? target = null;
        if (state.A.Equals(source))
        {
            target = state.B;
        }
        else if (state.B.Equals(source))
        {
            target = state.A;
        }
        if (target is null)
        {
            return;
        }
        byte[] payload = span[(3 + sLen)..].ToArray();
        _socket.SendTo(payload, SocketFlags.None, target);
        Interlocked.Increment(ref _forwarded);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket.Dispose();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
