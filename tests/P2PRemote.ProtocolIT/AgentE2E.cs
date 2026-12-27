using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using P2PRemote.Crypto;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Clipboard;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Session.Lan;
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
            AuthUseTls = false,
            RequireE2E = true,
            PunchSigningPublicKeys = new Dictionary<string, string> { [punch.SigningKeyId] = punch.SigningPublicKeyBase64Url },
        };
        Console.WriteLine($"AGENT_E2E_ENDPOINTS auth=127.0.0.1:{auth.Port} punch={punch.EndPoint} relay={relay.EndPoint}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        HostAgent? agent = null;
        CancellationTokenSource? agentCts = null;
        Task? agentTask = null;
        var injector = new RecordingInputInjector();
        await using var echo = new EchoServer();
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
            string hostSecret = hostDev.DeviceSecret!;
            string sameGuestId = sameDev.DeviceId!;
            string sameGuestSecret = sameDev.DeviceSecret!;
            string crossGuestId = crossDev.DeviceId!;
            string crossGuestSecret = crossDev.DeviceSecret!;
            // NEW-R5-01：Host 身份由 HostAgent 启动时自动登记（验证 WPF Host 路径）；控制端身份按 App/CLI 流程登记
            DeviceIdentity hostIdentity = DeviceIdentity.Create();
            DeviceIdentity sameGuestIdentity = DeviceIdentity.Create();
            DeviceIdentity crossGuestIdentity = DeviceIdentity.Create();
            DeviceIdentityResult regSameId = await authClient.RegisterDeviceIdentityAsync(sameGuestId, sameGuestSecret, sameGuestIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            DeviceIdentityResult regCrossId = await authClient.RegisterDeviceIdentityAsync(crossGuestId, crossGuestSecret, crossGuestIdentity.PublicKeyBase64Url, "ed25519", cts.Token);
            Check("device-identities-registered", regSameId.Ok && regCrossId.Ok, regSameId.Error ?? regCrossId.Error ?? "ok");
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
                Identity = hostIdentity,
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

            // 1) 同账号免密（WAN 直连）+ 全功能探针，确认 Punch offer e2e=true
            //    mock 环回 E2E 直连大文件传输出于测试环境 UDP 缓冲偶发断链；整体重试至多 3 次，仍断言最终直连/offer e2e=true/全功能探针
            for (int phaseAttempt = 0; phaseAttempt < 3; phaseAttempt++)
            {
                GuestConnect c1 = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, sameGuestIdentity, cts.Token, log);
                // 本地 mock 环回直连探测偶发不对称回落中继；直连回归阶段重试至多 2 次，确保覆盖真实 WAN direct 路径
                for (int retry = 0; retry < 2 && c1.Path != "direct"; retry++)
                {
                    await c1.Connection.DisposeAsync();
                    await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
                    log($"[test] mock 直连探测偶发回落中继（{c1.Path}），重试直连 {retry + 1}/2");
                    c1 = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, sameGuestIdentity, cts.Token, log);
                }
                bool phaseOk = false;
                RemoteSessionProbeResult result = new();
                await using (ArqConnection conn = c1.Connection)
                {
                    Check("same-account-connected", c1.Path == "direct" && c1.SameOwner == true && c1.E2e, $"path={c1.Path} same_owner={c1.SameOwner} auth={c1.AuthMode} e2e={c1.E2e}");
                    bool directHostLogSeen = await WaitForAsync(() => hostLogHasE2eConnection(logs, "direct"), TimeSpan.FromSeconds(3));
                    Check("wpf-host-wan-direct-e2e-true", c1.Path == "direct" && c1.E2e && directHostLogSeen, $"path={c1.Path} offerE2e={c1.E2e} hostLog={directHostLogSeen}");
                    result = await RunProbeAsync(conn, sameGuestId, true, echo.Port, HostClipboardText, full: true, cts.Token);
                    if (result.Ok)
                    {
                        phaseOk = true;
                    }
                    else if (phaseAttempt < 2)
                    {
                        log($"[test] mock 环回直连全功能探针偶发失败（{result.Error}），重试第 {phaseAttempt + 2} 次");
                    }
                    else
                    {
                        Check("same-account-full-probe", false, result.Error ?? $"frames={result.FramesRendered}");
                    }
                    await conn.DisposeAsync();
                }
                if (phaseOk)
                {
                    Check("same-account-full-probe", true, $"frames={result.FramesRendered} clipboard={result.ClipboardSent}/{result.ClipboardReceivedExpected} file={result.FileRoundTripOk} port={result.PortMappingOk} input={result.InputEventsSent} display={result.DisplayStateOk}");
                    Check("host-session-completed", await WaitListeningAsync(agent, TimeSpan.FromSeconds(8)), $"sessions={agent.Status.SessionsServed}");
                    Check("host-input-received", injector.Count >= 6, $"injector={injector.Count}");
                    Check("host-clipboard-received", FakeClipboardBridge.ReceivedCount > 0, $"received={FakeClipboardBridge.ReceivedCount}");
                    break;
                }
                await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            }

            // 1b) NEW-R5-01：WPF Host 强制中继（Punch 下发不可达直连地址 → 回退 relay），offer 仍须 e2e=true
            punch.DirectFail = true;
            try
            {
                GuestConnect cRelay = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, sameGuestIdentity, cts.Token, log);
                await using (ArqConnection conn = cRelay.Connection)
                {
                    bool relayHostLogSeen = await WaitForAsync(() => hostLogHasE2eConnection(logs, "relay"), TimeSpan.FromSeconds(3));
                    Check("wpf-host-wan-forced-relay-e2e-true", cRelay.Path == "relay" && cRelay.E2e && cRelay.SameOwner == true && relayHostLogSeen, $"path={cRelay.Path} offerE2e={cRelay.E2e} sameOwner={cRelay.SameOwner} hostLog={relayHostLogSeen}");
                    RemoteSessionProbeResult result = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                    Check("wpf-host-wan-forced-relay-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered}");
                    await conn.DisposeAsync();
                }
                await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            }
            finally
            {
                punch.DirectFail = false;
            }

            // 2) 跨账号设备码 + 密码票据
            GuestConnect c2 = await ConnectAsync(endpoints, crossGuestId, crossGuestSecret, hostId, hostPassword, null, crossGuestIdentity, cts.Token, log);
            await using (ArqConnection conn = c2.Connection)
            {
                Check("cross-account-ticket-connected", c2.Path is "direct" or "relay" && c2.SameOwner == false && c2.AuthMode == "ticket" && c2.E2e, $"path={c2.Path} same_owner={c2.SameOwner} auth={c2.AuthMode} e2e={c2.E2e}");
                RemoteSessionProbeResult result = await RunProbeAsync(conn, crossGuestId, false, echo.Port, HostClipboardText, full: false, cts.Token);
                Check("cross-account-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered}");
                await conn.DisposeAsync();
                await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            }
            // 错误密码必须被服务端拒绝
            try
            {
                GuestConnect bad = await ConnectAsync(endpoints, crossGuestId, crossGuestSecret, hostId, "WrongPass#2026", null, crossGuestIdentity, cts.Token, log);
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
            GuestConnect cAskReject = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, sameGuestIdentity, cts.Token, log);
            await using (ArqConnection conn = cAskReject.Connection)
            {
                RemoteSessionProbeResult rejected = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                Check("ask-reject", !rejected.Ok && approvalRequests == requestsBefore + 1 && (rejected.Error?.Contains("拒绝", StringComparison.Ordinal) == true || rejected.Error?.Contains("结束", StringComparison.Ordinal) == true), $"error={rejected.Error} requests={approvalRequests - requestsBefore}");
                await conn.DisposeAsync();
            }
            await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));
            approvalAllow = true;
            GuestConnect cAskAccept = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, null, sameGuestIdentity, cts.Token, log);
            await using (ArqConnection conn = cAskAccept.Connection)
            {
                RemoteSessionProbeResult accepted = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                Check("ask-accept", accepted.Ok, accepted.Error ?? $"frames={accepted.FramesRendered}");
                await conn.DisposeAsync();
            }
            await WaitListeningAsync(agent, TimeSpan.FromSeconds(8));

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
                GuestConnect cLan = await ConnectAsync(endpoints, sameGuestId, sameGuestSecret, hostId, null, guestLan, sameGuestIdentity, cts.Token, log);
                await using (ArqConnection conn = cLan.Connection)
                {
                    Check("lan-token-connected", cLan.Path == "lan" && cLan.SameOwner == true && cLan.AuthMode == "token", $"path={cLan.Path} same_owner={cLan.SameOwner} auth={cLan.AuthMode}");
                    RemoteSessionProbeResult result = await RunProbeAsync(conn, sameGuestId, true, echo.Port, null, full: false, cts.Token);
                    Check("lan-probe", result.Ok, result.Error ?? $"frames={result.FramesRendered}");
                    await conn.DisposeAsync();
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

    private sealed record GuestConnect(ArqConnection Connection, string Path, bool? SameOwner, string? AuthMode, bool E2e);

    private static bool hostLogHasE2eConnection(List<string> logs, string path)
    {
        lock (logs)
        {
            return logs.Any(m => m.Contains("收到入站连接：路径=" + path, StringComparison.Ordinal) &&
                                 m.Contains("e2e=True", StringComparison.Ordinal));
        }
    }

    private static async Task<GuestConnect> ConnectAsync(
        ServerEndpoints endpoints,
        string guestId,
        string guestSecret,
        string targetId,
        string? password,
        LanDirectOptions? lan,
        DeviceIdentity identity,
        CancellationToken ct,
        Action<string> log)
    {
        await using var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), msg => log("[neg] " + msg), identity, lan: lan);
        NegotiatedConnection negotiated = await negotiator.ConnectWithOfferAsync(guestId, guestSecret, targetId, password, ct).ConfigureAwait(false);
        return new GuestConnect(negotiated.Connection, negotiator.LastPath ?? "unknown", negotiator.LastSameOwner, negotiator.LastAuthMode, negotiated.Offer.E2e);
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
