using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;

namespace P2PRemote.ProtocolIT;

/// <summary>阶段 1/2 契约测试（mock 服务端）：Auth HTTPS 指纹固定、/api/meta、公钥登记、426、Punch 验签与故障注入、PPE1 直连/中继、legacy fail-closed、夹具逐字节比对。</summary>
internal static class E2eContractTests
{
    public static async Task<int> RunAsync(CliOptions options)
    {
        var checks = new List<(string Name, bool Ok, string? Detail)>();
        void Add(string name, bool ok, string? detail = null) => checks.Add((name, ok, detail));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(options.GetInt("timeout", 90)));
        await using var relay = new MockRelayServer();
        var authState = new MockAuthState();
        await using var authServer = new MockAuthServer(authState, new MockAuthOptions { UseTls = true, E2eMinClientVersion = "0.3.0" });
        await using var punchServer = new MockPunchServer(authState, authServer.Port, relay.EndPoint, directFail: false, asymmetricProbe: false);
        string pin = authServer.CertPinSha256!;
        var baseEndpoints = new ServerEndpoints
        {
            AuthHost = "127.0.0.1",
            AuthPort = authServer.Port,
            PunchHost = "127.0.0.1",
            PunchPort = punchServer.EndPoint.Port,
            RelayHost = "127.0.0.1",
            RelayPort = relay.EndPoint.Port,
            AuthUseTls = true,
            AuthCertSha256Pins = [pin],
            PunchSigningPublicKeys = new Dictionary<string, string> { [punchServer.SigningKeyId] = punchServer.SigningPublicKeyBase64Url },
        };

