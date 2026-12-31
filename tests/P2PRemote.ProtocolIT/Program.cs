using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Presence;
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
                "cross-account" => await RunCrossAccountAsync(options),
                "host" => await RunPeerAsync(options, initiator: false),
                "guest" => await RunPeerAsync(options, initiator: true),
                "agent-e2e" => await AgentE2E.RunAsync(),
                "autostart-e2e" => await AutostartE2E.RunAsync(),
                "presence-check" => await RunPresenceCheckAsync(options),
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
                  对认证服务执行 register / login / 申请设备 / 设备列表 / 设置更新设备密码 / authorize 取票全流程校验。

              ProtocolIT punch-check --punch host:port --relay host:port --device-id ID --device-secret SECRET
                  校验打洞注册（含错误凭证）、心跳 heartbeat_ack、目标离线错误处理。

              ProtocolIT cross-account [--auth host:port --punch host:port --relay host:port] [--timeout 90]
                  跨账号“设备码+密码”全流程：Auth 设置/更新密码、authorize 取票、失败锁定 429、
                  Punch 跨账号无票/错票/绑定不匹配/重放拒绝与有效票据下发、同账号免密、ConnectionNegotiator 端到端。
                  不传端点时自动启动进程内本地协议桩（含票据过期后自动重取重试场景）；传入三个端点时跑公网/远端联调。

              ProtocolIT agent-e2e
                  本地协议桩 + HostAgent 全链路联调：同账号免密 / 跨账号设备码+密码票据 /
                  Ask 接受与拒绝 / Off / LAN 同账号 token，以及视频/剪贴板/文件/端口映射/输入/显示控制。

              ProtocolIT autostart-e2e
                  本地 ARQ 回环桩验证开机自启协议：新控制端等待桌面→恢复→SAS→切换、旧控制端无桌面 error 断开、
                  新控制端连旧 Host 兼容（无 sas 能力）。

              ProtocolIT presence-check --relay host:port [--auth host:port] [--device ID] [--probe-timeout-ms 700]
                                        [--beacon-skew-seconds N] [--probe-skew-seconds N]
                  在线信标/探测实测（可对公网中继）：测量上线可见耗时、下线判定耗时、快速重启恢复耗时、抖动误判次数；
                  --beacon-skew/--probe-skew 模拟双端本地时钟偏移（验证 Auth Date 校准容忍）。

              ProtocolIT host --punch host:port --relay host:port --device-id ID --device-secret SECRET [--auth host:port] [--relay-only] [--timeout 40]
                  被控方：注册打洞 → 等待 incoming → 打洞探测失败回退中继（或 --relay-only）→ ARQ 收发校验。

              ProtocolIT guest --punch host:port --relay host:port --device-id ID --device-secret SECRET --target TARGET [--auth host:port] [--password PW] [--relay-only] [--timeout 40]
                  发起方：注册打洞 → connect（给定 --password 时先 authorize 取票并携带 ticket）→ punch → 打洞探测/中继回退 → ARQ 收发校验。

              LAN 直连选项（host/guest 通用，单 socket UDP 47820 广播+组播 TTL=1）：
                --lan                    启用 LAN Direct（优先于 WAN/中继）
                --lan-bind IP            绑定地址（默认 0.0.0.0；单机双进程可用 127.0.0.1 / 127.0.0.2）
                --lan-port N             端口（默认 47820）
                --lan-policy P           host 准入策略 off|same_account_only|same_account_and_device_code
                --lan-peer ip:port       额外单播发现目标（单机回环测试用）
                --lan-trust file         TOFU 公钥固定文件
                --lan-identity file      Ed25519 种子持久化文件（默认临时）
                --token T                guest 同账号 token（未给 --password 时使用）
            """);
    }

    private static async Task<int> RunPresenceCheckAsync(CliOptions o)
    {
        IPEndPoint relay = ParseEndPoint(o.Require("relay"));
        string deviceId = o.TryGet("device", out string? d) && !string.IsNullOrEmpty(d)
            ? d
            : "9" + RandomNumberGenerator.GetInt32(10000000, 99999999).ToString();
        int probeTimeoutMs = o.GetInt("probe-timeout-ms", 700);
        TimeSpan probeTimeout = TimeSpan.FromMilliseconds(probeTimeoutMs);
        IPEndPoint? authOverride = o.TryGet("auth", out string? authText) && !string.IsNullOrEmpty(authText)
            ? ParseEndPoint(authText)
            : null;
        double beaconSkewSeconds = o.TryGet("beacon-skew-seconds", out string? bs) && double.TryParse(bs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bsv) ? bsv : 0;
        double probeSkewSeconds = o.TryGet("probe-skew-seconds", out string? ps) && double.TryParse(ps, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double psv) ? psv : 0;
        var endpoints = new ServerEndpoints
        {
            RelayHost = relay.Address.ToString(),
            RelayPort = relay.Port,
            PunchHost = relay.Address.ToString(),
            PunchPort = 3478,
            AuthHost = authOverride?.Address.ToString() ?? relay.Address.ToString(),
            AuthPort = authOverride?.Port ?? 10163,
        };
        Console.WriteLine($"PRESENCE_CHECK relay={relay} auth={endpoints.AuthHost}:{endpoints.AuthPort} device={deviceId} probe_timeout={probeTimeoutMs}ms bucket={RelayPresenceProtocol.BucketMs}ms beacon_skew={beaconSkewSeconds}s probe_skew={probeSkewSeconds}s");
        await using var probe = new PresenceProbeClient(endpoints, msg => Console.WriteLine("PROBE " + msg), () => DateTimeOffset.UtcNow.AddSeconds(probeSkewSeconds));
        Func<DateTimeOffset> beaconClock = () => DateTimeOffset.UtcNow.AddSeconds(beaconSkewSeconds);

        async Task<(long Ms, bool Online)> WaitOnlineAsync(int timeoutMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (await probe.ProbeAsync(deviceId, probeTimeout)) return (sw.ElapsedMilliseconds, true);
                await Task.Delay(50);
            }
            return (sw.ElapsedMilliseconds, false);
        }

        var beacon = new PresenceBeacon(endpoints, deviceId, msg => Console.WriteLine("BEACON " + msg), beaconClock);
        beacon.Start();
        var (onlineMs, onlineOk) = await WaitOnlineAsync(10_000);
        Console.WriteLine($"PRESENCE_ONLINE ms={onlineMs} ok={onlineOk} beacon_calibrated={beacon.ClockCalibrated} probe_calibrated={probe.ClockCalibrated}");

        // 连续 10 次探测（间隔 300ms）：验证稳定性与误判
        int okCount = 0, failCount = 0;
        for (int i = 0; i < 10; i++)
        {
            if (await probe.ProbeAsync(deviceId, probeTimeout)) okCount++; else failCount++;
            await Task.Delay(300);
        }
        Console.WriteLine($"PRESENCE_STABLE ok={okCount} fail={failCount}");

        await beacon.DisposeAsync();
        var swOff = System.Diagnostics.Stopwatch.StartNew();
        PresenceProbeOutcome outcome = await probe.ProbeWithOutcomeAsync(deviceId, probeTimeout);
        long offlineMs = swOff.ElapsedMilliseconds;
        Console.WriteLine($"PRESENCE_OFFLINE single_probe_ms={offlineMs} outcome={outcome} ui_3_fail_estimate_ms={offlineMs * 3}");

        // 快速重启（同一时间桶内）：验证时间桶轮换自愈
        var beacon2 = new PresenceBeacon(endpoints, deviceId, msg => Console.WriteLine("BEACON2 " + msg), beaconClock);
        beacon2.Start();
        var (restartMs, restartOk) = await WaitOnlineAsync(10_000);
        Console.WriteLine($"PRESENCE_RESTART ms={restartMs} ok={restartOk}");
        await beacon2.DisposeAsync();
        await Task.Delay(100);
        return onlineOk && okCount == 10 && outcome == PresenceProbeOutcome.Offline && restartOk ? 0 : 1;
    }

    private static async Task<int> RunMockServerAsync(CliOptions o)
    {
        bool directFail = o.Has("direct-fail");
        bool asymmetricProbe = o.Has("asymmetric-probe");
        var authState = new MockAuthState();
        await using var relay = new MockRelayServer();
        await using var auth = new MockAuthServer(authState);
        await using var punch = new MockPunchServer(authState, auth.Port, relay.EndPoint, directFail, asymmetricProbe);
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

        // 跨账号密码授权新接口：设置/更新设备连接密码 + authorize 取票
        const string devicePassword = "Passw0rd#Auth";
        const string updatedPassword = "Passw0rd#Auth2";

        var shortPassword = await auth.SetDevicePasswordAsync(device1.DeviceId!, device1.DeviceSecret!, "12345");
        checks.Add(("device-password-too-short-rejected",
            !shortPassword.Ok && shortPassword.HttpStatus == 400 && shortPassword.Error?.Contains("6-128") == true,
            shortPassword.Error ?? $"http={shortPassword.HttpStatus}"));

        var badSecret = await auth.SetDevicePasswordAsync(device1.DeviceId!, "deadbeef", devicePassword);
        checks.Add(("device-password-invalid-secret-rejected",
            !badSecret.Ok && badSecret.HttpStatus == 401 && badSecret.Error?.Contains("设备凭证") == true,
            badSecret.Error ?? $"http={badSecret.HttpStatus}"));

        var setPassword = await auth.SetDevicePasswordAsync(device1.DeviceId!, device1.DeviceSecret!, devicePassword);
        checks.Add(("device-password-set",
            setPassword.Ok && !setPassword.Updated && setPassword.DeviceId == device1.DeviceId,
            setPassword.Error ?? $"updated={setPassword.Updated}"));

        var updatePassword = await auth.SetDevicePasswordAsync(device1.DeviceId!, device1.DeviceSecret!, updatedPassword);
        checks.Add(("device-password-update",
            updatePassword.Ok && updatePassword.Updated && updatePassword.DeviceId == device1.DeviceId,
            updatePassword.Error ?? $"updated={updatePassword.Updated}"));

        var oldPassword = await auth.AuthorizeAsync(device1.DeviceId!, devicePassword, device2.DeviceId);
        checks.Add(("authorize-old-password-rejected",
            !oldPassword.Ok && oldPassword.HttpStatus == 401 && oldPassword.Error == "设备码或密码错误",
            oldPassword.Error ?? $"http={oldPassword.HttpStatus}"));

        var badRequester = await auth.AuthorizeAsync(device1.DeviceId!, updatedPassword, "12345");
        checks.Add(("authorize-invalid-requester-rejected",
            !badRequester.Ok && badRequester.HttpStatus == 400 && badRequester.Error?.Contains("requester_device_id") == true,
            badRequester.Error ?? $"http={badRequester.HttpStatus}"));

        var authorize = await auth.AuthorizeAsync(device1.DeviceId!, updatedPassword, device2.DeviceId);
        bool ticketShape = authorize.Ticket is { Length: 64 } ticket && ticket.All(Uri.IsHexDigit);
        checks.Add(("authorize-ticket-issued",
            authorize.Ok && ticketShape && authorize.ExpiresInSeconds > 0 && authorize.DeviceId == device1.DeviceId,
            authorize.Error ?? $"expires_in={authorize.ExpiresInSeconds}"));

        Console.WriteLine($"AUTH_USER {username} DEVICES {device1.DeviceId} {device2.DeviceId}");
        return PrintResult(checks, "AUTH_RESULT");
    }

    private static int PrintAuthResult(List<(string Name, bool Ok, string? Detail)> checks) =>
        PrintResult(checks, "AUTH_RESULT");

    private static int PrintResult(List<(string Name, bool Ok, string? Detail)> checks, string resultTag)
    {
        foreach (var (name, ok, detail) in checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
        }
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine($"{resultTag} {(pass ? "PASS" : "FAIL")}");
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

    private static async Task<int> RunCrossAccountAsync(CliOptions o)
    {
        var checks = new List<(string Name, bool Ok, string? Detail)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(o.GetInt("timeout", 90)));
        MockAuthState? localAuthState = null;
        MockRelayServer? localRelay = null;
        MockAuthServer? localAuth = null;
        MockPunchServer? localPunch = null;
        bool local = !o.Has("auth") && !o.Has("punch") && !o.Has("relay");
        ServerEndpoints endpoints;
        if (local)
        {
            localAuthState = new MockAuthState();
            localRelay = new MockRelayServer();
            localAuth = new MockAuthServer(localAuthState);
            localPunch = new MockPunchServer(localAuthState, localAuth.Port, localRelay.EndPoint, directFail: false, asymmetricProbe: false);
            endpoints = new ServerEndpoints
            {
                AuthHost = "127.0.0.1",
                AuthPort = localAuth.Port,
                PunchHost = "127.0.0.1",
                PunchPort = localPunch.EndPoint.Port,
                RelayHost = "127.0.0.1",
                RelayPort = localRelay.EndPoint.Port,
            };
            Console.WriteLine($"CROSS_ACCOUNT_MODE local auth=127.0.0.1:{localAuth.Port} punch={localPunch.EndPoint} relay={localRelay.EndPoint}");
        }
        else
        {
            endpoints = BuildFullEndpoints(o);
            Console.WriteLine($"CROSS_ACCOUNT_MODE remote auth={endpoints.AuthHost}:{endpoints.AuthPort} punch={endpoints.PunchEndPoint} relay={endpoints.RelayEndPoint}");
        }

        try
        {
            await using var auth = new AuthClient(endpoints);
            string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            string hostUser = "xa_host_" + suffix;
            string guestUser = "xa_guest_" + suffix;
            const string accountPassword = "test123456";
            const string hostPassword = "HostPass#2026";
            const string hostPassword2 = "HostPass#2026b";
            const string hostPassword3 = "HostPass#2026c";
            const string lockPassword = "LockPass#2026";

            var registerHost = await auth.RegisterAsync(hostUser, accountPassword, cts.Token);
            var registerGuest = await auth.RegisterAsync(guestUser, accountPassword, cts.Token);
            checks.Add(("register-two-accounts", registerHost.Ok && registerGuest.Ok, registerHost.Error ?? registerGuest.Error));
            if (!registerHost.Ok || !registerGuest.Ok)
            {
                return PrintResult(checks, "CROSS_ACCOUNT_RESULT");
            }
            var loginHost = await auth.LoginAsync(hostUser, accountPassword, cts.Token);
            var loginGuest = await auth.LoginAsync(guestUser, accountPassword, cts.Token);
            checks.Add(("login-two-accounts",
                loginHost.Ok && loginGuest.Ok && loginHost.Token is not null && loginGuest.Token is not null,
                loginHost.Error ?? loginGuest.Error));
            if (!loginHost.Ok || !loginGuest.Ok || loginHost.Token is null || loginGuest.Token is null)
            {
                return PrintResult(checks, "CROSS_ACCOUNT_RESULT");
            }

            var hostDev = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var hostSameAccountDev = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var lockDev = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var guestDev = await auth.CreateDeviceAsync(loginGuest.Token, cts.Token);
            var guestDev2 = await auth.CreateDeviceAsync(loginGuest.Token, cts.Token);
            bool devicesOk = hostDev.Ok && hostSameAccountDev.Ok && lockDev.Ok && guestDev.Ok && guestDev2.Ok &&
                             hostDev.DeviceId is { Length: 9 } && guestDev.DeviceId is { Length: 9 };
            checks.Add(("create-devices", devicesOk, hostDev.Error ?? guestDev.Error));
            if (!devicesOk)
            {
                return PrintResult(checks, "CROSS_ACCOUNT_RESULT");
            }
            string hostId = hostDev.DeviceId!;
            string hostSecret = hostDev.DeviceSecret!;
            string hostSameAccountId = hostSameAccountDev.DeviceId!;
            string hostSameAccountSecret = hostSameAccountDev.DeviceSecret!;
            string lockId = lockDev.DeviceId!;
            string lockSecret = lockDev.DeviceSecret!;
            string guestId = guestDev.DeviceId!;
            string guestSecret = guestDev.DeviceSecret!;
            string guest2Id = guestDev2.DeviceId!;
            string guest2Secret = guestDev2.DeviceSecret!;

            // ---------- Auth：设备密码设置/更新、authorize、失败锁定 ----------
            var shortPassword = await auth.SetDevicePasswordAsync(hostId, hostSecret, "12345", cts.Token);
            checks.Add(("password-length-rejected",
                !shortPassword.Ok && shortPassword.HttpStatus == 400 && shortPassword.Error?.Contains("6-128") == true,
                shortPassword.Error ?? $"http={shortPassword.HttpStatus}"));

            var badSecret = await auth.SetDevicePasswordAsync(hostId, "deadbeef", hostPassword, cts.Token);
            checks.Add(("password-invalid-secret-rejected",
                !badSecret.Ok && badSecret.HttpStatus == 401 && badSecret.Error?.Contains("设备凭证") == true,
                badSecret.Error ?? $"http={badSecret.HttpStatus}"));

            var setPassword = await auth.SetDevicePasswordAsync(hostId, hostSecret, hostPassword, cts.Token);
            checks.Add(("password-set-first",
                setPassword.Ok && !setPassword.Updated && setPassword.DeviceId == hostId,
                setPassword.Error ?? $"updated={setPassword.Updated}"));

            var updatePassword = await auth.SetDevicePasswordAsync(hostId, hostSecret, hostPassword2, cts.Token);
            checks.Add(("password-update-overwrite",
                updatePassword.Ok && updatePassword.Updated && updatePassword.DeviceId == hostId,
                updatePassword.Error ?? $"updated={updatePassword.Updated}"));

            var oldPassword = await auth.AuthorizeAsync(hostId, hostPassword, guestId, cts.Token);
            checks.Add(("authorize-old-password-rejected",
                !oldPassword.Ok && oldPassword.HttpStatus == 401 && oldPassword.Error == "设备码或密码错误",
                oldPassword.Error ?? $"http={oldPassword.HttpStatus}"));

            var wrongPassword = await auth.AuthorizeAsync(hostId, "WrongPass#2026", guestId, cts.Token);
            checks.Add(("authorize-wrong-password-rejected",
                !wrongPassword.Ok && wrongPassword.HttpStatus == 401 && wrongPassword.Error == "设备码或密码错误",
                wrongPassword.Error ?? $"http={wrongPassword.HttpStatus}"));

            var badRequester = await auth.AuthorizeAsync(hostId, hostPassword2, "12345", cts.Token);
            checks.Add(("authorize-invalid-requester-rejected",
                !badRequester.Ok && badRequester.HttpStatus == 400 && badRequester.Error?.Contains("requester_device_id") == true,
                badRequester.Error ?? $"http={badRequester.HttpStatus}"));

            var okAuthorize = await auth.AuthorizeAsync(hostId, hostPassword2, guestId, cts.Token);
            bool ticketShape = okAuthorize.Ticket is { Length: 64 } rawTicket && rawTicket.All(Uri.IsHexDigit);
            checks.Add(("authorize-ticket-issued",
                okAuthorize.Ok && ticketShape && okAuthorize.ExpiresInSeconds > 0 && okAuthorize.DeviceId == hostId,
                okAuthorize.Error ?? $"expires_in={okAuthorize.ExpiresInSeconds}"));

            var setLockPassword = await auth.SetDevicePasswordAsync(lockId, lockSecret, lockPassword, cts.Token);
            bool firstFourRejected = true;
            for (int i = 0; i < 4; i++)
            {
                var attempt = await auth.AuthorizeAsync(lockId, "BadPass#2026", guestId, cts.Token);
                if (attempt.Ok || attempt.HttpStatus != 401)
                {
                    firstFourRejected = false;
                }
            }
            var fifthAttempt = await auth.AuthorizeAsync(lockId, "BadPass#2026", guestId, cts.Token);
            checks.Add(("authorize-failure-lock-5th-429",
                setLockPassword.Ok && firstFourRejected && !fifthAttempt.Ok && fifthAttempt.HttpStatus == 429 &&
                fifthAttempt.RetryAfterSeconds is > 0 && fifthAttempt.Error?.Contains("频繁") == true,
                $"http={fifthAttempt.HttpStatus} retry_after={fifthAttempt.RetryAfterSeconds} err={fifthAttempt.Error}"));
            var lockedCorrect = await auth.AuthorizeAsync(lockId, lockPassword, guestId, cts.Token);
            checks.Add(("authorize-locked-correct-429",
                !lockedCorrect.Ok && lockedCorrect.HttpStatus == 429 && lockedCorrect.RetryAfterSeconds is > 0,
                $"http={lockedCorrect.HttpStatus} retry_after={lockedCorrect.RetryAfterSeconds} err={lockedCorrect.Error}"));

            if (local)
            {
                var rateState = new MockAuthState(authorizeRateMax: 1);
                await using var rateAuthServer = new MockAuthServer(rateState);
                await using var rateClient = new AuthClient(new ServerEndpoints
                {
                    AuthHost = "127.0.0.1",
                    AuthPort = rateAuthServer.Port,
                });
                var firstRate = await rateClient.AuthorizeAsync("123456789", "whatever123", "987654321", cts.Token);
                var secondRate = await rateClient.AuthorizeAsync("123456789", "whatever123", "987654321", cts.Token);
                checks.Add(("authorize-rate-limit-429-retry-after",
                    firstRate.HttpStatus == 401 && !secondRate.Ok && secondRate.HttpStatus == 429 &&
                    secondRate.RetryAfterSeconds is > 0 && secondRate.Error?.Contains("频繁") == true,
                    $"first={firstRate.HttpStatus} second={secondRate.HttpStatus} retry_after={secondRate.RetryAfterSeconds}"));
            }

            // ---------- Punch：跨账号无票/错票/绑定/重放/有效票据 + 同账号免密 ----------
            await using var hostPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, hostId, hostSecret);
            await using var guestPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, guestId, guestSecret);
            await using var guest2Punch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, guest2Id, guest2Secret);
            await using var sameOwnerPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, hostSameAccountId, hostSameAccountSecret);
            var hostReg = await hostPunch.RegisterAsync(cts.Token);
            var guestReg = await guestPunch.RegisterAsync(cts.Token);
            var guest2Reg = await guest2Punch.RegisterAsync(cts.Token);
            var sameOwnerReg = await sameOwnerPunch.RegisterAsync(cts.Token);
            checks.Add(("punch-register-devices",
                hostReg.Observed.Port > 0 && guestReg.Observed.Port > 0 && guest2Reg.Observed.Port > 0 && sameOwnerReg.Observed.Port > 0,
                $"host={hostReg.Observed} guest={guestReg.Observed}"));

            try
            {
                await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                checks.Add(("punch-cross-account-no-ticket-rejected", false, "未收到 error"));
            }
            catch (PunchException ex)
            {
                checks.Add(("punch-cross-account-no-ticket-rejected",
                    ex.ServerError == "跨账号连接需要设备密码授权票据", ex.ServerError));
            }

            string bogusTicket = new string('a', 64);
            try
            {
                await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), bogusTicket, cts.Token);
                checks.Add(("punch-cross-account-invalid-ticket-rejected", false, "未收到 error"));
            }
            catch (PunchException ex)
            {
                checks.Add(("punch-cross-account-invalid-ticket-rejected",
                    ex.ServerError == "连接授权无效或已过期", ex.ServerError));
            }

            // 更新密码会撤销该设备存量票据
            var ticketBeforeUpdate = await auth.AuthorizeAsync(hostId, hostPassword2, guestId, cts.Token);
            var updateForRevoke = await auth.SetDevicePasswordAsync(hostId, hostSecret, hostPassword3, cts.Token);
            bool revokedRejected = false;
            string revokedDetail = $"update_ok={updateForRevoke.Ok}";
            if (ticketBeforeUpdate.Ok && ticketBeforeUpdate.Ticket is not null)
            {
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), ticketBeforeUpdate.Ticket, cts.Token);
                    revokedDetail = "未收到 error";
                }
                catch (PunchException ex)
                {
                    revokedRejected = ex.ServerError == "连接授权无效或已过期";
                    revokedDetail = ex.ServerError;
                }
            }
            checks.Add(("punch-revoked-ticket-rejected", updateForRevoke.Ok && revokedRejected, revokedDetail));

            // 票据绑定发起设备：其他设备使用被拒且不消耗票据，正确设备可用后重放被拒
            var boundTicket = await auth.AuthorizeAsync(hostId, hostPassword3, guestId, cts.Token);
            bool mismatchRejected = false;
            string mismatchDetail = boundTicket.Error ?? "未签发";
            if (boundTicket.Ok && boundTicket.Ticket is not null)
            {
                try
                {
                    await guest2Punch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), boundTicket.Ticket, cts.Token);
                    mismatchDetail = "未收到 error";
                }
                catch (PunchException ex)
                {
                    mismatchRejected = ex.ServerError == "连接授权无效或已过期";
                    mismatchDetail = ex.ServerError;
                }
            }
            checks.Add(("punch-requester-binding-mismatch-rejected", mismatchRejected, mismatchDetail));

            if (boundTicket.Ok && boundTicket.Ticket is not null)
            {
                try
                {
                    var hostWait = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(8), cts.Token);
                    var offer = await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(8), boundTicket.Ticket, cts.Token);
                    var incoming = await hostWait;
                    bool validOk = !offer.SameOwner && !incoming.SameOwner && offer.IsInitiator && !incoming.IsInitiator &&
                                   offer.Session.Length == 32 && offer.Session == incoming.Session;
                    checks.Add(("punch-cross-account-valid-ticket-dispatches", validOk,
                        $"session_match={offer.Session == incoming.Session} same_owner={offer.SameOwner}"));

                    try
                    {
                        await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), boundTicket.Ticket, cts.Token);
                        checks.Add(("punch-ticket-replay-rejected", false, "未收到 error"));
                    }
                    catch (PunchException ex)
                    {
                        checks.Add(("punch-ticket-replay-rejected",
                            ex.ServerError == "连接授权无效或已过期", ex.ServerError));
                    }
                }
                catch (Exception ex)
                {
                    checks.Add(("punch-cross-account-valid-ticket-dispatches", false, $"{ex.GetType().Name}: {ex.Message}"));
                }
            }
            else
            {
                checks.Add(("punch-cross-account-valid-ticket-dispatches", false, "未取得票据"));
            }

            // 同账号 connect 免密
            try
            {
                var hostWait = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(8), cts.Token);
                var offer = await sameOwnerPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(8), cts.Token);
                var incoming = await hostWait;
                checks.Add(("punch-same-owner-passwordless",
                    offer.SameOwner && incoming.SameOwner && offer.Session == incoming.Session,
                    $"same_owner={offer.SameOwner}"));
            }
            catch (Exception ex)
            {
                checks.Add(("punch-same-owner-passwordless", false, $"{ex.GetType().Name}: {ex.Message}"));
            }

            // ---------- ConnectionNegotiator：明确错误分类 + 跨账号端到端 ----------
            try
            {
                var negotiator = new ConnectionNegotiator(endpoints);
                await negotiator.ConnectAsync(guestId, guestSecret, hostId, cts.Token);
                checks.Add(("negotiator-password-required", false, "未抛出异常"));
            }
            catch (ConnectionAuthorizationException ex)
            {
                checks.Add(("negotiator-password-required",
                    ex.Failure == ConnectionAuthorizationFailure.PasswordRequired && ex.Message.Contains("密码"), ex.Message));
            }
            catch (Exception ex)
            {
                checks.Add(("negotiator-password-required", false, $"{ex.GetType().Name}: {ex.Message}"));
            }

            try
            {
                var negotiator = new ConnectionNegotiator(endpoints);
                await negotiator.ConnectAsync(guestId, guestSecret, hostId, "WrongPass#2026", cts.Token);
                checks.Add(("negotiator-invalid-credentials", false, "未抛出异常"));
            }
            catch (ConnectionAuthorizationException ex)
            {
                checks.Add(("negotiator-invalid-credentials",
                    ex.Failure == ConnectionAuthorizationFailure.InvalidCredentials && ex.HttpStatus == 401, ex.Message));
            }
            catch (Exception ex)
            {
                checks.Add(("negotiator-invalid-credentials", false, $"{ex.GetType().Name}: {ex.Message}"));
            }

            try
            {
                var negotiator = new ConnectionNegotiator(endpoints);
                await negotiator.ConnectAsync(guestId, guestSecret, lockId, lockPassword, cts.Token);
                checks.Add(("negotiator-rate-limited-retry-after", false, "未抛出异常"));
            }
            catch (ConnectionAuthorizationException ex)
            {
                checks.Add(("negotiator-rate-limited-retry-after",
                    ex.Failure == ConnectionAuthorizationFailure.RateLimited && ex.HttpStatus == 429 &&
                    ex.RetryAfterSeconds is > 0, $"{ex.Message} retry_after={ex.RetryAfterSeconds}"));
            }
            catch (Exception ex)
            {
                checks.Add(("negotiator-rate-limited-retry-after", false, $"{ex.GetType().Name}: {ex.Message}"));
            }

            var hostNeg = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var guestNeg = await auth.CreateDeviceAsync(loginGuest.Token, cts.Token);
            var setHostNegPw = await auth.SetDevicePasswordAsync(hostNeg.DeviceId!, hostNeg.DeviceSecret!, hostPassword3, cts.Token);
            if (setHostNegPw.Ok && hostNeg.Ok && guestNeg.Ok)
            {
                var hostLogs = new List<string>();
                var guestLogs = new List<string>();
                var guestProgress = new List<ConnectionProgress>();
                object logSync = new();
                int hostRound = 1;
                var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var hostReady2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<string> hostLog = msg =>
                {
                    lock (logSync)
                    {
                        hostLogs.Add(msg);
                    }
                    Console.WriteLine("HOST_LOG " + msg);
                    if (msg.Contains("打洞注册成功"))
                    {
                        (Volatile.Read(ref hostRound) == 1 ? hostReady : hostReady2).TrySetResult();
                    }
                };
                Action<string> guestLog = msg =>
                {
                    lock (logSync)
                    {
                        guestLogs.Add(msg);
                    }
                    Console.WriteLine("GUEST_LOG " + msg);
                };
                Action<ConnectionProgress> guestProgressHandler = progress =>
                {
                    lock (logSync)
                    {
                        guestProgress.Add(progress);
                    }
                };
                using var e2eCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                e2eCts.CancelAfter(TimeSpan.FromSeconds(40));
                var hostNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), hostLog, relayEnabled: true);
                var guestNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), guestLog, onProgress: guestProgressHandler, relayEnabled: true);
                Task<ArqConnection>? hostTask = null;
                ArqConnection? hostConn = null;
                ArqConnection? guestConn = null;
                try
                {
                    hostTask = hostNegotiator.AcceptAsync(hostNeg.DeviceId!, hostNeg.DeviceSecret!, e2eCts.Token);
                    await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(10), e2eCts.Token);
                    if (local && localAuthState is not null)
                    {
                        // 测试钩子：第一张票据立即过期，验证客户端票据被拒后自动重新取票重试
                        localAuthState.ExpireNextTicketOnce = true;
                    }
                    guestConn = await guestNegotiator.ConnectAsync(
                        guestNeg.DeviceId!, guestNeg.DeviceSecret!, hostNeg.DeviceId!, hostPassword3, e2eCts.Token);
                    hostConn = await hostTask.WaitAsync(TimeSpan.FromSeconds(15), e2eCts.Token);
                    var hostExchange = ExchangeAsHostAsync(hostConn.GetChannel(MuxChannelIds.Control), e2eCts.Token);
                    var guestExchange = ExchangeAsGuestAsync(guestConn.GetChannel(MuxChannelIds.Control), e2eCts.Token);
                    await Task.WhenAll(hostExchange, guestExchange);
                    checks.Add(("negotiator-cross-account-e2e", true, local ? "本地桩" : "远端端点"));
                    ConnectionProgress[] progressSnapshot;
                    lock (logSync)
                    {
                        progressSnapshot = guestProgress.ToArray();
                    }
                    bool progressSeqOk = progressSnapshot.Length >= 2;
                    for (int i = 1; i < progressSnapshot.Length; i++)
                    {
                        if (progressSnapshot[i].Sequence <= progressSnapshot[i - 1].Sequence)
                        {
                            progressSeqOk = false;
                        }
                    }
                    bool progressContentOk = progressSnapshot.Any(p => p.Stage == ConnectionStage.Punching)
                        && progressSnapshot.Any(p => p.CandidatePath != ConnectionPath.Unknown)
                        && progressSnapshot.All(p => !string.IsNullOrEmpty(p.Detail));
                    bool progressNoSecret = progressSnapshot.All(p =>
                        !p.Detail.Contains(hostPassword3, StringComparison.Ordinal)
                        && !p.Detail.Contains("127.0.0.1", StringComparison.Ordinal)
                        && !p.Detail.Contains("0x", StringComparison.OrdinalIgnoreCase));
                    checks.Add(("negotiator-progress-sequence", progressSeqOk && progressContentOk && progressNoSecret,
                        $"count={progressSnapshot.Length} stages={string.Join(",", progressSnapshot.Select(p => p.Stage).Distinct())}"));
                    checks.Add(("negotiator-progress-no-secret", progressNoSecret,
                        progressNoSecret ? null : "进度详情疑似包含密码/IP/会话号"));
                    if (local)
                    {
                        bool retried;
                        lock (logSync)
                        {
                            retried = guestLogs.Any(m => m.Contains("重新取票重试"));
                        }
                        checks.Add(("negotiator-ticket-expired-refetch-retry", retried,
                            retried ? null : "日志未出现重新取票重试"));
                    }
                    // 断开重试等价路径（本地桩）：释放旧连接后用同一套凭证完整重连，必须重新取票（新票据）而不是复用旧票据。
                    if (local && localAuthState is not null)
                    {
                        int authBefore = localAuthState.AuthorizeSuccessCount;
                        if (guestConn is not null)
                        {
                            await guestConn.DisposeAsync();
                            guestConn = null;
                        }
                        if (hostConn is not null)
                        {
                            await hostConn.DisposeAsync();
                            hostConn = null;
                        }
                        Volatile.Write(ref hostRound, 2);
                        hostTask = hostNegotiator.AcceptAsync(hostNeg.DeviceId!, hostNeg.DeviceSecret!, e2eCts.Token);
                        await hostReady2.Task.WaitAsync(TimeSpan.FromSeconds(10), e2eCts.Token);
                        guestConn = await guestNegotiator.ConnectAsync(
                            guestNeg.DeviceId!, guestNeg.DeviceSecret!, hostNeg.DeviceId!, hostPassword3, e2eCts.Token);
                        hostConn = await hostTask.WaitAsync(TimeSpan.FromSeconds(15), e2eCts.Token);
                        var hostExchange2 = ExchangeAsHostAsync(hostConn.GetChannel(MuxChannelIds.Control), e2eCts.Token);
                        var guestExchange2 = ExchangeAsGuestAsync(guestConn.GetChannel(MuxChannelIds.Control), e2eCts.Token);
                        await Task.WhenAll(hostExchange2, guestExchange2);
                        int authAfter = localAuthState.AuthorizeSuccessCount;
                        ConnectionPath retryPath = guestNegotiator.LastPathKind;
                        checks.Add(("negotiator-retry-reconnect-refetch-ticket",
                            retryPath is ConnectionPath.LanDirect or ConnectionPath.WanDirect or ConnectionPath.Relay
                            && authAfter == authBefore + 1,
                            $"auth_before={authBefore} auth_after={authAfter} path={retryPath}"));
                    }
                }
                catch (Exception ex)
                {
                    checks.Add(("negotiator-cross-account-e2e", false, $"{ex.GetType().Name}: {ex.Message}"));
                    e2eCts.Cancel();
                    if (hostTask is not null)
                    {
                        try
                        {
                            await hostTask.WaitAsync(TimeSpan.FromSeconds(2));
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    if (guestConn is not null)
                    {
                        await guestConn.DisposeAsync();
                    }
                    if (hostConn is not null)
                    {
                        await hostConn.DisposeAsync();
                    }
                }
            }
            else
            {
                checks.Add(("negotiator-cross-account-e2e", false, setHostNegPw.Error ?? "设备准备失败"));
            }
        }
        finally
        {
            if (localPunch is not null)
            {
                await localPunch.DisposeAsync();
            }
            if (localAuth is not null)
            {
                await localAuth.DisposeAsync();
            }
            if (localRelay is not null)
            {
                await localRelay.DisposeAsync();
            }
        }

        return PrintResult(checks, "CROSS_ACCOUNT_RESULT");
    }

    private static async Task<int> RunPeerAsync(CliOptions o, bool initiator)
    {
        string role = initiator ? "GUEST" : "HOST";
        var endpoints = BuildEndpoints(o);
        string deviceId = o.Require("device-id");
        string deviceSecret = o.Require("device-secret");
        string? target = initiator ? o.Require("target") : null;
        string? connectionPassword = o.TryGet("password", out string? pw) && !string.IsNullOrEmpty(pw) ? pw : null;
        string? accountToken = o.TryGet("token", out string? tk) && !string.IsNullOrEmpty(tk) ? tk : null;
        bool relayOnly = o.Has("relay-only");
        bool useLan = o.Has("lan");
        int timeoutSeconds = o.GetInt("timeout", 45);
        string path = relayOnly ? "relay" : "unknown";
        bool readyPrinted = false;

        LanDirectOptions? lanOptions = null;
        if (useLan)
        {
            string lanBind = o.TryGet("lan-bind", out string? bind) && !string.IsNullOrEmpty(bind) ? bind : "0.0.0.0";
            int lanPort = o.GetInt("lan-port", LanConstants.DefaultPort);
            string policyText = o.TryGet("lan-policy", out string? policyArg) && !string.IsNullOrEmpty(policyArg)
                ? policyArg
                : "same_account_and_device_code";
            string trustPath = o.TryGet("lan-trust", out string? trustArg) && !string.IsNullOrEmpty(trustArg)
                ? trustArg
                : Path.Combine(Path.GetTempPath(), $"p2p-protocolit-trust-{deviceId}.json");
            string identityPath = o.TryGet("lan-identity", out string? idArg) && !string.IsNullOrEmpty(idArg)
                ? idArg
                : Path.Combine(Path.GetTempPath(), $"p2p-protocolit-identity-{deviceId}.json");
            var extraEndpoints = new List<IPEndPoint>();
            if (o.TryGet("lan-peer", out string? peerText) && !string.IsNullOrEmpty(peerText))
            {
                extraEndpoints.Add(ParseEndPoint(peerText));
            }
            LanIdentity identity = LanIdentity.LoadOrCreate(identityPath, deviceId);
            lanOptions = new LanDirectOptions
            {
                Enabled = true,
                BindAddress = IPAddress.Parse(lanBind),
                Port = lanPort,
                AdmissionPolicy = LanAdmissionPolicyNames.Parse(policyText),
                Identity = identity,
                TrustStore = new LanTrustStore(trustPath),
                Cache = new LanPeerCache(),
                Verifier = initiator ? null : new AuthLanAdmissionVerifier(endpoints, deviceId, hostUsername: null, hostDeviceSecret: deviceSecret),
                AccountToken = accountToken,
                ExtraDiscoveryEndpoints = extraEndpoints,
                IncludeLoopbackInterfaces = true,
            };
        }

        var log = new Action<string>(msg =>
        {
            if (msg.Contains("LAN 直连成功"))
            {
                path = "lan";
            }
            else if (msg.Contains("打洞成功"))
            {
                path = "direct";
            }
            else if (msg.Contains("中继"))
            {
                path = "relay";
            }
            Console.WriteLine("LOG " + msg);
            Console.Out.Flush();
            if (!readyPrinted && (msg.Contains("打洞注册成功") || (useLan && msg.Contains("统一 UDP socket 已绑定"))))
            {
                readyPrinted = true;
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
                var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), log, lanOptions, relayEnabled: true);
                connection = initiator
                    ? (connectionPassword is null
                        ? await negotiator.ConnectAsync(deviceId, deviceSecret, target!, cts.Token)
                        : await negotiator.ConnectAsync(deviceId, deviceSecret, target!, connectionPassword, cts.Token))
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
        string authHost = ServerEndpoints.Default.AuthHost;
        int authPort = ServerEndpoints.Default.AuthPort;
        if (o.TryGet("auth", out string? authText) && !string.IsNullOrEmpty(authText))
        {
            var auth = ParseEndPoint(authText);
            authHost = auth.Address.ToString();
            authPort = auth.Port;
        }
        return new ServerEndpoints
        {
            AuthHost = authHost,
            AuthPort = authPort,
            PunchHost = punch.Address.ToString(),
            PunchPort = punch.Port,
            RelayHost = relay.Address.ToString(),
            RelayPort = relay.Port,
        };
    }

    private static ServerEndpoints BuildFullEndpoints(CliOptions o)
    {
        var auth = ParseEndPoint(o.Require("auth"));
        var punch = ParseEndPoint(o.Require("punch"));
        var relay = ParseEndPoint(o.Require("relay"));
        return new ServerEndpoints
        {
            AuthHost = auth.Address.ToString(),
            AuthPort = auth.Port,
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
