using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Punch;
using P2PRemote.Session.Relay;
using P2PRemote.Transport;

namespace P2PRemote.ProtocolIT;

/// <summary>
/// 真实环境联调（默认使用 ServerEndpoints.Default 内置线上端点/证书指纹/Punch 公钥）：
/// Auth HTTPS 指纹固定与 HTTP 双栈、/api/meta、设备身份登记/幂等/轮换/查询、Punch 签名 offer 校验、
/// 新↔旧 fail-closed、跨账号票据回归、PPE1 直连/中继（同账号与跨账号）20KB 校验。
/// 说明：会在线上创建 live_* 测试账号/设备（无删除接口，沿用仓库既有测试数据清理方式）。
/// </summary>
internal static class LiveE2eTests
{
    public static async Task<int> RunAsync(CliOptions o)
    {
        var checks = new List<(string Name, bool Ok, string? Detail)>();
        void Add(string name, bool ok, string? detail = null)
        {
            checks.Add((name, ok, detail));
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
            Console.Out.Flush();
        }

        ServerEndpoints endpoints = BuildEndpoints(o);
        bool authOnly = o.Has("auth-only");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(o.GetInt("timeout", 180)));
        Console.WriteLine($"LIVE_ENDPOINTS auth={(endpoints.AuthUseTls ? "https" : "http")}://{endpoints.AuthHost}:{endpoints.AuthPort} " +
                          $"punch={endpoints.PunchEndPoint} relay={endpoints.RelayEndPoint} pin={string.Join(",", endpoints.AuthCertSha256Pins)} " +
                          $"punch_keys={string.Join(",", endpoints.PunchSigningPublicKeys.Keys)}");

        // ---------- 默认内置配置检查 ----------
        Add("default-endpoints-real-config",
            ServerEndpoints.Default.AuthUseTls && ServerEndpoints.Default.RequireE2E &&
            ServerEndpoints.Default.AuthCertSha256Pins.Contains(ServerEndpoints.RealAuthCertSha256Pin) &&
            ServerEndpoints.Default.PunchSigningPublicKeys.TryGetValue("k1", out string? defKey) &&
            defKey == "X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ",
            $"pin={ServerEndpoints.RealAuthCertSha256Pin[..12]}… key_id=k1");

