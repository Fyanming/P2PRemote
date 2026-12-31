using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
using P2PRemote.Session.Punch;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.ProtocolIT;

/// <summary>
/// HostAgent 全链路联调（本地协议桩 + 合成视频）：同账号免密 / 跨账号设备码+密码 /
/// Ask 接受与拒绝 / Off / LAN 同账号 token 准入，以及视频、剪贴板、文件、端口映射、输入、显示控制。
/// </summary>
internal static class AgentE2E
{
    private const string HostClipboardText = "host-e2e-clipboard";

    public static async Task<int> RunAsync()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var checks = new List<(string Name, bool Ok, string? Detail)>();
        void Check(string name, bool ok, string? detail = null) => checks.Add((name, ok, detail));

        string tempDir = Path.Combine(Path.GetTempPath(), "p2p-agent-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var authState = new MockAuthState();
        await using var relay = new MockRelayServer();
        await using var auth = new MockAuthServer(authState);
        await using var punch = new MockPunchServer(authState, auth.Port, relay.EndPoint, directFail: false, asymmetricProbe: false);
        var endpoints = new ServerEndpoints
        {
            AuthHost = "127.0.0.1",
            AuthPort = auth.Port,
            PunchHost = "127.0.0.1",
            PunchPort = punch.EndPoint.Port,
            RelayHost = "127.0.0.1",
            RelayPort = relay.EndPoint.Port,
        };
        Console.WriteLine($"AGENT_E2E_ENDPOINTS auth=127.0.0.1:{auth.Port} punch={punch.EndPoint} relay={relay.EndPoint}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        HostAgent? agent = null;
        CancellationTokenSource? agentCts = null;
        Task? agentTask = null;
        var injector = new RecordingInputInjector();
        await using var echo = new EchoServer();
        string hostIdForUnregister = string.Empty;
        var logs = new List<string>();
        Action<string> log = msg =>
        {
            lock (logs)
            {
                logs.Add(msg);
            }
            Console.WriteLine("LOG " + msg);
        };

        try
        {
            // 准备账号与设备：host 账号含 host 设备 + 同账号 guest 设备；另建跨账号 guest。
            string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            const string accountPw = "test123456";
            string hostUser = "agent_host_" + suffix;
            string crossUser = "agent_guest_" + suffix;
            string hostPassword = "HostPass#2026";
            await using var authClient = new AuthClient(endpoints);
            AuthResult regHost = await authClient.RegisterAsync(hostUser, accountPw, cts.Token);
            AuthResult regGuest = await authClient.RegisterAsync(crossUser, accountPw, cts.Token);
            LoginResult loginHost = await authClient.LoginAsync(hostUser, accountPw, cts.Token);
            LoginResult loginCross = await authClient.LoginAsync(crossUser, accountPw, cts.Token);
            AuthResult hostDev = await authClient.CreateDeviceAsync(loginHost.Token!, cts.Token);
            AuthResult sameDev = await authClient.CreateDeviceAsync(loginHost.Token!, cts.Token);
            AuthResult crossDev = await authClient.CreateDeviceAsync(loginCross.Token!, cts.Token);
            Check("prepare-accounts-devices",
                regHost.Ok && regGuest.Ok && hostDev.Ok && sameDev.Ok && crossDev.Ok &&
                hostDev.DeviceId is { Length: 9 } && hostDev.DeviceSecret is { Length: 48 },
                hostDev.Error ?? sameDev.Error ?? crossDev.Error);
            if (checks[^1].Ok == false)
            {
                return Print(checks);
            }
            string hostId = hostDev.DeviceId!;
            hostIdForUnregister = hostId;
            string hostSecret = hostDev.DeviceSecret!;
            string sameGuestId = sameDev.DeviceId!;
            string sameGuestSecret = sameDev.DeviceSecret!;
            string crossGuestId = crossDev.DeviceId!;
            string crossGuestSecret = crossDev.DeviceSecret!;
            DevicePasswordResult pwSet = await authClient.SetDevicePasswordAsync(hostId, hostSecret, hostPassword, cts.Token);
            Check("host-password-set", pwSet.Ok, pwSet.Error);

            var store = new HostConfigStore(Path.Combine(tempDir, "host.json"));
            HostConfig config = new()
            {
                DeviceId = hostId,
                DeviceSecret = hostSecret,
                Username = hostUser,
                ConnectionPassword = hostPassword,
                DeviceName = "probe-host",
                AccessPolicy = "allow",
                ClipboardPolicy = "allow",
                FileTransferEnabled = true,
                FileTransferRoot = Path.Combine(tempDir, "files"),
                LanMode = "off",
                Fps = 30,
                BitRate = 2_000_000,
                AuthHost = endpoints.AuthHost,
                AuthPort = endpoints.AuthPort,
                PunchHost = endpoints.PunchHost,
                PunchPort = endpoints.PunchPort,
                RelayHost = endpoints.RelayHost,
                RelayPort = endpoints.RelayPort,
            };
            store.Save(config);
            bool approvalAllow = false;
            int approvalRequests = 0;
            var agentOptions = new HostAgentOptions
            {
                ConfigStore = store,
                Config = config,
                Endpoints = endpoints,
                Media = new SyntheticHostMediaFactory(injector),
                ApprovalCallback = (request, ct) =>
                {
                    Interlocked.Increment(ref approvalRequests);
                    log($"[ask] {request.Summary.Replace(Environment.NewLine, " | ")}");
                    return Task.FromResult(approvalAllow);
                },
                Log = log,
                PunchWaitTimeout = TimeSpan.FromSeconds(30),
                AcceptRetryDelay = TimeSpan.FromMilliseconds(300),
            };
            agent = new HostAgent(agentOptions);
            agentCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            agentTask = Task.Run(() => agent.RunAsync(agentCts.Token));
            bool listening = await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            Check("host-listening", listening, $"policy={agent.Status.Policy} err={agent.Status.LastError}");
            bool hostRegistered = await WaitForAsync(() => punch.GetDeviceEndpoint(hostId) is not null, TimeSpan.FromSeconds(4));
            Check("host-punch-registered", hostRegistered, $"endpoint={punch.GetDeviceEndpoint(hostId)}");
            IPEndPoint? hostEndpointBefore = punch.GetDeviceEndpoint(hostId);
            int hostRegisterBase = punch.GetRegisterCount(hostId);

            // 1) 同账号免密（WAN 打洞/中继自动选路）+ 全功能探针
            GuestConnect c1 = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, cts.Token, log);
            await using (ArqConnection conn = c1.Connection)
            {
                Check("same-account-connected", c1.Path is "direct" or "relay" && c1.SameOwner == true, $"path={c1.Path} same_owner={c1.SameOwner} auth={c1.AuthMode}");
                RemoteSessionProbeResult result = await RunProbeAsync(conn, sameGuestId, true, echo.Port, HostClipboardText, full: true, cts.Token);
                Check("same-account-full-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered} clipboard={result.ClipboardSent}/{result.ClipboardReceivedExpected} file={result.FileRoundTripOk} port={result.PortMappingOk} input={result.InputEventsSent} display={result.DisplayStateOk}");
                Check("incoming-delivered-to-registered-endpoint",
                    hostEndpointBefore is not null && hostEndpointBefore.Equals(punch.GetLastIncomingEndpoint(hostId)),
                    $"registered={hostEndpointBefore} incoming={punch.GetLastIncomingEndpoint(hostId)}");
                // 会话保持 >1 个心跳周期：验证会话期间持续心跳、不重新注册、端点不变（单 socket 常驻）。
                int heartbeatsBefore = punch.GetHeartbeatCount(hostId);
                await Task.Delay(6_200, cts.Token);
                Check("heartbeat-during-session", punch.GetHeartbeatCount(hostId) > heartbeatsBefore,
                    $"before={heartbeatsBefore} after={punch.GetHeartbeatCount(hostId)}");
                Check("single-socket-endpoint-stable",
                    punch.GetRegisterCount(hostId) == hostRegisterBase &&
                    hostEndpointBefore is not null && hostEndpointBefore.Equals(punch.GetDeviceEndpoint(hostId)),
                    $"registers={hostRegisterBase}->{punch.GetRegisterCount(hostId)} endpoint={hostEndpointBefore}->{punch.GetDeviceEndpoint(hostId)}");
                await conn.DisposeAsync();
                Check("host-session-completed", await WaitListeningAsync(agent, TimeSpan.FromSeconds(8)), $"sessions={agent.Status.SessionsServed}");
                Check("host-input-received", injector.Count >= 6, $"injector={injector.Count}");
                Check("host-clipboard-received", FakeClipboardBridge.ReceivedCount > 0, $"received={FakeClipboardBridge.ReceivedCount}");
            }

            // 1.5) 强制待更新：拒绝新入站并返回 errorCode=host_updating；解除后可重新连接
            agent.SetForcedUpdatePending(true);
            GuestConnect cUpdating = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, cts.Token, log);
            await using (ArqConnection updatingConn = cUpdating.Connection)
            {
                var updatingControl = new ControlChannel(updatingConn);
                ControlMessage? updatingErr;
                using (var errCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    errCts.CancelAfter(TimeSpan.FromSeconds(5));
                    updatingErr = await updatingControl.ReceiveAsync(errCts.Token);
                }
                Check("host-updating-rejects-new-inbound",
                    updatingErr is not null && updatingErr.Type == ControlMessageTypes.Error
                    && (updatingErr.Code == "host_updating" || updatingErr.ErrorCode == "host_updating")
                    && updatingErr.Updating == true && updatingErr.Retryable == true,
                    $"type={updatingErr?.Type} code={updatingErr?.Code}/{updatingErr?.ErrorCode} updating={updatingErr?.Updating} retryable={updatingErr?.Retryable}");
                await updatingConn.DisposeAsync();
            }
            agent.SetForcedUpdatePending(false);
            bool recoveredListening = await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            Check("host-updating-resume-listening", recoveredListening, $"sessions={agent.Status.SessionsServed} err={agent.Status.LastError}");

            // 2) 跨账号设备码 + 密码票据
            GuestConnect c2 = await ConnectAsync(endpoints, crossGuestId, crossGuestSecret, hostId, hostPassword, null, cts.Token, log);
            await using (ArqConnection conn = c2.Connection)
            {
                Check("cross-account-ticket-connected", c2.Path is "direct" or "relay" && c2.SameOwner == false && c2.AuthMode == "ticket", $"path={c2.Path} same_owner={c2.SameOwner} auth={c2.AuthMode}");
                RemoteSessionProbeResult result = await RunProbeAsync(conn, crossGuestId, false, echo.Port, HostClipboardText, full: false, cts.Token);
                Check("cross-account-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered}");
                await conn.DisposeAsync();
                await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            }
            // 错误密码必须被服务端拒绝
            try
            {
                GuestConnect bad = await ConnectAsync(endpoints, crossGuestId, crossGuestSecret, hostId, "WrongPass#2026", null, cts.Token, log);
                await bad.Connection.DisposeAsync();
                Check("cross-account-wrong-password-rejected", false, "错误密码竟然建立连接");
            }
            catch (ConnectionAuthorizationException ex)
            {
                Check("cross-account-wrong-password-rejected", ex.Failure == ConnectionAuthorizationFailure.InvalidCredentials, ex.Message);
            }

            // 3) Ask 策略：拒绝 / 接受
            HostConfig askConfig = agent.CurrentConfig;
            askConfig.AccessPolicy = "ask";
            approvalAllow = false;
            agent.ReloadConfig(askConfig);
            await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            int requestsBefore = approvalRequests;
            GuestConnect cAskReject = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, cts.Token, log);
            await using (ArqConnection conn = cAskReject.Connection)
            {
                RemoteSessionProbeResult rejected = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                Check("ask-reject", !rejected.Ok && approvalRequests == requestsBefore + 1 && (rejected.Error?.Contains("拒绝", StringComparison.Ordinal) == true || rejected.Error?.Contains("结束", StringComparison.Ordinal) == true), $"error={rejected.Error} requests={approvalRequests - requestsBefore}");
                await conn.DisposeAsync();
            }
            await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            approvalAllow = true;
            GuestConnect cAskAccept = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, cts.Token, log);
            await using (ArqConnection conn = cAskAccept.Connection)
            {
                RemoteSessionProbeResult accepted = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                Check("ask-accept", accepted.Ok, accepted.Error ?? $"frames={accepted.FramesRendered}");
                await conn.DisposeAsync();
            }
            await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));

            // 3.5) 同进程常驻端点复用：同一 device_id 单 socket 注册，连接不触发额外注册；会话租约互斥；释放后仍常驻。
            {
                LocalDeviceEndpoint endpoint = LocalDeviceEndpointRegistry.Acquire(sameGuestId, sameGuestSecret, endpoints, null, log);
                try
                {
                    bool endpointRegistered = await endpoint.WaitRegisteredAsync(TimeSpan.FromSeconds(5), cts.Token);
                    IPEndPoint? endpointBefore = punch.GetDeviceEndpoint(sameGuestId);
                    int registerBase = punch.GetRegisterCount(sameGuestId);
                    Check("endpoint-registered", endpointRegistered && endpointBefore is not null, $"ep={endpointBefore}");

                    IDisposable lease = await endpoint.AcquireSessionAsync(TimeSpan.FromSeconds(1), cts.Token);
                    bool busyRejected = false;
                    try
                    {
                        using IDisposable second = await endpoint.AcquireSessionAsync(TimeSpan.FromMilliseconds(150), cts.Token);
                    }
                    catch (DeviceEndpointBusyException)
                    {
                        busyRejected = true;
                    }
                    Check("endpoint-session-exclusive", busyRejected, "第二会话租约应被拒绝");

                    var endpointNegotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), msg => log("[neg] " + msg), relayEnabled: true);
                    ArqConnection conn = await endpointNegotiator.ConnectOnEndpointAsync(
                        endpoint, sameGuestId, sameGuestSecret, hostId, null, cts.Token);
                    await using (conn)
                    {
                        RemoteSessionProbeResult probe = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                        Check("endpoint-connect-probe", probe.Ok, probe.Error ?? $"frames={probe.FramesRendered}");
                        Check("endpoint-connect-uses-same-socket",
                            punch.GetRegisterCount(sameGuestId) == registerBase &&
                            endpointBefore is not null && endpointBefore.Equals(punch.GetDeviceEndpoint(sameGuestId)),
                            $"registers={registerBase}->{punch.GetRegisterCount(sameGuestId)} ep={endpointBefore}->{punch.GetDeviceEndpoint(sameGuestId)}");
                    }
                    lease.Dispose();
                    Check("endpoint-stays-registered-after-session", endpoint.IsRegistered, $"registered={endpoint.IsRegistered}");
                    Check("endpoint-registered-endpoint-unchanged",
                        punch.GetRegisterCount(sameGuestId) == registerBase &&
                        endpointBefore is not null && endpointBefore.Equals(punch.GetDeviceEndpoint(sameGuestId)),
                        $"registers={registerBase}->{punch.GetRegisterCount(sameGuestId)}");
                }
                finally
                {
                    LocalDeviceEndpointRegistry.Release(endpoint, log);
                }
                await WaitForAsync(() => punch.GetUnregisterCount(sameGuestId) > 0, TimeSpan.FromSeconds(2));
                Check("endpoint-unregister-on-release", punch.GetUnregisterCount(sameGuestId) > 0,
                    $"unregisters={punch.GetUnregisterCount(sameGuestId)}");
                await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            }

            // 4) Off 策略：停止监听
            HostConfig offConfig = agent.CurrentConfig;
            offConfig.AccessPolicy = "off";
            agent.ReloadConfig(offConfig);
            bool offApplied = await WaitForAsync(() => !agent.Status.Listening && agent.Status.Policy == HostAccessPolicy.Off, TimeSpan.FromSeconds(5));
            Check("policy-off-stops-listening", offApplied, $"listening={agent.Status.Listening} policy={agent.Status.Policy}");
            HostConfig backConfig = agent.CurrentConfig;
            backConfig.AccessPolicy = "allow";
            agent.ReloadConfig(backConfig);
            Check("policy-allow-resumes", await WaitListeningAsync(agent, TimeSpan.FromSeconds(8)), $"listening={agent.Status.Listening}");

            // 5) LAN 同账号 token 准入（127.0.0.1 ↔ 127.0.0.2，自定义端口避免冲突）
            HostConfig lanConfig = agent.CurrentConfig;
            lanConfig.LanMode = "on";
            lanConfig.LanBindAddress = "127.0.0.2";
            lanConfig.LanPort = 47830;
            lanConfig.LanIncludeLoopbackInterfaces = true;
            lanConfig.LanAdmissionPolicy = "same_account_and_device_code";
            agent.ReloadConfig(lanConfig);
            agent.RestartListener();
            await WaitForAsync(() => !agent.Status.Listening, TimeSpan.FromSeconds(3));
            bool lanListening = await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            Check("lan-listening", lanListening, $"err={agent.Status.LastError}");
            if (lanListening)
            {
                var guestIdentity = LanIdentity.LoadOrCreate(Path.Combine(tempDir, "guest-lan-identity.json"), sameGuestId);
                var guestLan = new LanDirectOptions
                {
                    Enabled = true,
                    BindAddress = IPAddress.Parse("127.0.0.1"),
                    Port = 47830,
                    AdmissionPolicy = LanAdmissionPolicy.SameAccountAndDeviceCode,
                    Identity = guestIdentity,
                    TrustStore = new LanTrustStore(Path.Combine(tempDir, "guest-lan-trust.json")),
                    Cache = new LanPeerCache(),
                    AccountToken = loginHost.Token,
                    DeviceName = "probe-guest",
                    ExtraDiscoveryEndpoints = new[] { new IPEndPoint(IPAddress.Parse("127.0.0.2"), 47830) },
                    IncludeLoopbackInterfaces = true,
                };
                GuestConnect cLan = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, guestLan, cts.Token, log);
                await using (ArqConnection conn = cLan.Connection)
                {
                    Check("lan-token-connected", cLan.Path == "lan" && cLan.SameOwner == true && cLan.AuthMode == "token", $"path={cLan.Path} same_owner={cLan.SameOwner} auth={cLan.AuthMode}");
                    RemoteSessionProbeResult result = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                    Check("lan-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered}");
                    await conn.DisposeAsync();
                }
            }

            // 6) 同进程常驻端点 + 强制中继：验证 v0.2.3 单 socket 常驻端点的中继回退链路不退化。
            {
                await using var punchRelay = new MockPunchServer(authState, auth.Port, relay.EndPoint, directFail: true, asymmetricProbe: false);
                var relayEndpoints = new ServerEndpoints
                {
                    AuthHost = endpoints.AuthHost,
                    AuthPort = endpoints.AuthPort,
                    PunchHost = "127.0.0.1",
                    PunchPort = punchRelay.EndPoint.Port,
                    RelayHost = endpoints.RelayHost,
                    RelayPort = endpoints.RelayPort,
                };
                AuthResult relayDev = await authClient.CreateDeviceAsync(loginHost.Token!, cts.Token);
                Check("relay-device-created", relayDev.Ok, relayDev.Error);
                if (relayDev.Ok)
                {
                    string relayHostId = relayDev.DeviceId!;
                    string relayHostSecret = relayDev.DeviceSecret!;
                    LocalDeviceEndpoint? hostEndpoint = null;
                    LocalDeviceEndpoint? guestEndpoint = null;
                    try
                    {
                        hostEndpoint = LocalDeviceEndpointRegistry.Acquire(relayHostId, relayHostSecret, relayEndpoints, null, log);
                        bool hostReg = await hostEndpoint.WaitRegisteredAsync(TimeSpan.FromSeconds(5), cts.Token);
                        Check("relay-host-endpoint-registered", hostReg, $"registered={hostEndpoint.IsRegistered}");
                        var hostNegotiator = new ConnectionNegotiator(relayEndpoints, new TransportOptions(), msg => log("[relay-host] " + msg), relayEnabled: true);
                        Task<ArqConnection> acceptTask = hostNegotiator.AcceptOnEndpointAsync(
                            hostEndpoint, relayHostId, relayHostSecret, cts.Token, TimeSpan.FromSeconds(20));

                        guestEndpoint = LocalDeviceEndpointRegistry.Acquire(sameGuestId, sameGuestSecret, relayEndpoints, null, log);
                        bool guestReg = await guestEndpoint.WaitRegisteredAsync(TimeSpan.FromSeconds(5), cts.Token);
                        Check("relay-guest-endpoint-registered", guestReg, $"registered={guestEndpoint.IsRegistered}");
                        using IDisposable guestLease = await guestEndpoint.AcquireSessionAsync(TimeSpan.FromSeconds(2), cts.Token);
                        var guestNegotiator = new ConnectionNegotiator(relayEndpoints, new TransportOptions(), msg => log("[relay-guest] " + msg), relayEnabled: true);
                        ArqConnection guestConn = await guestNegotiator.ConnectOnEndpointAsync(
                            guestEndpoint, sameGuestId, sameGuestSecret, relayHostId, null, cts.Token);
                        await using (guestConn)
                        {
                            ArqConnection hostConn = await acceptTask.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
                            await using (hostConn)
                            {
                                Check("shared-endpoint-relay-path",
                                    guestNegotiator.LastPathKind == ConnectionPath.Relay && hostNegotiator.LastPathKind == ConnectionPath.Relay,
                                    $"guest={guestNegotiator.LastPathKind}/{guestNegotiator.LastPath} host={hostNegotiator.LastPathKind}/{hostNegotiator.LastPath}");
                                var guestControl = guestConn.GetChannel(MuxChannelIds.Control);
                                var hostControl = hostConn.GetChannel(MuxChannelIds.Control);
                                await guestControl.SendAsync(Encoding.UTF8.GetBytes("RELAY_SHARED_HELLO"), cts.Token);
                                byte[]? relayGot = await hostControl.ReceiveAsync(cts.Token);
                                Check("shared-endpoint-relay-control",
                                    relayGot is not null && Encoding.UTF8.GetString(relayGot) == "RELAY_SHARED_HELLO",
                                    $"len={relayGot?.Length}");
                            }
                        }
                    }
                    finally
                    {
                        LocalDeviceEndpointRegistry.Release(guestEndpoint, log);
                        LocalDeviceEndpointRegistry.Release(hostEndpoint, log);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Check("agent-e2e-exception", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (agentCts is not null)
            {
                try
                {
                    agentCts.Cancel();
                }
                catch
                {
                }
            }
            if (agent is not null)
            {
                try
                {
                    await agent.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            if (agentTask is not null)
            {
                try
                {
                    await agentTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            agentCts?.Dispose();
            if (!string.IsNullOrEmpty(hostIdForUnregister))
            {
                await WaitForAsync(() => punch.GetUnregisterCount(hostIdForUnregister) > 0, TimeSpan.FromSeconds(2));
                Check("host-unregister-on-dispose", punch.GetUnregisterCount(hostIdForUnregister) > 0,
                    $"unregisters={punch.GetUnregisterCount(hostIdForUnregister)}");
            }
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
            }
        }
        return Print(checks);
    }

    private static int Print(List<(string Name, bool Ok, string? Detail)> checks)
    {
        foreach (var (name, ok, detail) in checks)
        {
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
        }
        bool pass = checks.Count > 0 && checks.All(c => c.Ok);
        Console.WriteLine($"AGENT_E2E_RESULT {(pass ? "PASS" : "FAIL")}");
        return pass ? 0 : 1;
    }

    private static async Task<bool> WaitListeningAsync(HostAgent agent, TimeSpan timeout)
    {
        return await WaitForAsync(() => agent.Status.Listening && agent.Status.CurrentSession is null, timeout).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
            {
                return true;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return predicate();
    }

    private sealed record GuestConnect(ArqConnection Connection, string Path, bool? SameOwner, string? AuthMode);

    private static async Task<GuestConnect> ConnectAsync(
        ServerEndpoints endpoints,
        string guestId,
        string guestSecret,
        string targetId,
        string? password,
        LanDirectOptions? lan,
        CancellationToken ct,
        Action<string> log)
    {
        var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), msg => log("[neg] " + msg), lan, relayEnabled: true);
        ArqConnection conn = await negotiator.ConnectAsync(guestId, guestSecret, targetId, password, ct).ConfigureAwait(false);
        return new GuestConnect(conn, negotiator.LastPath ?? "unknown", negotiator.LastSameOwner, negotiator.LastAuthMode);
    }

    private static async Task<RemoteSessionProbeResult> RunProbeAsync(
        ArqConnection conn,
        string guestId,
        bool sameAccount,
        int echoPort,
        string? expectClipboard,
        bool full,
        CancellationToken ct)
    {
        await using var decoder = new SyntheticVideoDecoder();
        var renderer = new NullVideoRenderer();
        var probe = new RemoteSessionProbe(new RemoteSessionProbeOptions
        {
            Connection = conn,
            LocalDeviceId = guestId,
            Decoder = decoder,
            Renderer = renderer,
            SameAccount = sameAccount,
            CheckClipboard = full,
            CheckFiles = full,
            CheckPortMap = full,
            CheckInput = full,
            CheckDisplay = true,
            EchoPort = echoPort,
            ExpectedHostClipboardText = full ? expectClipboard : null,
            HoldSeconds = 1,
            Log = msg => Console.WriteLine("PROBE " + msg),
        });
        return await probe.RunAsync(ct).ConfigureAwait(false);
    }

    private sealed class SyntheticHostMediaFactory : IHostMediaFactory
    {
        private readonly VideoPipelineOptions _options = new()
        {
            Width = 320,
            Height = 180,
            FrameRate = 30,
            KeyFrameInterval = 15,
            BitRate = 2_000_000,
        };
        private readonly RecordingInputInjector _injector;

        public SyntheticHostMediaFactory(RecordingInputInjector injector)
        {
            _injector = injector;
        }

        public IVideoCapture CreateCapture(VideoPipelineOptions pipeline, out string? fallbackReason)
        {
            fallbackReason = null;
            return new SyntheticVideoSource(_options);
        }

        public IVideoEncoder CreateEncoder(VideoPipelineOptions pipeline, IVideoCapture capture, Action<string>? log)
            => new SyntheticVideoEncoder(_options);

        public IHostDisplayController? CreateDisplayController(IVideoCapture capture) => new FakeDisplayController();

        public IHostClipboardBridge? CreateClipboardBridge() => new FakeClipboardBridge(HostClipboardText);

        public IInputInjector? CreateInputInjector() => _injector;

        public P2PRemote.Session.Audio.IAudioCaptureSource? CreateAudioCaptureSource() => null;

        public P2PRemote.Session.Audio.IHostAudioControl? CreateAudioControl() => null;

        public P2PRemote.Session.Audio.IHostInputLockPrimitive? CreateInputLockPrimitive() => null;

        public P2PRemote.Session.Audio.IHostPrivacyScreen? CreatePrivacyScreen() => null;
    }

    private sealed class FakeDisplayController : IHostDisplayController
    {
        private readonly DisplayState _state = new()
        {
            Width = 320,
            Height = 180,
            RefreshHz = 30,
            ScalePercent = 100,
            VirtualDisplaySupported = true,
            DisplayName = "FakeDisplay",
            CaptureSource = "Synthetic",
        };

        public Task<DisplayState> GetStateAsync(CancellationToken ct = default) => Task.FromResult(Clone(_state));

        public Task<DisplayOperationResult> SetModeAsync(int width, int height, int? refreshHz, CancellationToken ct = default)
        {
            _state.Width = width;
            _state.Height = height;
            _state.RefreshHz = refreshHz ?? _state.RefreshHz;
            _state.ModeTemporary = true;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetScaleAsync(int scalePercent, CancellationToken ct = default)
            => Task.FromResult(new DisplayOperationResult(false, "缩放由控制端本机应用", Clone(_state)));

        public Task<DisplayOperationResult> RestoreAsync(CancellationToken ct = default)
        {
            _state.ModeTemporary = false;
            _state.MonitorOff = false;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetMonitorOffAsync(bool off, CancellationToken ct = default)
        {
            _state.MonitorOff = off;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public Task<DisplayOperationResult> SetVirtualDisplayAsync(bool enabled, CancellationToken ct = default)
        {
            _state.VirtualDisplayActive = enabled;
            return Task.FromResult(new DisplayOperationResult(true, null, Clone(_state)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static DisplayState Clone(DisplayState s) => new()
        {
            Width = s.Width,
            Height = s.Height,
            RefreshHz = s.RefreshHz,
            ScalePercent = s.ScalePercent,
            MonitorOff = s.MonitorOff,
            VirtualDisplayActive = s.VirtualDisplayActive,
            VirtualDisplaySupported = s.VirtualDisplaySupported,
            VirtualDisplayReason = s.VirtualDisplayReason,
            VirtualDisplayName = s.VirtualDisplayName,
            ModeTemporary = s.ModeTemporary,
            DisplayName = s.DisplayName,
            CaptureSource = s.CaptureSource,
        };
    }

    private sealed class FakeClipboardBridge : IHostClipboardBridge
    {
        private readonly string _hostText;
        private ClipboardSession? _session;
        private int _sent;

        public static int ReceivedCount;

        public FakeClipboardBridge(string hostText)
        {
            _hostText = hostText;
        }

        public void Attach(ClipboardSession session)
        {
            _session = session;
            session.ContentReceived += OnContent;
        }

        private void OnContent(ClipboardPayload payload, string source)
        {
            if (payload.Text is null)
            {
                return;
            }
            Interlocked.Increment(ref ReceivedCount);
            if (Interlocked.Exchange(ref _sent, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                        ClipboardSession? session = _session;
                        if (session is not null)
                        {
                            await session.SendAsync(ClipboardPayload.FromText(_hostText), automatic: false).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        public void Detach()
        {
            ClipboardSession? session = _session;
            _session = null;
            if (session is not null)
            {
                session.ContentReceived -= OnContent;
            }
        }

        public ValueTask DisposeAsync()
        {
            Detach();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    var buffer = new byte[4096];
                    while (!_cts.IsCancellationRequested)
                    {
                        int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }
                        await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
