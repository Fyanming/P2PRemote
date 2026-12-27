using System.Net;
using System.Security.Cryptography;
using P2PRemote.Crypto;
using P2PRemote.ProtocolIT;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Display;
using P2PRemote.Session.Host;
using P2PRemote.Session.Input;
using P2PRemote.Transport;
using P2PRemote.Video;
using P2PRemote.Video.Synthetic;

namespace P2PRemote.AgentIT;

/// <summary>
/// NEW-R5-01 回归：WPF Host（HostAgent 核心，HostViewModel/Headless 共用）与 App WPF 远控（AuthService/RemoteViewModel 同一身份登记+Negotiator 路径）
/// 在 WAN 直连与强制中继下都必须使用并登记设备身份，Punch offer e2e=true，RequireE2E=true 下可建立 PPE1 会话。
/// </summary>
internal static class WpfParityTests
{
    private sealed class ParityMediaFactory : IHostMediaFactory
    {
        private readonly VideoPipelineOptions _options = new()
        {
            Width = 320,
            Height = 180,
            FrameRate = 15,
            KeyFrameInterval = 15,
            BitRate = 200_000,
        };

        public IVideoCapture CreateCapture(VideoPipelineOptions pipeline, out string? fallbackReason)
        {
            fallbackReason = null;
            return new SyntheticVideoSource(_options);
        }

        public IVideoEncoder CreateEncoder(VideoPipelineOptions pipeline, IVideoCapture capture, Action<string>? log)
            => new SyntheticVideoEncoder(_options);

        public IHostDisplayController? CreateDisplayController(IVideoCapture capture) => null;

        public IHostClipboardBridge? CreateClipboardBridge() => null;

