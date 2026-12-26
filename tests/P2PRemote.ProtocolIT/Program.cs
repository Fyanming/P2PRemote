using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;

namespace P2PRemote.ProtocolIT;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        var options = CliOptions.Parse(args.Skip(1));
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "mock-server" => await RunMockServerAsync(options),
                "auth" => await RunAuthAsync(options),
                "punch-check" => await RunPunchCheckAsync(options),
                "host" => await RunPeerAsync(options, initiator: false),
                "guest" => await RunPeerAsync(options, initiator: true),
                _ => throw new ArgumentException($"未知命令: {args[0]}"),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            P2PRemote 协议联调工具（Auth / Punch / Relay）

            用法:
              ProtocolIT mock-server [--direct-fail] [--asymmetric-probe]
                  本地启动与线上一致的 Auth/Punch/Relay 协议桩，打印 MOCK_READY {json} 后常驻。
                  --direct-fail 双方探测地址均不可达；--asymmetric-probe 仅发起方探测不可达（模拟单向可达）。

              ProtocolIT auth --auth host:port
                  对认证服务执行 register / login / 申请设备 / 设备列表全流程校验。

              ProtocolIT punch-check --punch host:port --relay host:port --device-id ID --device-secret SECRET
                  校验打洞注册（含错误凭证）、心跳 heartbeat_ack、目标离线错误处理。

              ProtocolIT host --punch host:port --relay host:port --device-id ID --device-secret SECRET [--relay-only] [--timeout 40]
                  被控方：注册打洞 → 等待 incoming → 打洞探测失败回退中继（或 --relay-only）→ ARQ 收发校验。

              ProtocolIT guest --punch host:port --relay host:port --device-id ID --device-secret SECRET --target TARGET [--relay-only] [--timeout 40]
                  发起方：注册打洞 → connect → punch → 打洞探测/中继回退 → ARQ 收发校验。
            """);
    }

    private static async Task<int> RunMockServerAsync(CliOptions o)
    {
        bool directFail = o.Has("direct-fail");
        bool asymmetricProbe = o.Has("asymmetric-probe");
        var authState = new MockAuthState();
        await using var relay = new MockRelayServer();
        await using var auth = new MockAuthServer(authState);
        await using var punch = new MockPunchServer(authState, relay.EndPoint, directFail, asymmetricProbe);
        string ready = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["auth"] = $"127.0.0.1:{auth.Port}",
            ["punch"] = punch.EndPoint.ToString(),
            ["relay"] = relay.EndPoint.ToString(),
            ["direct_fail"] = directFail,
            ["asymmetric_probe"] = asymmetricProbe,
        });
        Console.WriteLine("MOCK_READY " + ready);
        Console.Out.Flush();
        try
        {
            await Task.Delay(Timeout.Infinite);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }

    private static async Task<int> RunAuthAsync(CliOptions o)
    {
        var authEndPoint = ParseEndPoint(o.Require("auth"));
        var endpoints = new ServerEndpoints { AuthHost = authEndPoint.Address.ToString(), AuthPort = authEndPoint.Port };
        var checks = new List<(string Name, bool Ok, string? Detail)>();

        await using var auth = new AuthClient(endpoints);
        string username = "it_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        const string password = "test123456";

        var register = await auth.RegisterAsync(username, password);
        checks.Add(("register", register.Ok, register.Error));
        if (!register.Ok)
        {
            return PrintAuthResult(checks);
        }

        var duplicate = await auth.RegisterAsync(username, password);
        checks.Add(("register-duplicate-rejected", !duplicate.Ok && !string.IsNullOrEmpty(duplicate.Error), duplicate.Error));

        var wrongLogin = await auth.LoginAsync(username, "wrong-password");
        checks.Add(("login-wrong-password-rejected", !wrongLogin.Ok && !string.IsNullOrEmpty(wrongLogin.Error), wrongLogin.Error));

        var login = await auth.LoginAsync(username, password);
        bool tokenShape = !string.IsNullOrEmpty(login.Token) && login.Token.Length >= 32 && login.Token.All(Uri.IsHexDigit);
        checks.Add(("login-token", login.Ok && tokenShape, login.Error));
        if (!login.Ok || login.Token is null)
        {
            return PrintAuthResult(checks);
        }
        checks.Add(("login-initial-devices-empty", login.Devices.Count == 0, $"devices={login.Devices.Count}"));

        var badToken = await auth.CreateDeviceAsync("invalid-token");
        checks.Add(("create-device-invalid-token-rejected", !badToken.Ok && !string.IsNullOrEmpty(badToken.Error), badToken.Error));

        var device1 = await auth.CreateDeviceAsync(login.Token);
        bool dev1Shape = device1.Ok && device1.DeviceId is { Length: 9 } && device1.DeviceId.All(char.IsDigit) &&
                         device1.DeviceSecret is { Length: 48 } && device1.DeviceSecret.All(Uri.IsHexDigit);
        checks.Add(("create-device-1", dev1Shape, device1.Error));
        var device2 = await auth.CreateDeviceAsync(login.Token);
        bool dev2Shape = device2.Ok && device2.DeviceId is { Length: 9 } && device2.DeviceId.All(char.IsDigit) &&
                         device2.DeviceSecret is { Length: 48 } && device2.DeviceSecret.All(Uri.IsHexDigit) &&
                         device2.DeviceId != device1.DeviceId;
        checks.Add(("create-device-2-distinct", dev2Shape, device2.Error));
        if (!dev1Shape || !dev2Shape)
        {
            return PrintAuthResult(checks);
        }

        var devices = await auth.GetDevicesAsync(login.Token);
        bool listOk = devices.Count == 2 &&
                      devices.Any(d => d.DeviceId == device1.DeviceId && d.Created > 0) &&
                      devices.Any(d => d.DeviceId == device2.DeviceId && d.Created > 0);
        checks.Add(("list-devices", listOk, $"count={devices.Count}"));

        var login2 = await auth.LoginAsync(username, password);
        bool loginDevicesOk = login2.Ok && login2.Devices.Count == 2 &&
                              login2.Devices.Any(d => d.DeviceId == device1.DeviceId);
        checks.Add(("login-returns-devices", loginDevicesOk, login2.Error ?? $"count={login2.Devices.Count}"));

        Console.WriteLine($"AUTH_USER {username} DEVICES {device1.DeviceId} {device2.DeviceId}");
        return PrintAuthResult(checks);
    }

    private static int PrintAuthResult(List<(string Name, bool Ok, string? Detail)> checks)
    {
        foreach (var (name, ok, detail) in checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(ok ? "" : $" ({detail})")}");
        }
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine(pass ? "AUTH_RESULT PASS" : "AUTH_RESULT FAIL");
        return pass ? 0 : 1;
    }

    private static async Task<int> RunPunchCheckAsync(CliOptions o)
    {
        var endpoints = BuildEndpoints(o);
        string deviceId = o.Require("device-id");
        string deviceSecret = o.Require("device-secret");
        var checks = new List<(string Name, bool Ok, string? Detail)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1) 错误凭证注册应被服务端拒绝
        await using (var badLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)))
        {
            var bad = new PunchClient(badLink, endpoints, "000000000", "00");
            try
            {
                await bad.RegisterAsync(cts.Token);
                checks.Add(("register-invalid-credentials-rejected", false, "未收到 error"));
            }
            catch (InvalidOperationException ex)
            {
                checks.Add(("register-invalid-credentials-rejected", ex.Message.Contains("凭证"), ex.Message));
            }
            finally
            {
                await bad.DisposeAsync();
            }
        }

        // 2) 正确凭证注册 + 离线目标错误 + 心跳
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0));
        var punch = new PunchClient(link, endpoints, deviceId, deviceSecret);
        try
        {
            var registration = await punch.RegisterAsync(cts.Token);
            Console.WriteLine($"PUNCH_REGISTERED observed={registration.Observed} local={link.LocalEndPoint}");
            checks.Add(("register-observed-endpoint", registration.Observed.Port > 0, registration.Observed.ToString()));

            try
            {
                await punch.RequestPunchAsync("000000000", TimeSpan.FromSeconds(3), cts.Token);
                checks.Add(("connect-offline-target-rejected", false, "未收到 error"));
            }
            catch (InvalidOperationException ex)
            {
                checks.Add(("connect-offline-target-rejected", ex.Message.Contains("目标设备不在线"), ex.Message));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(11_500), cts.Token);
            int online = punch.OnlineDevices;
            checks.Add(("heartbeat-ack-received", online >= 1, $"online_devices={online}"));
        }
        catch (Exception ex)
        {
            checks.Add(("punch-flow", false, $"{ex.GetType().Name}: {ex.Message}"));
        }
        finally
        {
            await punch.DisposeAsync();
        }

        foreach (var (name, ok, detail) in checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : $" ({detail})")}");
        }
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine(pass ? "PUNCH_CHECK_RESULT PASS" : "PUNCH_CHECK_RESULT FAIL");
        return pass ? 0 : 1;
    }

    private static async Task<int> RunPeerAsync(CliOptions o, bool initiator)
    {
        string role = initiator ? "GUEST" : "HOST";
        var endpoints = BuildEndpoints(o);
        string deviceId = o.Require("device-id");
        string deviceSecret = o.Require("device-secret");
        string? target = initiator ? o.Require("target") : null;
        bool relayOnly = o.Has("relay-only");
        int timeoutSeconds = o.GetInt("timeout", 45);
        string path = relayOnly ? "relay" : "unknown";

        var log = new Action<string>(msg =>
        {
            if (msg.Contains("打洞成功"))
            {
                path = "direct";
            }
            else if (msg.Contains("中继"))
            {
                path = "relay";
            }
            Console.WriteLine("LOG " + msg);
            Console.Out.Flush();
            if (msg.Contains("打洞注册成功"))
            {
                Console.WriteLine($"{role}_READY");
                Console.Out.Flush();
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        ArqConnection? connection = null;
        try
        {
            if (relayOnly)
            {
                connection = await ConnectRelayOnlyAsync(initiator, endpoints, deviceId, deviceSecret, target, log, cts.Token);
            }
            else
            {
                var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log);
                connection = initiator
                    ? await negotiator.ConnectAsync(deviceId, deviceSecret, target!, cts.Token)
                    : await negotiator.AcceptAsync(deviceId, deviceSecret, cts.Token);
            }
            Console.WriteLine($"{role}_CONNECTED path={path}");
            Console.Out.Flush();

            var control = connection.GetChannel(MuxChannelIds.Control);
            if (!initiator)
            {
                await ExchangeAsHostAsync(control, cts.Token);
            }
            else
            {
                await ExchangeAsGuestAsync(control, cts.Token);
            }

            Console.WriteLine($"{role}_RESULT PASS path={path}");
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{role}_RESULT FAIL path={path} {ex.GetType().Name}: {ex.Message}");
            Console.Out.Flush();
            return 1;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private static async Task<ArqConnection> ConnectRelayOnlyAsync(
        bool initiator,
        ServerEndpoints endpoints,
        string deviceId,
        string deviceSecret,
        string? target,
        Action<string> log,
        CancellationToken ct)
    {
        var link = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0));
        var punch = new PunchClient(link, endpoints, deviceId, deviceSecret);
        try
        {
            var registration = await punch.RegisterAsync(ct);
            log($"[negotiate] 打洞注册成功 observed={registration.Observed} device={deviceId}");
            PunchOffer offer = initiator
                ? await punch.RequestPunchAsync(target!, TimeSpan.FromSeconds(8), ct)
                : await punch.WaitPunchAsync(TimeSpan.FromSeconds(20), ct);
            await punch.DetachLinkAsync();
            await punch.DisposeAsync();
            log($"[negotiate] 强制中继 {offer.RelayEndPoint} session={offer.Session}");
            var relay = new RelayDatagramLink(link, offer.RelayEndPoint, offer.Session, deviceId, ownsInner: true);
            try
            {
                await relay.WaitReadyAsync(TimeSpan.FromSeconds(5), ct);
                log($"[negotiate] 中继会话就绪 {offer.RelayEndPoint} session={offer.Session}");
                return initiator
                    ? await ArqConnection.ConnectAsync(relay, null, ct)
                    : await ArqConnection.AcceptAsync(relay, null, ct);
            }
            catch
            {
                await relay.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await punch.DisposeAsync();
            throw;
        }
    }

    private const int GuestPayloadSize = 20_000;
    private const string GuestPrefix = "GUEST_HELLO:";

    private static async Task ExchangeAsHostAsync(MuxChannel control, CancellationToken ct)
    {
        await control.SendAsync(Encoding.UTF8.GetBytes("HOST_HELLO"), ct);
        byte[] guestPayload = await ReceiveAsync(control, TimeSpan.FromSeconds(15), ct);
        byte[] expected = BuildGuestPayload();
        if (!guestPayload.AsSpan().SequenceEqual(expected))
        {
            throw new InvalidDataException($"被控端收到的访客载荷校验失败 (len={guestPayload.Length})");
        }
        string digest = Convert.ToHexString(SHA256.HashData(guestPayload)).ToLowerInvariant();
        await control.SendAsync(Encoding.UTF8.GetBytes($"HOST_ACK:{guestPayload.Length}:{digest}"), ct);
        // SendMessageAsync 只入队；给发送泵留出将 ACK 真正发到对端的时间，再关闭连接。
        await Task.Delay(500, ct);
    }

    private static async Task ExchangeAsGuestAsync(MuxChannel control, CancellationToken ct)
    {
        byte[] hello = await ReceiveAsync(control, TimeSpan.FromSeconds(15), ct);
        if (Encoding.UTF8.GetString(hello) != "HOST_HELLO")
        {
            throw new InvalidDataException("发起端未收到 HOST_HELLO");
        }
        byte[] payload = BuildGuestPayload();
        await control.SendAsync(payload, ct);
        byte[] ack = await ReceiveAsync(control, TimeSpan.FromSeconds(15), ct);
        string digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        string expectedAck = $"HOST_ACK:{payload.Length}:{digest}";
        if (Encoding.UTF8.GetString(ack) != expectedAck)
        {
            throw new InvalidDataException("发起端未收到正确的 HOST_ACK");
        }
    }

    private static byte[] BuildGuestPayload()
    {
        byte[] prefix = Encoding.ASCII.GetBytes(GuestPrefix);
        var data = new byte[prefix.Length + GuestPayloadSize];
        prefix.CopyTo(data, 0);
        for (int i = 0; i < GuestPayloadSize; i++)
        {
            data[prefix.Length + i] = (byte)((i * 31 + 7) & 0xFF);
        }
        return data;
    }

    private static async Task<byte[]> ReceiveAsync(MuxChannel control, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        byte[]? message = await control.ReceiveAsync(timeoutCts.Token).AsTask().ConfigureAwait(false);
        return message ?? throw new EndOfStreamException("连接已关闭");
    }

    private static ServerEndpoints BuildEndpoints(CliOptions o)
    {
        var punch = ParseEndPoint(o.Require("punch"));
        var relay = ParseEndPoint(o.Require("relay"));
        return new ServerEndpoints
        {
            PunchHost = punch.Address.ToString(),
            PunchPort = punch.Port,
            RelayHost = relay.Address.ToString(),
            RelayPort = relay.Port,
        };
    }

    private static IPEndPoint ParseEndPoint(string text)
    {
        if (!IPEndPoint.TryParse(text, out var endPoint))
        {
            throw new ArgumentException($"端点格式错误: {text}");
        }
        return endPoint;
    }
}

internal sealed class CliOptions
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static CliOptions Parse(IEnumerable<string> args)
    {
        var options = new CliOptions();
        var list = args.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            string arg = list[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }
            string? value = null;
            if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = list[++i];
            }
            options._values[arg[2..]] = value;
        }
        return options;
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string Require(string name) =>
        TryGet(name, out string? value) && !string.IsNullOrEmpty(value)
            ? value
            : throw new ArgumentException($"缺少参数 --{name}");

    public bool TryGet(string name, out string? value) => _values.TryGetValue(name, out value);

    public int GetInt(string name, int defaultValue) =>
        TryGet(name, out string? value) && int.TryParse(value, out int parsed) ? parsed : defaultValue;
}