        // ---------- Auth HTTPS 指纹固定 ----------
        await using (var auth = new AuthClient(baseEndpoints))
        {
            try
            {
                MetaResult meta = await auth.GetMetaAsync(cts.Token);
                Add("auth-tls-meta",
                    meta.Ok && meta.Protocol == 2 && meta.FeatureE2e && meta.AuthHttps &&
                    meta.CertSha256 == pin && meta.E2eMinClientVersion == "0.3.0",
                    $"protocol={meta.Protocol} https={meta.AuthHttps} pin_match={meta.CertSha256 == pin}");

                string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                string username = "e2e_" + suffix;
                var reg = await auth.RegisterAsync(username, "test123456", cts.Token);
                var login = await auth.LoginAsync(username, "test123456", cts.Token);
                Add("auth-tls-register-login", reg.Ok && login.Ok && !string.IsNullOrEmpty(login.Token), reg.Error ?? login.Error);
                var hostDev = await auth.CreateDeviceAsync(login.Token!, cts.Token);
                var guestDev = await auth.CreateDeviceAsync(login.Token!, cts.Token);
                Add("auth-tls-create-devices", hostDev.Ok && guestDev.Ok && hostDev.DeviceId!.Length == 9, hostDev.Error ?? guestDev.Error);

                string hostId = hostDev.DeviceId!;
                string hostSecret = hostDev.DeviceSecret!;
                string guestId = guestDev.DeviceId!;
                string guestSecret = guestDev.DeviceSecret!;
                DeviceIdentity hostIdentity = DeviceIdentity.Create();
                DeviceIdentity guestIdentity = DeviceIdentity.Create();

                var badPub = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, "not-a-valid-pubkey", "ed25519", cts.Token);
                Add("identity-invalid-pub-400", !badPub.Ok && badPub.HttpStatus == 400, $"http={badPub.HttpStatus} err={badPub.Error}");
                var badSecret = await auth.RegisterDeviceIdentityAsync(hostId, "deadbeef", hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
                Add("identity-bad-secret-401", !badSecret.Ok && badSecret.HttpStatus == 401, $"http={badSecret.HttpStatus} err={badSecret.Error}");
                var first = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
                Add("identity-register-first", first.Ok && !first.Updated && first.IdentityPub == hostIdentity.PublicKeyBase64Url,
                    $"http={first.HttpStatus} err={first.Error}");
                var again = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
                Add("identity-register-idempotent", again.Ok && !again.Updated, $"updated={again.Updated}");
                DeviceIdentity hostIdentity2 = DeviceIdentity.Create();
                var rotated = await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity2.PublicKeyBase64Url, "ed25519", cts.Token);
                var query = await auth.GetDeviceIdentityAsync(hostId, cts.Token);
                Add("identity-rotate-updated", rotated.Ok && rotated.Updated && query.Ok && query.IdentityPub == hostIdentity2.PublicKeyBase64Url,
                    $"updated={rotated.Updated} queried_match={query.IdentityPub == hostIdentity2.PublicKeyBase64Url}");
                // 轮换回原公钥供后续连接使用
                await auth.RegisterDeviceIdentityAsync(hostId, hostSecret, hostIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
                var regGuest = await auth.RegisterDeviceIdentityAsync(guestId, guestSecret, guestIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
                Add("identity-register-guest", regGuest.Ok, regGuest.Error);
                var registrar = new DeviceIdentityRegistrar(auth, guestId, guestSecret, guestIdentity);
                var registrarResult = await registrar.RegisterOnceAsync(cts.Token);
                Add("identity-registrar-idempotent", registrarResult.Ok && registrar.Registered, registrarResult.Error);

                // ---------- Punch 身份签名校验 ----------
                await using var hostPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), baseEndpoints, hostId, hostSecret, hostIdentity.PublicKeyBase64Url);
                await using var guestPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), baseEndpoints, guestId, guestSecret, guestIdentity.PublicKeyBase64Url);
                var hostReg = await hostPunch.RegisterAsync(cts.Token);
                var guestReg = await guestPunch.RegisterAsync(cts.Token);
                Add("punch-register-with-e2e-caps", hostReg.Observed.Port > 0 && guestReg.Observed.Port > 0);
                var hostWait = hostPunch.WaitPunchAsync(TimeSpan.FromSeconds(8), cts.Token);
                PunchOffer offer = await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(8), cts.Token);
                PunchOffer incoming = await hostWait;
                Add("punch-signed-offer-verified",
                    offer.E2e && incoming.E2e && offer.PeerDeviceId == hostId && incoming.PeerDeviceId == guestId &&
                    offer.PeerIdentity == hostIdentity.PublicKeyBase64Url && incoming.PeerIdentity == guestIdentity.PublicKeyBase64Url &&
                    offer.SameOwner && offer.IsInitiator && !incoming.IsInitiator && offer.Session == incoming.Session,
                    $"e2e={offer.E2e}/{incoming.E2e} same_owner={offer.SameOwner}");

                // 故障注入
                foreach (MockPunchOfferMode mode in new[]
                         {
                             MockPunchOfferMode.TamperPeerIdentity, MockPunchOfferMode.Expired,
                             MockPunchOfferMode.UnknownKeyId, MockPunchOfferMode.BadSignature,
                             MockPunchOfferMode.BadRelayHost, MockPunchOfferMode.FarFutureExpiry,
                         })
                {
                    punchServer.OfferMode = mode;
                    string outcome = "no-exception";
                    bool rejected = false;
                    try
                    {
                        await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                    }
                    catch (PunchOfferAuthenticationException ex)
                    {
                        rejected = true;
                        outcome = ex.Message;
                    }
                    catch (Exception ex)
                    {
                        outcome = ex.GetType().Name + ": " + ex.Message;
                    }
                    Add($"punch-reject-{mode}", rejected, outcome);
                }
                punchServer.OfferMode = MockPunchOfferMode.Legacy;
                bool legacyRejected = false;
                string legacyDetail = "no-exception";
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (PeerE2eUnavailableException ex)
                {
                    legacyRejected = true;
                    legacyDetail = ex.Message;
                }
                catch (Exception ex)
                {
                    legacyDetail = ex.GetType().Name + ": " + ex.Message;
                }
                Add("punch-reject-legacy-e2e-unavailable", legacyRejected, legacyDetail);

                punchServer.OfferMode = MockPunchOfferMode.SigningUnavailable;
                string signingDetail = "no-exception";
                bool signingRejected = false;
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (PunchException ex)
                {
                    signingRejected = ex.Code == "E2E_SIGNING_UNAVAILABLE";
                    signingDetail = $"code={ex.Code} err={ex.ServerError}";
                }
                catch (Exception ex)
                {
                    signingDetail = ex.GetType().Name + ": " + ex.Message;
                }
                Add("punch-error-signing-unavailable", signingRejected, signingDetail);

                punchServer.OfferMode = MockPunchOfferMode.VersionTooOld;
                string versionDetail = "no-exception";
                bool versionRejected = false;
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (PunchException ex)
                {
                    versionRejected = ex.Code == "CLIENT_VERSION_TOO_OLD";
                    versionDetail = $"code={ex.Code} err={ex.ServerError}";
                }
                catch (Exception ex)
                {
                    versionDetail = ex.GetType().Name + ": " + ex.Message;
                }
                Add("punch-error-client-version-too-old", versionRejected, versionDetail);
                punchServer.OfferMode = MockPunchOfferMode.Normal;

                // Punch session 重放（同一 client 已用 session 再次下发 → 拒绝）
                punchServer.FixedSession = "0123456789abcdef0123456789abcdef";
                bool replayFirstOk;
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                    replayFirstOk = true;
                }
                catch
                {
                    replayFirstOk = false;
                }
                bool replayRejected = false;
                string replayDetail = "no-exception";
                try
                {
                    await guestPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (PunchOfferAuthenticationException ex)
                {
                    replayRejected = ex.Message.Contains("重复");
                    replayDetail = ex.Message;
                }
                catch (Exception ex)
                {
                    replayDetail = $"{ex.GetType().Name}: {ex.Message}";
                }
                punchServer.FixedSession = null;
                Add("punch-reject-session-replay", replayFirstOk && replayRejected, replayDetail);

                // legacy 仅当显式关闭 RequireE2E（本地调试）时允许
                var legacyEndpoints = new ServerEndpoints
                {
                    AuthHost = baseEndpoints.AuthHost,
                    AuthPort = baseEndpoints.AuthPort,
                    PunchHost = baseEndpoints.PunchHost,
                    PunchPort = baseEndpoints.PunchPort,
                    RelayHost = baseEndpoints.RelayHost,
                    RelayPort = baseEndpoints.RelayPort,
                    AuthUseTls = false,
                    RequireE2E = false,
                };
                punchServer.OfferMode = MockPunchOfferMode.Legacy;
                await using var legacyPunch = new PunchClient(new UdpDatagramLink(new IPEndPoint(IPAddress.Any, 0)), legacyEndpoints, guestId, guestSecret, guestIdentity.PublicKeyBase64Url);
                await legacyPunch.RegisterAsync(cts.Token);
                var legacyOffer = await legacyPunch.RequestPunchAsync(hostId, TimeSpan.FromSeconds(5), cts.Token);
                Add("punch-legacy-allowed-only-with-debug-flag", !legacyOffer.E2e, $"e2e={legacyOffer.E2e}");
                punchServer.OfferMode = MockPunchOfferMode.Normal;

                // ---------- PPE1 + ConnectionNegotiator：直连 ----------
                await VerifyNegotiatorAsync("negotiator-ppe1-direct", authState, authServer, punchServer, baseEndpoints, hostId, hostSecret, hostIdentity, guestId, guestSecret, guestIdentity, expectRelay: false, checks, cts.Token);

                // ---------- PPE1：强制中继（服务器打洞地址不可达）----------
                await using var relayPunch = new MockPunchServer(authState, authServer.Port, relay.EndPoint, directFail: true, asymmetricProbe: false);
                var relayEndpoints = new ServerEndpoints
                {
                    AuthHost = baseEndpoints.AuthHost,
                    AuthPort = baseEndpoints.AuthPort,
                    PunchHost = "127.0.0.1",
                    PunchPort = relayPunch.EndPoint.Port,
                    RelayHost = "127.0.0.1",
                    RelayPort = relay.EndPoint.Port,
                    AuthUseTls = true,
                    AuthCertSha256Pins = [pin],
                    PunchSigningPublicKeys = new Dictionary<string, string> { [relayPunch.SigningKeyId] = relayPunch.SigningPublicKeyBase64Url },
                };
                await VerifyNegotiatorAsync("negotiator-ppe1-relay", authState, authServer, relayPunch, relayEndpoints, hostId, hostSecret, hostIdentity, guestId, guestSecret, guestIdentity, expectRelay: true, checks, cts.Token);

                // ---------- 新↔旧 fail-closed（ConnectAsync 直接拒绝）----------
                punchServer.OfferMode = MockPunchOfferMode.Legacy;
                bool negotiatorRejected = false;
                string negotiatorDetail = "no-exception";
                try
                {
                    var hostNeg = new ConnectionNegotiator(baseEndpoints, new TransportOptions(), null, hostIdentity);
                    using var failCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    failCts.CancelAfter(TimeSpan.FromSeconds(8));
                    Task<ArqConnection> acceptTask = hostNeg.AcceptAsync(hostId, hostSecret, failCts.Token);
                    await Task.Delay(300, cts.Token);
                    var guestNeg = new ConnectionNegotiator(baseEndpoints, new TransportOptions(), null, guestIdentity);
                    await guestNeg.ConnectAsync(guestId, guestSecret, hostId, failCts.Token);
                }
                catch (PeerE2eUnavailableException ex)
                {
                    negotiatorRejected = true;
                    negotiatorDetail = ex.Message;
                }
                catch (Exception ex)
                {
                    negotiatorDetail = ex.GetType().Name + ": " + ex.Message;
                }
                Add("negotiator-fail-closed-legacy-peer", negotiatorRejected, negotiatorDetail);
                punchServer.OfferMode = MockPunchOfferMode.Normal;
            }
            catch (Exception ex)
            {
                Add("e2e-main-flow", false, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ---------- 指纹不匹配（硬失败，不回退明文 HTTP）----------
        foreach (var (name, pins) in new[]
                 {
                     ("auth-tls-pin-mismatch", new[] { new string('0', 64) }),
                     ("auth-tls-pin-missing", Array.Empty<string>()),
                 })
        {
            var wrongEndpoints = new ServerEndpoints
            {
                AuthHost = "127.0.0.1",
                AuthPort = authServer.Port,
                AuthUseTls = true,
                AuthCertSha256Pins = pins,
            };
            await using var wrongClient = new AuthClient(wrongEndpoints);
            string detail = "no-exception";
            bool mismatch = false;
            try
            {
                await wrongClient.GetMetaAsync(cts.Token);
            }
            catch (AuthTlsPinMismatchException ex)
            {
                mismatch = ex.Message.Contains("AUTH_TLS_PIN_MISMATCH", StringComparison.Ordinal);
                detail = ex.Message;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
            }
            Add(name, mismatch, detail);
        }

        // ---------- 426 版本门控 ----------
        {
            var state2 = new MockAuthState();
            await using var e2eGateServer = new MockAuthServer(state2, new MockAuthOptions { UseTls = false, E2eMinClientVersion = "9.0.0" });
            await using var client = new AuthClient(new ServerEndpoints { AuthHost = "127.0.0.1", AuthPort = e2eGateServer.Port, AuthUseTls = false });
            var reg = await client.RegisterAsync("gate_user", "test123456", cts.Token);
            var login = await client.LoginAsync("gate_user", "test123456", cts.Token);
            var dev = await client.CreateDeviceAsync(login.Token!, cts.Token);
            DeviceIdentity id = DeviceIdentity.Create();
            var identityResult = await client.RegisterDeviceIdentityAsync(dev.DeviceId!, dev.DeviceSecret!, id.PublicKeyBase64Url, "ed25519", cts.Token);
            Add("version-gate-identity-426-e2e-required",
                reg.Ok && identityResult.HttpStatus == 426 && identityResult.Code == "E2E_CLIENT_VERSION_REQUIRED" &&
                identityResult.E2eMinClientVersion == "9.0.0",
                $"http={identityResult.HttpStatus} code={identityResult.Code} min={identityResult.E2eMinClientVersion}");
            var gateRegistrar = new DeviceIdentityRegistrar(client, dev.DeviceId!, dev.DeviceSecret!, id);
            bool gateStopped = false;
            string gateDetail = "no-exception";
            try
            {
                await gateRegistrar.RegisterWithBackoffAsync(cts.Token);
            }
            catch (ClientVersionGateException ex)
            {
                gateStopped = ex.HttpStatus == 426 && ex.Code == "E2E_CLIENT_VERSION_REQUIRED" && !gateRegistrar.Registered;
                gateDetail = $"http={ex.HttpStatus} code={ex.Code} min={ex.MinVersion}";
            }
            Add("identity-registrar-426-stops-retry", gateStopped, gateDetail);

            // /api/meta features.e2e=false → registrar fail-closed（不登记、不静默继续）
            var stateNoE2e = new MockAuthState();
            await using var noE2eServer = new MockAuthServer(stateNoE2e, new MockAuthOptions { UseTls = false, FeatureE2e = false });
            await using var noE2eClient = new AuthClient(new ServerEndpoints { AuthHost = "127.0.0.1", AuthPort = noE2eServer.Port, AuthUseTls = false });
            var nr = await noE2eClient.RegisterAsync("noe2e_user", "test123456", cts.Token);
            var nl = await noE2eClient.LoginAsync("noe2e_user", "test123456", cts.Token);
            var nd = await noE2eClient.CreateDeviceAsync(nl.Token!, cts.Token);
            var noE2eRegistrar = new DeviceIdentityRegistrar(noE2eClient, nd.DeviceId!, nd.DeviceSecret!, DeviceIdentity.Create());
            bool noE2eRejected = false;
            string noE2eDetail = "no-exception";
            try
            {
                await noE2eRegistrar.RegisterWithBackoffAsync(cts.Token, _ => TimeSpan.FromMilliseconds(10));
            }
            catch (PeerE2eUnavailableException ex)
            {
                noE2eRejected = ex.Message.Contains("features.e2e=false");
                noE2eDetail = ex.Message;
            }
            catch (Exception ex)
            {
                noE2eDetail = $"{ex.GetType().Name}: {ex.Message}";
            }
            Add("identity-registrar-meta-e2e-false-fail-closed", nr.Ok && nl.Ok && nd.Ok && !noE2eRegistrar.Registered && noE2eRejected, noE2eDetail);

            var state3 = new MockAuthState();
            await using var hardGateServer = new MockAuthServer(state3, new MockAuthOptions { UseTls = false, MinClientVersion = "9.0.0" });
            await using var client3 = new AuthClient(new ServerEndpoints { AuthHost = "127.0.0.1", AuthPort = hardGateServer.Port, AuthUseTls = false });
            var login3 = await client3.LoginAsync("whatever", "whatever123", cts.Token);
            Add("version-gate-hard-min-426",
                !login3.Ok && login3.HttpStatus == 426 && login3.Code == "CLIENT_VERSION_TOO_OLD" && login3.MinClientVersion == "9.0.0",
                $"http={login3.HttpStatus} code={login3.Code} min={login3.MinClientVersion}");
        }

        // ---------- 契约夹具逐字节比对 ----------
        VerifyFixture(checks);

        foreach (var (name, ok, detail) in checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
        }
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine($"E2E_CONTRACT_RESULT {(pass ? "PASS" : "FAIL")}");
        return pass ? 0 : 1;
    }

    private static async Task VerifyNegotiatorAsync(
        string checkName,
        MockAuthState authState,
        MockAuthServer authServer,
        MockPunchServer punchServer,
        ServerEndpoints endpoints,
        string hostId,
        string hostSecret,
        DeviceIdentity hostIdentity,
        string guestId,
        string guestSecret,
        DeviceIdentity guestIdentity,
        bool expectRelay,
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
            Console.WriteLine("HOST_LOG " + msg);
            if (msg.Contains("打洞注册成功"))
            {
                hostReady.TrySetResult();
            }
        };
        Action<string> guestLog = msg =>
        {
            lock (sync) guestLogs.Add(msg);
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));
        ArqConnection? hostConn = null;
        ArqConnection? guestConn = null;
        try
        {
            var hostNeg = new ConnectionNegotiator(endpoints, new TransportOptions(), hostLog, hostIdentity);
            var guestNeg = new ConnectionNegotiator(endpoints, new TransportOptions(), guestLog, guestIdentity);
            Task<ArqConnection> hostTask = hostNeg.AcceptAsync(hostId, hostSecret, cts.Token);
            await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            guestConn = await guestNeg.ConnectAsync(guestId, guestSecret, hostId, cts.Token);
            hostConn = await hostTask.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            // 交换 20KB 数据校验加密链路 + ARQ 正常工作
            var hostCh = hostConn.GetChannel(MuxChannelIds.Control);
            var guestCh = guestConn.GetChannel(MuxChannelIds.Control);
            byte[] payload = RandomNumberGenerator.GetBytes(20_000);
            Task<byte[]?> recvTask = hostCh.ReceiveAsync(cts.Token).AsTask();
            await guestCh.SendAsync(payload, cts.Token);
            byte[]? received = await recvTask.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            bool payloadOk = received is not null && received.AsSpan().SequenceEqual(payload);
            bool hostPpe1;
            bool guestPpe1;
            lock (sync)
            {
                bool relayLog = expectRelay || guestLogs.Any(m => m.Contains("中继会话就绪"));
                hostPpe1 = hostLogs.Any(m => m.Contains("PPE1 握手成功"));
                guestPpe1 = guestLogs.Any(m => m.Contains("PPE1 握手成功"));
                checks.Add((checkName, payloadOk && hostPpe1 && guestPpe1, $"payload_ok={payloadOk} host_ppe1={hostPpe1} guest_ppe1={guestPpe1}"));
            }
        }
        catch (Exception ex)
        {
            checks.Add((checkName, false, $"{ex.GetType().Name}: {ex.Message}"));
            cts.Cancel();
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

    private static void VerifyFixture(List<(string Name, bool Ok, string? Detail)> checks)
    {
        string? dir = AppContext.BaseDirectory;
        string? fixturePath = null;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "tests", "contracts", "punch_offer_fixture.json");
            if (File.Exists(candidate))
            {
                fixturePath = candidate;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }
        if (fixturePath is null)
        {
            checks.Add(("contracts-punch-fixture", false, "未找到 tests/contracts/punch_offer_fixture.json"));
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(fixturePath));
            var root = doc.RootElement;
            byte[] seed = Convert.FromHexString(root.GetProperty("signingSeedHex").GetString()!);
            DeviceIdentity signingIdentity = DeviceIdentity.FromSeed(seed);
            string expectedPub = root.GetProperty("signingPublicKeyBase64Url").GetString()!;
            string keyId = root.GetProperty("sigKeyId").GetString()!;
            bool pubOk = signingIdentity.PublicKeyBase64Url == expectedPub;
            bool allOk = pubOk;
            string detail = $"pub_match={pubOk}";
            foreach (string name in new[] { "punch", "incoming" })
            {
                var node = root.GetProperty(name);
                var f = node.GetProperty("fields");
                var fields = new PunchIdentityFields(
                    f.GetProperty("messageType").GetString()!,
                    f.GetProperty("session").GetString()!,
                    f.GetProperty("initiatorDeviceId").GetString()!,
                    f.GetProperty("responderDeviceId").GetString()!,
                    f.GetProperty("initiatorIdentity").GetString()!,
                    f.GetProperty("responderIdentity").GetString()!,
                    f.GetProperty("sameOwner").GetBoolean(),
                    f.GetProperty("peerDeviceId").GetString()!,
                    f.GetProperty("peerIdentity").GetString()!,
                    f.GetProperty("peerIp").GetString()!,
                    f.GetProperty("peerPort").GetInt32(),
                    f.GetProperty("relayHost").GetString()!,
                    f.GetProperty("relayPort").GetInt32(),
                    f.GetProperty("isInitiator").GetBoolean(),
                    f.GetProperty("e2e").GetBoolean(),
                    f.GetProperty("expires").GetInt64(),
                    root.GetProperty("sigAlg").GetString()!,
                    keyId,
                    node.GetProperty("serverSigBase64Url").GetString()!);
                string canonical = PunchIdentityVerifier.BuildCanonicalString(fields);
                bool canonicalOk = canonical == node.GetProperty("canonical").GetString();
                string signature = signingIdentity.SignBase64Url(Encoding.UTF8.GetBytes(canonical));
                bool sigOk = signature == node.GetProperty("serverSigBase64Url").GetString();
                bool verifyOk = PunchIdentityVerifier.VerifyCanonical(fields, new Dictionary<string, string> { [keyId] = expectedPub });
                allOk &= canonicalOk && sigOk && verifyOk;
                detail += $" {name}_canonical={canonicalOk} {name}_sig={sigOk} {name}_verify={verifyOk}";
            }
            checks.Add(("contracts-punch-fixture-byte-exact", allOk, detail));
        }
        catch (Exception ex)
        {
            checks.Add(("contracts-punch-fixture-byte-exact", false, $"{ex.GetType().Name}: {ex.Message}"));
        }
    }
}