        public IInputInjector? CreateInputInjector() => null;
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

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "p2prm-wpf-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var authState = new MockAuthState();
        await using var relay = new MockRelayServer();
        await using var auth = new MockAuthServer(authState, new MockAuthOptions { UseTls = false, FeatureE2e = true, E2eMinClientVersion = "0.3.0" });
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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        HostAgent? agent = null;
        CancellationTokenSource? agentCts = null;
        Task? agentTask = null;
        try
        {
            await using var authClient = new AuthClient(endpoints);
            string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            string hostUser = "wpf_host_" + suffix;
            const string password = "test123456";
            AuthResult regH = await authClient.RegisterAsync(hostUser, password, cts.Token);
            LoginResult loginH = await authClient.LoginAsync(hostUser, password, cts.Token);
            // 同账号两台设备：主机 + 控制端（App WPF 免密同账号远控）
            AuthResult hostDev = await authClient.CreateDeviceAsync(loginH.Token!, cts.Token);
            AuthResult guestDev = await authClient.CreateDeviceAsync(loginH.Token!, cts.Token);
            if (!(regH.Ok && loginH.Ok && hostDev.Ok && guestDev.Ok) ||
                string.IsNullOrEmpty(hostDev.DeviceId) || string.IsNullOrEmpty(hostDev.DeviceSecret) ||
                string.IsNullOrEmpty(guestDev.DeviceId) || string.IsNullOrEmpty(guestDev.DeviceSecret))
            {
                check("new-r5-01-prepare", false, $"auth setup failed: {regH.Error ?? loginH.Error ?? hostDev.Error ?? guestDev.Error}");
                return;
            }
            string hostId = hostDev.DeviceId!;
            string hostSecret = hostDev.DeviceSecret!;
            string guestId = guestDev.DeviceId!;
            string guestSecret = guestDev.DeviceSecret!;

            // WPF Host 启动时由 HostAgent 自动登记 hostIdentity；App 控制端通过 ClientWanIdentity（AuthService 封装）登记 guestIdentity
            DeviceIdentity hostIdentity = DeviceIdentity.Create();
            DeviceIdentity guestIdentity = DeviceIdentity.Create();
            DeviceIdentity registeredGuest = await ClientWanIdentity.EnsureRegisteredAsync(endpoints, guestId, guestSecret, guestIdentity, cts.Token).ConfigureAwait(false);

            var store = new HostConfigStore(Path.Combine(tempDir, "host.json"));
            HostConfig config = new()
            {
                DeviceId = hostId,
                DeviceSecret = hostSecret,
                Username = hostUser,
                DeviceName = "wpf-parity-host",
                AccessPolicy = "allow",
                ClipboardPolicy = "off",
                FileTransferEnabled = false,
                LanMode = "off",
                Fps = 15,
                BitRate = 200_000,
                AuthHost = endpoints.AuthHost,
                AuthPort = endpoints.AuthPort,
                PunchHost = endpoints.PunchHost,
                PunchPort = endpoints.PunchPort,
                RelayHost = endpoints.RelayHost,
                RelayPort = endpoints.RelayPort,
            };
            store.Save(config);
            var hostLogs = new List<string>();
            object logGate = new();
            void HostLog(string msg)
            {
                lock (logGate)
                {
                    hostLogs.Add(msg);
                }
            }
            bool HostLogHas(string needle)
            {
                lock (logGate)
                {
                    return hostLogs.Any(m => m.Contains(needle, StringComparison.Ordinal));
                }
            }
            agent = new HostAgent(new HostAgentOptions
            {
                ConfigStore = store,
                Config = config,
                Endpoints = endpoints,
                Media = new ParityMediaFactory(),
                Identity = hostIdentity,
                Log = HostLog,
                PunchWaitTimeout = TimeSpan.FromSeconds(20),
                AcceptRetryDelay = TimeSpan.FromMilliseconds(200),
            });
            agentCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            agentTask = Task.Run(() => agent.RunAsync(agentCts.Token));
            bool listening = await WaitForAsync(() => agent.Status.Listening, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            bool hostIdentityRegistered = HostLogHas("[host] 设备身份公钥已登记") && HostLogHas($"device={hostId}");
            bool hasIdentity = ReferenceEquals(agent.Identity, hostIdentity) ||
                               string.Equals(agent.Identity.PublicKeyBase64Url, hostIdentity.PublicKeyBase64Url, StringComparison.Ordinal);
            check("new-r5-01-wpf-host-identity-registered",
                listening && hostIdentityRegistered && hasIdentity,
                $"listening={listening} logRegistered={hostIdentityRegistered} identityMatch={hasIdentity} lastError={agent.Status.LastError}");

            async Task RunCaseAsync(bool forcedRelay)
            {
                string kind = forcedRelay ? "forced-relay" : "direct";
                string expectPath = forcedRelay ? "relay" : "direct";
                punch.DirectFail = forcedRelay;
                try
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        // 与 App WPF RemoteViewModel 相同的构造方式：携带本机身份 + RequireE2E 检查
                        var negotiator = new ConnectionNegotiator(endpoints, new TransportOptions(), _ => { }, registeredGuest);
                        NegotiatedConnection negotiated = await negotiator.ConnectWithOfferAsync(guestId, guestSecret, hostId, null, cts.Token).ConfigureAwait(false);
                        bool retryDirect;
                        try
                        {
                            bool offerE2e = negotiated.Offer.E2e &&
                                            negotiated.Offer.PeerIdentity is not null &&
                                            string.Equals(negotiated.Offer.PeerIdentity, hostIdentity.PublicKeyBase64Url, StringComparison.Ordinal);
                            bool pathOk = string.Equals(negotiated.Path, expectPath, StringComparison.Ordinal);
                            retryDirect = !forcedRelay && !pathOk && attempt < 2;
                            if (!retryDirect)
                            {
                                bool hostSawE2e = await WaitForAsync(() => HostLogHas($"[host] 收到入站连接：路径={expectPath}") && HostLogHas("e2e=True"), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                check($"new-r5-01-wpf-host-wan-{kind}-e2e-true",
                                    offerE2e && pathOk && hostSawE2e,
                                    $"offerE2e={negotiated.Offer.E2e} peerIdentityOk={offerE2e} path={negotiated.Path} hostSawE2e={hostSawE2e} attempt={attempt}");
                                check($"new-r5-01-app-wpf-remote-wan-{kind}-e2e-true",
                                    offerE2e && pathOk,
                                    $"offerE2e={negotiated.Offer.E2e} path={negotiated.Path} attempt={attempt}");
                            }
                        }
                        finally
                        {
                            await negotiated.Connection.DisposeAsync().ConfigureAwait(false);
                        }
                        await WaitForAsync(() => agent.Status.CurrentSession is null, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        if (!retryDirect)
                        {
                            break;
                        }
                        await Task.Delay(250, cts.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    punch.DirectFail = false;
                }
            }

            try
            {
                await RunCaseAsync(forcedRelay: false).ConfigureAwait(false);
                await RunCaseAsync(forcedRelay: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                check("new-r5-01-wan-cases", false, $"{ex.GetType().Name}: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            check("new-r5-01-exception", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                agentCts?.Cancel();
            }
            catch
            {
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
    }
}