        await using var auth = new AuthClient(endpoints);
        try
        {
            // ---------- Auth HTTPS / meta / 指纹固定 ----------
            MetaResult meta = await auth.GetMetaAsync(cts.Token);
            Add("live-auth-meta-tls",
                meta.Ok && meta.Protocol == 2 && meta.FeatureE2e && meta.FeatureDeviceIdentity &&
                meta.AuthHttps && meta.E2eMinClientVersion == "0.3.0" &&
                meta.CertSha256 == ServerEndpoints.RealAuthCertSha256Pin,
                $"protocol={meta.Protocol} https={meta.AuthHttps} e2e={meta.FeatureE2e} min={meta.E2eMinClientVersion} cert_match={meta.CertSha256 == ServerEndpoints.RealAuthCertSha256Pin}");

            // 错误指纹硬失败（不回退 HTTP 明文）
            var wrongPinEndpoints = Clone(endpoints, pins: [new string('0', 64)]);
            await using (var wrongClient = new AuthClient(wrongPinEndpoints))
            {
                bool pinRejected = false;
                string detail = "no-exception";
                try
                {
                    await wrongClient.GetMetaAsync(cts.Token);
                }
                catch (AuthTlsPinMismatchException ex)
                {
                    pinRejected = ex.Message.Contains("AUTH_TLS_PIN_MISMATCH", StringComparison.Ordinal);
                    detail = "AUTH_TLS_PIN_MISMATCH";
                }
                catch (Exception ex)
                {
                    detail = $"{ex.GetType().Name}: {ex.Message}";
                }
                Add("live-auth-tls-pin-mismatch-fail-closed", pinRejected, detail);
            }

            // 同端口 HTTP 双栈兼容旧客户端
            var httpEndpoints = Clone(endpoints, tls: false, pins: Array.Empty<string>());
            await using (var httpClient = new AuthClient(httpEndpoints))
            {
                try
                {
                    MetaResult httpMeta = await httpClient.GetMetaAsync(cts.Token);
                    Add("live-auth-http-dualstack-meta", httpMeta.Ok && httpMeta.AuthHttps && httpMeta.CertSha256 == ServerEndpoints.RealAuthCertSha256Pin,
                        $"ok={httpMeta.Ok} https_flag={httpMeta.AuthHttps}");
                }
                catch (Exception ex)
                {
                    Add("live-auth-http-dualstack-meta", false, $"{ex.GetType().Name}: {ex.Message}");
                }
            }

            // ---------- 账号/设备 ----------
            string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            string hostUser = "live_host_" + suffix;
            string guestUser = "live_guest_" + suffix;
            const string accountPassword = "LivePass#2026";
            const string hostConnectPassword = "LiveHost#2026";
            var regHost = await auth.RegisterAsync(hostUser, accountPassword, cts.Token);
            var regGuest = await auth.RegisterAsync(guestUser, accountPassword, cts.Token);
            Add("live-register-two-accounts", regHost.Ok && regGuest.Ok, regHost.Error ?? regGuest.Error);
            var loginHost = await auth.LoginAsync(hostUser, accountPassword, cts.Token);
            var loginGuest = await auth.LoginAsync(guestUser, accountPassword, cts.Token);
            Add("live-login-two-accounts", loginHost.Ok && loginGuest.Ok && loginHost.Token is not null && loginGuest.Token is not null,
                loginHost.Error ?? loginGuest.Error);
            if (!loginHost.Ok || !loginGuest.Ok || loginHost.Token is null || loginGuest.Token is null)
            {
                return Print(checks, "LIVE_AUTH_RESULT", "LIVE_RESULT");
            }

            // HTTP 双栈下普通接口（login/create/device 列表）可用
            await using (var httpAuth = new AuthClient(httpEndpoints))
            {
                var httpLogin = await httpAuth.LoginAsync(hostUser, accountPassword, cts.Token);
                var httpDevices = httpLogin.Ok && httpLogin.Token is not null
                    ? await httpAuth.GetDevicesAsync(httpLogin.Token, cts.Token)
                    : Array.Empty<DeviceInfo>();
                Add("live-auth-http-dualstack-login", httpLogin.Ok && httpDevices.Count >= 0, httpLogin.Error ?? $"devices={httpDevices.Count}");
            }

            var hostDev = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var hostSameDev = await auth.CreateDeviceAsync(loginHost.Token, cts.Token);
            var guestDev = await auth.CreateDeviceAsync(loginGuest.Token, cts.Token);
            var guestOldDev = await auth.CreateDeviceAsync(loginGuest.Token, cts.Token);
            bool devOk = hostDev.Ok && hostSameDev.Ok && guestDev.Ok && guestOldDev.Ok &&
                         hostDev.DeviceId is { Length: 9 } && guestDev.DeviceId is { Length: 9 };
            Add("live-create-four-devices", devOk, hostDev.Error ?? guestDev.Error);
            if (!devOk)
            {
                return Print(checks, "LIVE_AUTH_RESULT", "LIVE_RESULT");
            }
            string hostId = hostDev.DeviceId!;
            string hostSecret = hostDev.DeviceSecret!;
            string hostSameId = hostSameDev.DeviceId!;
            string hostSameSecret = hostSameDev.DeviceSecret!;
            string guestId = guestDev.DeviceId!;
            string guestSecret = guestDev.DeviceSecret!;
            string guestOldId = guestOldDev.DeviceId!;
            string guestOldSecret = guestOldDev.DeviceSecret!;
            Console.WriteLine($"LIVE_DEVICES host={hostId} hostSame={hostSameId} guest={guestId} guestOld={guestOldId}");

            // ---------- 设备身份公钥登记 / 幂等 / 轮换 / 查询 / 错误 ----------
            DeviceIdentity hostIdentity = DeviceIdentity.Create();
            DeviceIdentity hostIdentity2 = DeviceIdentity.Create();
            DeviceIdentity hostSameIdentity = DeviceIdentity.Create();
            DeviceIdentity guestIdentity = DeviceIdentity.Create();

            var invalidPub = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, "bad", "ed25519", cts.Token);
            Add("live-identity-invalid-pub-400", !invalidPub.Ok && invalidPub.HttpStatus == 400, $"http={invalidPub.HttpStatus} err={invalidPub.Error}");
            var badSecret = await auth.RegisterDeviceIdentityAsync(hostId, "deadbeef", hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("live-identity-bad-secret-401", !badSecret.Ok && badSecret.HttpStatus == 401, $"http={badSecret.HttpStatus} err={badSecret.Error}");
            var first = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("live-identity-register-first", first.Ok && !first.Updated && first.IdentityPub == hostIdentity.PublicKeyBase64Url,
                $"http={first.HttpStatus} updated={first.Updated} err={first.Error}");
            var again = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("live-identity-register-idempotent", again.Ok && !again.Updated, $"http={again.HttpStatus} updated={again.Updated}");
            var rotated = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity2.PublicKeyBase64Url, "ed25519", cts.Token);
            var queried2 = await auth.GetDeviceIdentityAsync(hostId, cts.Token);
            Add("live-identity-rotate-query",
                rotated.Ok && rotated.Updated && queried2.Ok && queried2.IdentityPub == hostIdentity2.PublicKeyBase64Url,
                $"updated={rotated.Updated} query_match={queried2.IdentityPub == hostIdentity2.PublicKeyBase64Url}");
            var restore = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("live-identity-restore-original", restore.Ok && restore.Updated, $"updated={restore.Updated}");
            var regHostSame = await auth.RegisterDeviceIdentityAsync(hostSameId, hostSameSecret, hostSameIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            var regGuestIdentity = await auth.RegisterDeviceIdentityAsync(guestId, guestSecret, guestIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("live-identity-register-peers", regHostSame.Ok && regGuestIdentity.Ok, regHostSame.Error ?? regGuestIdentity.Error);

            // 设备目录 /api/device 含新字段容错（仅取 device_id/created）
            var devices = await auth.GetDevicesAsync(loginHost.Token, cts.Token);
            Add("live-device-list", devices.Any(d => d.DeviceId == hostId) && devices.Any(d => d.DeviceId == hostSameId) && devices.Count >= 2,
                $"count={devices.Count}");

            if (authOnly)
            {
                return Print(checks, "LIVE_AUTH_RESULT", "LIVE_RESULT");
            }

            // ---------- Punch 注册与签名 offer 校验 ----------
            var hostLogs = new List<string>();
            var guestLogs = new List<string>();
            await using var hostPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, hostId, hostSecret, hostIdentity.PublicKeyBase64Url);
            await using var samePunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, hostSameId, hostSameSecret, hostSameIdentity.PublicKeyBase64Url);
            await using var guestPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, guestId, guestSecret, guestIdentity.PublicKeyBase64Url);
            await using var oldPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), endpoints, guestOldId, guestOldSecret);
            var reg1 = await hostPunch.RegisterAsync(cts.Token);
            var reg2 = await samePunch.RegisterAsync(cts.Token);
            var reg3 = await guestPunch.RegisterAsync(cts.Token);
            var reg4 = await oldPunch.RegisterAsync(cts.Token);
            Add("live-punch-register-four-devices",
                reg1.Observed.Port > 0 && reg2.Observed.Port > 0 && reg3.Observed.Port > 0 && reg4.Observed.Port > 0,
                $"observed={reg1.Observed}");

            try
            {
                var hostWait = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(10), cts.Token);
                PunchOffer offer = await samePunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(10), cts.Token);
                PunchOffer incoming = await hostWait;
                Add("live-punch-signed-offer-verified",
                    offer.E2e && incoming.E2e && offer.SameOwner && incoming.SameOwner &&
                    offer.IsInitiator && !incoming.IsInitiator &&
                    offer.Session.Length == 32 && offer.Session == incoming.Session &&
                    offer.PeerDeviceId == hostId && incoming.PeerDeviceId == hostSameId &&
                    offer.PeerIdentity == hostIdentity.PublicKeyBase64Url &&
                    incoming.PeerIdentity == hostSameIdentity.PublicKeyBase64Url &&
                    offer.SigKeyId == "k1" && incoming.SigKeyId == "k1",
                    $"e2e={offer.E2e}/{incoming.E2e} same_owner={offer.SameOwner} key={offer.SigKeyId}");
            }
            catch (Exception ex)
            {
                Add("live-punch-signed-offer-verified", false, $"{ex.GetType().Name}: {ex.Message}");
            }

            // 新 ↔ 旧 fail-closed：guestOldId 未登记身份公钥，Punch 下发 e2e:false
            try
            {
                var oldWait = oldPunch.WaitPunchAsync(TimeSpan.FromSeconds(8), cts.Token);
                var t = guestPunch.RequestPunchAsync(guestOldId, TimeSpan.FromSeconds(8), cts.Token);
                try
                {
                    await t;
                    Add("live-punch-legacy-fail-closed", false, "未抛出 PEER_E2E_UNAVAILABLE");
                }
                catch (PeerE2eUnavailableException)
                {
                    Add("live-punch-legacy-fail-closed", true, "e2e:false → PEER_E2E_UNAVAILABLE");
                }
                try
                {
                    await oldWait;
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                Add("live-punch-legacy-fail-closed", false, $"{ex.GetType().Name}: {ex.Message}");
            }

            // ---------- 跨账号票据回归（真实 Auth + Punch） ----------
            var setPw = await auth.SetDevicePasswordAsync(hostId, hostSecret, hostConnectPassword, cts.Token);
            Add("live-cross-account-set-password", setPw.Ok && !setPw.Updated, $"http={setPw.HttpStatus} updated={setPw.Updated}");
            var wrongPw = await auth.AuthorizeAsync(hostId, "WrongPass#2026", guestId, cts.Token);
            Add("live-cross-account-wrong-password-401", !wrongPw.Ok && wrongPw.HttpStatus == 401, $"http={wrongPw.HttpStatus}");
            try
            {
                await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(8), cts.Token);
                Add("live-cross-account-no-ticket-rejected", false, "未收到 error");
            }
            catch (PunchException ex)
            {
                Add("live-cross-account-no-ticket-rejected", ex.ServerError.Contains("授权票据"), ex.ServerError);
            }
            try
            {
                await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(8), new string('a', 64), cts.Token);
                Add("live-cross-account-invalid-ticket-rejected", false, "未收到 error");
            }
            catch (PunchException ex)
            {
                Add("live-cross-account-invalid-ticket-rejected", ex.ServerError.Contains("连接授权"), ex.ServerError);
            }
            var ticket = await auth.AuthorizeAsync(hostId, hostConnectPassword, guestId, cts.Token);
            Add("live-cross-account-authorize", ticket.Ok && ticket.Ticket is { Length: 64 } && ticket.ExpiresInSeconds > 0,
                ticket.Error ?? $"expires_in={ticket.ExpiresInSeconds}");
            if (ticket.Ok && ticket.Ticket is not null)
            {
                try
                {
                    var hostWait = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(10), cts.Token);
                    PunchOffer offer = await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(10), ticket.Ticket, cts.Token);
                    PunchOffer incoming = await hostWait;
                    Add("live-cross-account-signed-offer",
                        !offer.SameOwner && !incoming.SameOwner && offer.E2e && incoming.E2e &&
                        offer.PeerDeviceId == hostId && incoming.PeerDeviceId == guestId &&
                        offer.PeerIdentity == hostIdentity.PublicKeyBase64Url &&
                        incoming.PeerIdentity == guestIdentity.PublicKeyBase64Url &&
                        offer.Session == incoming.Session && offer.SigKeyId == "k1",
                        $"same_owner={offer.SameOwner} e2e={offer.E2e}/{incoming.E2e}");
                }
                catch (Exception ex)
                {
                    Add("live-cross-account-signed-offer", false, $"{ex.GetType().Name}: {ex.Message}");
                }
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(6), ticket.Ticket, cts.Token);
                    Add("live-cross-account-ticket-replay-rejected", false, "未收到 error");
                }
                catch (PunchException ex)
                {
                    Add("live-cross-account-ticket-replay-rejected", ex.ServerError.Contains("连接授权"), ex.ServerError);
                }
            }

            // dispose punch clients before negotiation (release UDP endpoints)
            await hostPunch.DisposeAsync();
            await samePunch.DisposeAsync();
            await guestPunch.DisposeAsync();
            await oldPunch.DisposeAsync();

            // ---------- PPE1：同账号（自动直连/中继） ----------
            await ExchangeWithNegotiatorAsync(
                "live-ppe1-same-account-auto",
                endpoints, hostId, hostSecret, hostIdentity, hostSameId, hostSameSecret, hostSameIdentity,
                connectionPassword: null, expectRelayLog: null, useNegotiator: true, checks, cts.Token);

            // ---------- PPE1：跨账号（取票 + 签名 offer + PPE1） ----------
            await ExchangeWithNegotiatorAsync(
                "live-ppe1-cross-account-auto",
                endpoints, hostId, hostSecret, hostIdentity, guestId, guestSecret, guestIdentity,
                connectionPassword: hostConnectPassword, expectRelayLog: null, useNegotiator: true, checks, cts.Token);

            // ---------- PPE1：强制中继（真实 Relay） ----------
            await ExchangeWithNegotiatorAsync(
                "live-ppe1-relay-only",
                endpoints, hostId, hostSecret, hostIdentity, hostSameId, hostSameSecret, hostSameIdentity,
                connectionPassword: null, expectRelayLog: true, useNegotiator: false, checks, cts.Token);
        }
        catch (Exception ex)
        {
            Add("live-main-flow", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        return Print(checks, "LIVE_AUTH_RESULT", "LIVE_RESULT");
    }

    private static int Print(List<(string Name, bool Ok, string? Detail)> checks, string authTag, string fullTag)
    {
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine($"{authTag} {(pass ? "PASS" : "FAIL")} ({checks.Count(c => c.Ok)}/{checks.Count})");
        Console.WriteLine($"{fullTag} {(pass ? "PASS" : "FAIL")} ({checks.Count(c => c.Ok)}/{checks.Count})");
        Console.Out.Flush();
        return pass ? 0 : 1;
    }

    private static ServerEndpoints BuildEndpoints(CliOptions o)
    {
        var d = ServerEndpoints.Default;
        string authHost = d.AuthHost;
        int authPort = d.AuthPort;
        if (o.TryGet("auth", out string? a) && !string.IsNullOrEmpty(a))
        {
            var ep = Parse(a);
            authHost = ep.Address.ToString();
            authPort = ep.Port;
        }
        string punchHost = d.PunchHost;
        int punchPort = d.PunchPort;
        if (o.TryGet("punch", out string? p) && !string.IsNullOrEmpty(p))
        {
            var ep = Parse(p);
            punchHost = ep.Address.ToString();
            punchPort = ep.Port;
        }
        string relayHost = d.RelayHost;
        int relayPort = d.RelayPort;
        if (o.TryGet("relay", out string? r) && !string.IsNullOrEmpty(r))
        {
            var ep = Parse(r);
            relayHost = ep.Address.ToString();
            relayPort = ep.Port;
        }
        return new ServerEndpoints
        {
            AuthHost = authHost,
            AuthPort = authPort,
            PunchHost = punchHost,
            PunchPort = punchPort,
            RelayHost = relayHost,
            RelayPort = relayPort,
            AuthUseTls = d.AuthUseTls,
            AuthCertSha256Pins = d.AuthCertSha256Pins,
            PunchSigningPublicKeys = d.PunchSigningPublicKeys,
            RequireE2E = true,
        };
    }

    private static IPEndPoint Parse(string text) =>
        IPEndPoint.TryParse(text, out var ep) ? ep : throw new ArgumentException($"端点格式错误: {text}");

    private static ServerEndpoints Clone(ServerEndpoints source, bool? tls = null, IReadOnlyList<string>? pins = null) => new()
    {
        AuthHost = source.AuthHost,
        AuthPort = source.AuthPort,
        PunchHost = source.PunchHost,
        PunchPort = source.PunchPort,
        RelayHost = source.RelayHost,
        RelayPort = source.RelayPort,
        AuthUseTls = tls ?? source.AuthUseTls,
        AuthCertSha256Pins = pins ?? source.AuthCertSha256Pins,
        PunchSigningPublicKeys = source.PunchSigningPublicKeys,
        RequireE2E = source.RequireE2E,
    };

    private static async Task ExchangeWithNegotiatorAsync(
        string checkName,
        ServerEndpoints endpoints,
        string hostId,
        string hostSecret,
        DeviceIdentity hostIdentity,
        string clientId,
        string clientSecret,
        DeviceIdentity clientIdentity,
        string? connectionPassword,
        bool? expectRelayLog,
        bool useNegotiator,
        List<(string Name, bool Ok, string? Detail)> checks,
        CancellationToken ct)
    {
        var hostLogs = new List<string>();
        var guestLogs = new List<string>();
        object sync = new();
        var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string> hostLog = msg =>
        {
            lock (sync) hostLogs.Add(msg);
            Console.WriteLine($"HOST_LOG[{checkName}] {msg}");
            if (msg.Contains("打洞注册成功"))
            {
                hostReady.TrySetResult();
            }
        };
        Action<string> guestLog = msg =>
        {
            lock (sync) guestLogs.Add(msg);
            Console.WriteLine($"GUEST_LOG[{checkName}] {msg}");
        };
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        localCts.CancelAfter(TimeSpan.FromSeconds(expectRelayLog == true ? 60 : 35));
        ArqConnection? hostConn = null;
        ArqConnection? guestConn = null;
        try
        {
            if (useNegotiator)
            {
                var hostNeg = new ConnectionNegotiator(endpoints, new TransportOptions(), hostLog, hostIdentity);
                var guestNeg = new ConnectionNegotiator(endpoints, new TransportOptions(), guestLog, clientIdentity);
                Task<ArqConnection> hostTask = hostNeg.AcceptAsync(hostId, hostSecret, localCts.Token);
                await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(12), localCts.Token).ConfigureAwait(false);
                guestConn = connectionPassword is null
                    ? await guestNeg.ConnectAsync(clientId, clientSecret, hostId, localCts.Token).ConfigureAwait(false)
                    : await guestNeg.ConnectAsync(clientId, clientSecret, hostId, connectionPassword, localCts.Token).ConfigureAwait(false);
                hostConn = await hostTask.WaitAsync(TimeSpan.FromSeconds(20), localCts.Token).ConfigureAwait(false);
            }
            else
            {
                // 强制中继路径：Punch 取 session + RelayDatagramLink + PPE1 握手 + ARQ
                var (h, g) = await RelayOnlyAsync(endpoints, hostId, hostSecret, hostIdentity, clientId, clientSecret, clientIdentity, hostLog, guestLog, localCts.Token).ConfigureAwait(false);
                hostConn = h;
                guestConn = g;
            }
            Console.WriteLine($"[{checkName}] CONNECTED host={hostConn.IsConnected} guest={guestConn.IsConnected}");
            var hostCh = hostConn.GetChannel(MuxChannelIds.Control);
            var guestCh = guestConn.GetChannel(MuxChannelIds.Control);
            // 先小包往返（确认 ARQ 双向通路），再 20KB 大消息
            byte[] ping = Encoding.UTF8.GetBytes("LIVE_PING_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)));
            Task<byte[]?> pingRecv = hostCh.ReceiveAsync(localCts.Token).AsTask();
            await guestCh.SendAsync(ping, localCts.Token).ConfigureAwait(false);
            byte[]? pingBack = await pingRecv.WaitAsync(TimeSpan.FromSeconds(8), localCts.Token).ConfigureAwait(false);
            Console.WriteLine($"[{checkName}] PING_OK={pingBack is not null && pingBack.AsSpan().SequenceEqual(ping)} host_stats=msgsRecv:{hostConn.Stats.MessagesReceived},pktsR:{hostConn.Stats.PacketsReceived},pktsS:{hostConn.Stats.PacketsSent},retrans:{hostConn.Stats.Retransmits} guest_stats=msgsSent:{guestConn.Stats.MessagesSent},pktsR:{guestConn.Stats.PacketsReceived},pktsS:{guestConn.Stats.PacketsSent},retrans:{guestConn.Stats.Retransmits}");

            byte[] payload = Encoding.UTF8.GetBytes("LIVE_E2E_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)));
            // 强制中继：发送 200KB 大帧模拟 2560×1600 关键帧经中继分片/重组（frp 有效带宽约 0.5 Mbps），验证大帧首帧链路不超时
            int payloadSize = expectRelayLog == true ? 200_000 : 20_000;
            byte[] payloadFull = new byte[payloadSize];
            payload.CopyTo(payloadFull, 0);
            RandomNumberGenerator.Fill(payloadFull.AsSpan(payload.Length));
            Task<byte[]?> recvTask = hostCh.ReceiveAsync(localCts.Token).AsTask();
            var largeSw = System.Diagnostics.Stopwatch.StartNew();
            await guestCh.SendAsync(payloadFull, localCts.Token).ConfigureAwait(false);
            byte[]? received = await recvTask.WaitAsync(TimeSpan.FromSeconds(expectRelayLog == true ? 45 : 20), localCts.Token).ConfigureAwait(false);
            largeSw.Stop();
            bool payloadOk = received is not null && received.AsSpan().SequenceEqual(payloadFull);
            Console.WriteLine($"[{checkName}] LARGE_FRAME bytes={payloadSize} elapsed_ms={largeSw.ElapsedMilliseconds} ok={payloadOk}");
            lock (sync)
            {
                bool hostPpe1 = hostLogs.Any(m => m.Contains("PPE1 握手成功"));
                bool guestPpe1 = guestLogs.Any(m => m.Contains("PPE1 握手成功"));
                bool hostDirect = hostLogs.Any(m => m.Contains("PPE1 握手成功（直连）"));
                bool guestDirect = guestLogs.Any(m => m.Contains("PPE1 握手成功（直连）"));
                bool hostRelay = hostLogs.Any(m => m.Contains("PPE1 握手成功（中继）"));
                bool guestRelay = guestLogs.Any(m => m.Contains("PPE1 握手成功（中继）"));
                bool pathOk = expectRelayLog is null
                    ? (hostDirect || hostRelay) && (guestDirect || guestRelay)
                    : expectRelayLog.Value
                        ? hostRelay && guestRelay
                        : hostDirect && guestDirect;
                string path = hostDirect && guestDirect ? "direct" : (hostRelay && guestRelay ? "relay" : "mixed/unknown");
                checks.Add((checkName, payloadOk && hostPpe1 && guestPpe1 && pathOk,
                    $"payload_ok={payloadOk} bytes={payloadSize} elapsed_ms={largeSw.ElapsedMilliseconds} path={path} host_ppe1={hostPpe1} guest_ppe1={guestPpe1}"));
                Console.WriteLine($"[{(payloadOk && hostPpe1 && guestPpe1 && pathOk ? "PASS" : "FAIL")}] {checkName} (payload_ok={payloadOk} bytes={payloadSize} elapsed_ms={largeSw.ElapsedMilliseconds} path={path} host_ppe1={hostPpe1} guest_ppe1={guestPpe1})");
            }
        }
        catch (Exception ex)
        {
            string detail = $"{ex.GetType().Name}: {ex.Message}";
            if (hostConn is not null)
            {
                try
                {
                    var hs = hostConn.Stats;
                    var gs = guestConn?.Stats;
                    detail += $" | host(connected={hs.Connected},sent={hs.PacketsSent},recv={hs.PacketsReceived},retrans={hs.Retransmits},timeouts={hs.Timeouts},invalid={hs.InvalidPackets},msgsR={hs.MessagesReceived})";
                    if (gs is not null)
                    {
                        detail += $" guest(connected={gs.Connected},sent={gs.PacketsSent},recv={gs.PacketsReceived},retrans={gs.Retransmits},timeouts={gs.Timeouts},invalid={gs.InvalidPackets},msgsS={gs.MessagesSent})";
                    }
                }
                catch
                {
                }
            }
            checks.Add((checkName, false, detail));
            Console.WriteLine($"[FAIL] {checkName} ({detail})");
            localCts.Cancel();
        }
        finally
        {
            if (guestConn is not null)
            {
                await guestConn.DisposeAsync().ConfigureAwait(false);
            }
            if (hostConn is not null)
            {
                await hostConn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<(ArqConnection Host, ArqConnection Guest)> RelayOnlyAsync(
        ServerEndpoints endpoints,
        string hostId,
        string hostSecret,
        DeviceIdentity hostIdentity,
        string guestId,
        string guestSecret,
        DeviceIdentity guestIdentity,
        Action<string> hostLog,
        Action<string> guestLog,
        CancellationToken ct)
    {
        var hostLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0));
        var guestLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0));
        var hostPunch = new PunchClient(hostLink, endpoints, hostId, hostSecret, hostIdentity.PublicKeyBase64Url);
        var guestPunch = new PunchClient(guestLink, endpoints, guestId, guestSecret, guestIdentity.PublicKeyBase64Url);
        bool hostLinkOwnedByRelay = false;
        bool guestLinkOwnedByRelay = false;
        try
        {
            var hReg = await hostPunch.RegisterAsync(ct).ConfigureAwait(false);
            hostLog($"[negotiate] 打洞注册成功 observed={hReg.Observed} device={hostId}");
            var gReg = await guestPunch.RegisterAsync(ct).ConfigureAwait(false);
            guestLog($"[negotiate] 打洞注册成功 observed={gReg.Observed} device={guestId}");
            Task<PunchOffer> hostWaitTask = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(20), ct);
            PunchOffer guestOffer = await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            PunchOffer hostOffer = await hostWaitTask.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            await hostPunch.DetachLinkAsync().ConfigureAwait(false);
            await guestPunch.DetachLinkAsync().ConfigureAwait(false);
            await hostPunch.DisposeAsync().ConfigureAwait(false);
            await guestPunch.DisposeAsync().ConfigureAwait(false);
            hostLog($"[negotiate] 强制中继 {hostOffer.RelayEndPoint} session={hostOffer.Session}");
            guestLog($"[negotiate] 强制中继 {guestOffer.RelayEndPoint} session={guestOffer.Session}");
            var hostRelay = new RelayDatagramLink(hostLink, hostOffer.RelayEndPoint, hostOffer.Session, hostId, ownsInner: true);
            hostLinkOwnedByRelay = true;
            var guestRelay = new RelayDatagramLink(guestLink, guestOffer.RelayEndPoint, guestOffer.Session, guestId, ownsInner: true);
            guestLinkOwnedByRelay = true;
            await hostRelay.WaitReadyAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            await guestRelay.WaitReadyAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            hostLog($"[negotiate] 中继会话就绪 {hostOffer.RelayEndPoint} session={hostOffer.Session}");
            guestLog($"[negotiate] 中继会话就绪 {guestOffer.RelayEndPoint} session={guestOffer.Session}");

            var hostParams = new Ppe1Parameters
            {
                Session = hostOffer.Session,
                LocalDeviceId = hostId,
                PeerDeviceId = guestId,
                Identity = hostIdentity,
                ExpectedPeerIdentityBase64Url = guestIdentity.PublicKeyBase64Url,
                IsInitiator = false,
                TimeoutMs = 5000,
            };
            var guestParams = new Ppe1Parameters
            {
                Session = guestOffer.Session,
                LocalDeviceId = guestId,
                PeerDeviceId = hostId,
                Identity = guestIdentity,
                ExpectedPeerIdentityBase64Url = hostIdentity.PublicKeyBase64Url,
                IsInitiator = true,
                TimeoutMs = 5000,
            };
            Task<Ppe1Session> hostPpe1Task = Ppe1Handshake.RunResponderAsync(hostRelay, hostParams, ct);
            Ppe1Session guestSession = await Ppe1Handshake.RunInitiatorAsync(guestRelay, guestParams, ct).ConfigureAwait(false);
            Ppe1Session hostSession = await hostPpe1Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            hostLog($"[negotiate] PPE1 握手成功（中继），对端身份指纹={hostSession.PeerIdentityFingerprint[..16]}…");
            guestLog($"[negotiate] PPE1 握手成功（中继），对端身份指纹={guestSession.PeerIdentityFingerprint[..16]}…");

            var hostEncrypted = new EncryptedDatagramLink(hostRelay, hostSession, ownsInner: true);
            var guestEncrypted = new EncryptedDatagramLink(guestRelay, guestSession, ownsInner: true);
            var arqOptions = new TransportOptions { ConnectTimeoutMs = 8000 };
            Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(hostEncrypted, arqOptions, ct);
            ArqConnection guestConn = await ArqConnection.ConnectAsync(guestEncrypted, arqOptions, ct).ConfigureAwait(false);
            ArqConnection hostConn = await acceptTask.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            return (hostConn, guestConn);
        }
        catch
        {
            if (!hostLinkOwnedByRelay)
            {
                try { await hostPunch.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await hostLink.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (!guestLinkOwnedByRelay)
            {
                try { await guestPunch.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await guestLink.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            throw;
        }
    }
}
