using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PRemote.ProtocolIT;

/// <summary>
/// 与线上服务端源码（C:\p2p-relay\auth-server.js / relay-server.js、C:\p2p-punch\punch-server.js）
/// 行为一致的本地协议桩，仅用于 Linux 本地双进程协议联调。
/// </summary>
internal sealed class MockAuthState
{
    private sealed record Device(string DeviceId, string Secret, string Owner, long Created);

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _users = new();
    private readonly Dictionary<string, string> _tokens = new();
    private readonly Dictionary<string, Device> _devices = new();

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
            _devices[deviceId] = new Device(deviceId, secret, user!, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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
            if (_devices.TryGetValue(deviceId, out Device? d) && CryptographicOperations.FixedTimeEquals(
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
            return _devices.TryGetValue(deviceId, out Device? d) ? d.Owner : null;
        }
    }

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

internal sealed class MockAuthServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly MockAuthState _state;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public MockAuthServer(MockAuthState state)
    {
        _state = state;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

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
        try
        {
            using (client)
            {
                var stream = client.GetStream();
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
                string path = requestLine[1].Split('?')[0];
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

                (int status, Dictionary<string, object?> response) = Route(method, path, token, body);
                string json = JsonSerializer.Serialize(response);
                byte[] payload = Encoding.UTF8.GetBytes(json);
                string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "ERR")}\r\n" +
                              "Content-Type: application/json; charset=utf-8\r\n" +
                              $"Content-Length: {payload.Length}\r\n" +
                              "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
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
    }

    private (int Status, Dictionary<string, object?> Body) Route(string method, string path, string? token, JsonElement? body)
    {
        string? GetStr(string name) =>
            body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        if (method == "POST" && path == "/api/register")
        {
            return _state.Register(GetStr("username"), GetStr("password"));
        }
        if (method == "POST" && path == "/api/login")
        {
            return _state.Login(GetStr("username"), GetStr("password"));
        }
        if (method == "POST" && path == "/api/device")
        {
            return _state.CreateDevice(token);
        }
        if (method == "GET" && path == "/api/device")
        {
            return _state.ListDevices(token);
        }
        if (method == "POST" && path == "/api/device/verify")
        {
            string? deviceId = GetStr("device_id");
            string? secret = GetStr("device_secret");
            if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(secret))
            {
                return (400, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "需要 device_id 和 device_secret" });
            }
            if (_state.VerifyDevice(deviceId, secret, out string? owner))
            {
                return (200, new Dictionary<string, object?> { ["ok"] = true, ["owner"] = owner });
            }
            return (200, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "设备不存在" });
        }
        if (method == "POST" && path == "/api/verify")
        {
            if (!_state.ValidateToken(token, out string? user))
            {
                return (401, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "token 无效或过期" });
            }
            return (200, new Dictionary<string, object?> { ["ok"] = true, ["user"] = user });
        }
        return (404, new Dictionary<string, object?> { ["ok"] = false, ["error"] = "未知接口" });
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

internal sealed class MockPunchServer : IAsyncDisposable
{
    private sealed record DeviceRecord(IPEndPoint EndPoint, long LastSeen);

    private readonly Socket _socket;
    private readonly MockAuthState _auth;
    private readonly bool _directFail;
    private readonly bool _asymmetricProbe;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Dictionary<string, DeviceRecord> _devices = new();

    public MockPunchServer(MockAuthState auth, IPEndPoint relayEndPoint, bool directFail, bool asymmetricProbe)
    {
        _auth = auth;
        _directFail = directFail;
        _asymmetricProbe = asymmetricProbe;
        RelayEndPoint = relayEndPoint;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(LoopAsync);
    }

    public IPEndPoint EndPoint { get; }
    public IPEndPoint RelayEndPoint { get; }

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
                HandleMessage(span.ToArray(), source);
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

    private void HandleMessage(byte[] data, IPEndPoint source)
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
                if (!_auth.VerifyDevice(deviceId, secret, out _))
                {
                    SendJson(new Dictionary<string, object?> { ["type"] = "error", ["error"] = "设备凭证校验失败" }, source);
                    return;
                }
                _devices[deviceId] = new DeviceRecord(source, Environment.TickCount64);
                SendJson(new Dictionary<string, object?>
                {
                    ["type"] = "registered",
                    ["your_ip"] = source.Address.ToString(),
                    ["your_port"] = source.Port,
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
                string session = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                bool sameOwner = _auth.GetDeviceOwner(srcId) is { } srcOwner && srcOwner == _auth.GetDeviceOwner(dstId);
                IPEndPoint initiatorPeer = _directFail || _asymmetricProbe ? new IPEndPoint(IPAddress.Loopback, 1) : dst.EndPoint;
                IPEndPoint receiverPeer = _directFail ? new IPEndPoint(IPAddress.Loopback, 1) : source;
                SendJson(new Dictionary<string, object?>
                {
                    ["type"] = "punch",
                    ["session"] = session,
                    ["same_owner"] = sameOwner,
                    ["peer_ip"] = initiatorPeer.Address.ToString(),
                    ["peer_port"] = initiatorPeer.Port,
                    ["relay_host"] = RelayEndPoint.Address.ToString(),
                    ["relay_port"] = RelayEndPoint.Port,
                    ["initiator"] = true,
                }, source);
                SendJson(new Dictionary<string, object?>
                {
                    ["type"] = "incoming",
                    ["session"] = session,
                    ["same_owner"] = sameOwner,
                    ["peer_ip"] = receiverPeer.Address.ToString(),
                    ["peer_port"] = receiverPeer.Port,
                    ["relay_host"] = RelayEndPoint.Address.ToString(),
                    ["relay_port"] = RelayEndPoint.Port,
                    ["initiator"] = false,
                }, dst.EndPoint);
                return;
            }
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
