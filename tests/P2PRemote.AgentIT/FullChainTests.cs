using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.ProtocolIT;
using P2PRemote.Session;
using P2PRemote.Session.Auth;
using P2PRemote.Session.Channel4;
using P2PRemote.Transport;

namespace P2PRemote.AgentIT;

/// <summary>
/// 生产全链路 E2E（真实代码路径，仅服务端端点使用进程内协议桩）：
/// Harness(HTTP/WS) → AgentApiServer → AgentSessionPool → NegotiatorAgentTransport →
/// Punch 签名 offer + PPE1 加密会话 + ARQ → Host AgentHostRunner → Channel4Server →
/// 本机确认（ConsoleHostConfirmPrompt）→ 执行器 → 流式输出 → Host/Controller 审计。
/// </summary>
internal static class FullChainTests
{
    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        await RunScenarioAsync(check, forceRelay: false).ConfigureAwait(false);
        await RunScenarioAsync(check, forceRelay: true).ConfigureAwait(false);
    }

    private static string ReadAuditFiles(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return string.Empty;
        }
        var sb = new StringBuilder();
        foreach (string file in Directory.EnumerateFiles(dir, "*.jsonl").OrderBy(f => f))
        {
            sb.AppendLine(File.ReadAllText(file));
        }
        return sb.ToString();
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static async Task RunScenarioAsync(Action<string, bool, string?> check, bool forceRelay)
    {
        string tag = forceRelay ? "relay" : "direct";
        string tempRoot = Path.Combine(Path.GetTempPath(), "p2prm-fullchain-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var hostLogs = new List<string>();
        var controllerLogs = new List<string>();
        object logGate = new();
        void HostLog(string m)
        {
            lock (logGate) hostLogs.Add(m);
            Console.WriteLine($"[fullchain-{tag} host] {m}");
        }
        void ControllerLog(string m)
        {
            lock (logGate) controllerLogs.Add(m);
            Console.WriteLine($"[fullchain-{tag} controller] {m}");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await using var relay = new MockRelayServer();
            var authState = new MockAuthState();
            await using var authServer = new MockAuthServer(authState, new MockAuthOptions { UseTls = true, E2eMinClientVersion = "0.3.0" });
            await using var punchServer = new MockPunchServer(authState, authServer.Port, relay.EndPoint, directFail: forceRelay, asymmetricProbe: false);
            var endpoints = new ServerEndpoints
            {
                AuthHost = "127.0.0.1",
                AuthPort = authServer.Port,
                PunchHost = "127.0.0.1",
                PunchPort = punchServer.EndPoint.Port,
                RelayHost = "127.0.0.1",
                RelayPort = relay.EndPoint.Port,
                AuthUseTls = true,
                AuthCertSha256Pins = [authServer.CertPinSha256!],
                PunchSigningPublicKeys = new Dictionary<string, string> { [punchServer.SigningKeyId] = punchServer.SigningPublicKeyBase64Url },
                RequireE2E = true,
            };

            await using var auth = new AuthClient(endpoints);
            string suffix = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            string username = "chain_" + suffix;
            var reg = await auth.RegisterAsync(username, "test123456", cts.Token).ConfigureAwait(false);
            var login = await auth.LoginAsync(username, "test123456", cts.Token).ConfigureAwait(false);
            if (!reg.Ok || !login.Ok || string.IsNullOrEmpty(login.Token))
            {
                check($"fullchain-{tag}-setup", false, $"register={reg.Ok} login={login.Ok} {login.Error}");
                return;
            }
            var hostDev = await auth.CreateDeviceAsync(login.Token!, cts.Token).ConfigureAwait(false);
            var controllerDev = await auth.CreateDeviceAsync(login.Token!, cts.Token).ConfigureAwait(false);
            if (!hostDev.Ok || !controllerDev.Ok)
            {
                check($"fullchain-{tag}-setup", false, $"create devices failed: {hostDev.Error} {controllerDev.Error}");
                return;
            }
            string hostId = hostDev.DeviceId!;
            string controllerId = controllerDev.DeviceId!;
            DeviceIdentity hostIdentity = DeviceIdentity.Create();
            DeviceIdentity controllerIdentity = DeviceIdentity.Create();

            var hostSettings = new HostSettings
            {
                HostId = hostId,
                AgentEnabled = true,
                AdminAllowed = false,
                ConfirmTimeoutMs = 10_000,
                AuditDirectory = Path.Combine(tempRoot, "host-audit"),
            };
            var hostAudit = new HostAuditLog(hostSettings.AuditDirectory);
            var visibility = new HostVisibilityTracker();
            var promptOutput = new StringWriter();
            var hostPrompt = new ConsoleHostConfirmPrompt(new StringReader("y\ny\ny\ny\ny\n"), promptOutput);
            Func<ExecProcessSpec, ProcessStartInfo> factory = LoopbackHostTransport.CreateTestStartInfo;
            var executor = new SystemProcessExecutor(factory, HostLog);
            var hostRunner = new AgentHostRunner(new AgentHostRunnerOptions
            {
                HostSettings = hostSettings,
                DeviceId = hostId,
                DeviceSecret = hostDev.DeviceSecret!,
                Endpoints = endpoints,
                Identity = hostIdentity,
                ConfirmPrompt = hostPrompt,
                Visibility = visibility,
                Audit = hostAudit,
                Executor = executor,
                History = HostJobHistory.Shared,
                Log = HostLog,
            });
            await using var hostRunnerDisposable = hostRunner;
            using var hostCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            Task hostTask = Task.Run(() => hostRunner.RunAsync(hostCts.Token));

            await WaitForAsync(() =>
            {
                lock (logGate) return hostLogs.Any(m => m.Contains("打洞注册成功", StringComparison.Ordinal));
            }, 15_000).ConfigureAwait(false);
            bool hostReady = false;
            lock (logGate)
            {
                hostReady = hostLogs.Any(m => m.Contains("打洞注册成功", StringComparison.Ordinal));
            }
            check($"fullchain-{tag}-host-ready-registered", hostReady && hostRunner.Registered,
                $"registered={hostRunner.Registered} hostLogs={hostLogs.Count}");

            var agentSettings = new AgentSettings
            {
                ListenHost = "127.0.0.1",
                ListenPort = 0,
                AllowedDeviceIds = [hostId],
                CurrentDeviceId = controllerId,
                MaxConcurrentSessions = 2,
                DefaultTimeoutMs = 15_000,
                MaxOutputBytes = 1024 * 1024,
                AllowAdminRequest = false,
                RateLimitPerRequestMinute = 1000,
                AuditDirectory = Path.Combine(tempRoot, "controller-audit"),
            };
            var controllerRunner = new AgentControllerRunner(new AgentControllerRunnerOptions
            {
                Settings = agentSettings,
                DeviceId = controllerId,
                DeviceSecret = controllerDev.DeviceSecret!,
                AccountToken = login.Token!,
                Identity = controllerIdentity,
                Endpoints = endpoints,
                TokenProtector = new PassThroughProtector(),
                TokenPath = Path.Combine(tempRoot, "agent", "api-token.dat"),
                Log = ControllerLog,
            });
            await using var controllerRunnerDisposable = controllerRunner;
            bool harnessApprovalRequired = false;
            bool harnessApproved = false;
            if (controllerRunner.HarnessGate is { } gate)
            {
                gate.ApprovalRequired += req =>
                {
                    harnessApprovalRequired = true;
                    gate.Approve(req, [hostId]);
                    harnessApproved = true;
                };
            }
            await controllerRunner.StartAsync(cts.Token).ConfigureAwait(false);
            check($"fullchain-{tag}-controller-started", controllerRunner.Registrar.Registered && controllerRunner.Port > 0,
                $"port={controllerRunner.Port} registered={controllerRunner.Registrar.Registered}");

            // HARNESS_APPROVAL_REQUIRED 首次接入门控：无预置授权记录时首个请求应 403 -> 本机确认后 Harness 重试成功
            {
                string gatePath = Path.Combine(tempRoot, "agent", "harness-auth.json");
                check($"fullchain-{tag}-harness-gate-configured", controllerRunner.HarnessGate is not null && File.Exists(controllerRunner.HarnessGate!.Store.FilePath) == false,
                    $"gate={controllerRunner.HarnessGate is not null} path={gatePath}");
            }

            string command = OperatingSystem.IsWindows()
                ? "Write-Output ('full-' + 'chain-ok') token=hostchainsecret"
                : "printf 'full-%s\\n' chain-ok token=hostchainsecret";
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            HarnessResult result = await HarnessCli.ExecuteAsync(new HarnessOptions
            {
                Url = $"http://127.0.0.1:{controllerRunner.Port}",
                Token = controllerRunner.Token,
                DeviceId = hostId,
                Command = command,
                Shell = "powershell",
                TimeoutMs = 15_000,
                WaitTimeoutMs = 25_000,
                Out = stdout,
                Err = stderr,
            }, cts.Token).ConfigureAwait(false);
            check($"fullchain-{tag}-harness-exec", result.Ok && result.State == "exited" && result.ExitCode == 0 &&
                result.Output.Contains("full-chain-ok", StringComparison.Ordinal) &&
                result.Output.Contains("hostchainsecret", StringComparison.Ordinal),
                $"ok={result.Ok} state={result.State} exit={result.ExitCode} out={result.Output.Replace("\n", "\\n")} err={result.Error}");

            bool hostPpe1;
            bool controllerPpe1;
            bool relayUsed;
            lock (logGate)
            {
                hostPpe1 = hostLogs.Any(m => m.Contains("PPE1 握手成功", StringComparison.Ordinal));
                controllerPpe1 = controllerLogs.Any(m => m.Contains("PPE1 握手成功", StringComparison.Ordinal));
                relayUsed = hostLogs.Any(m => m.Contains("PPE1 握手成功（中继）", StringComparison.Ordinal)) ||
                            controllerLogs.Any(m => m.Contains("PPE1 握手成功（中继）", StringComparison.Ordinal));
            }
            check($"fullchain-{tag}-ppe1-encrypted", hostPpe1 && controllerPpe1 && (!forceRelay || relayUsed),
                $"hostPpe1={hostPpe1} controllerPpe1={controllerPpe1} relayUsed={relayUsed}");

            check($"fullchain-{tag}-harness-approval-flow", harnessApprovalRequired && harnessApproved &&
                controllerRunner.HarnessGate?.Store.List().Any(a => a.AllowedDeviceIds.Contains(hostId, StringComparer.Ordinal)) == true,
                $"required={harnessApprovalRequired} approved={harnessApproved} grants={controllerRunner.HarnessGate?.Store.List().Count ?? 0}");
            bool promptShown = promptOutput.ToString().Contains("命令确认", StringComparison.Ordinal);
            check($"fullchain-{tag}-host-confirm-path", promptShown && visibility.ActiveSessionCount >= 0,
                $"promptShown={promptShown}");

            if (!forceRelay)
            {
                // P1-02：Host accept 并发 —— 首会话长命令仍运行期间，第二控制器可立即接入并完成命令
                var controller2Dev = await auth.CreateDeviceAsync(login.Token!, cts.Token).ConfigureAwait(false);
                if (controller2Dev.Ok && !string.IsNullOrEmpty(controller2Dev.DeviceId))
                {
                    var agentSettings2 = new AgentSettings
                    {
                        ListenHost = "127.0.0.1",
                        ListenPort = 0,
                        AllowedDeviceIds = [hostId],
                        CurrentDeviceId = controller2Dev.DeviceId!,
                        MaxConcurrentSessions = 2,
                        DefaultTimeoutMs = 15_000,
                        MaxOutputBytes = 1024 * 1024,
                        AllowAdminRequest = false,
                        RateLimitPerRequestMinute = 1000,
                        AuditDirectory = Path.Combine(tempRoot, "controller2-audit"),
                    };
                    var controller2 = new AgentControllerRunner(new AgentControllerRunnerOptions
                    {
                        Settings = agentSettings2,
                        DeviceId = controller2Dev.DeviceId!,
                        DeviceSecret = controller2Dev.DeviceSecret!,
                        AccountToken = login.Token!,
                        Identity = DeviceIdentity.Create(),
                        Endpoints = endpoints,
                        TokenProtector = new PassThroughProtector(),
                        TokenPath = Path.Combine(tempRoot, "agent2", "api-token.dat"),
                        Log = _ => { },
                    });
                    await using var controller2Disposable = controller2;
                    if (controller2.HarnessGate is { } gate2)
                    {
                        gate2.ApprovalRequired += req => gate2.Approve(req, [hostId]);
                    }
                    await controller2.StartAsync(cts.Token).ConfigureAwait(false);

                    int sessionsBefore;
                    lock (logGate)
                    {
                        sessionsBefore = hostLogs.Count(m => m.Contains("会话已建立", StringComparison.Ordinal));
                    }
                    var longOut = new StringWriter();
                    var longErr = new StringWriter();
                    Task<HarnessResult> longTask = HarnessCli.ExecuteAsync(new HarnessOptions
                    {
                        Url = $"http://127.0.0.1:{controllerRunner.Port}",
                        Token = controllerRunner.Token,
                        DeviceId = hostId,
                        Command = "sleep 8",
                        Shell = "powershell",
                        TimeoutMs = 15_000,
                        WaitTimeoutMs = 20_000,
                        Out = longOut,
                        Err = longErr,
                    }, cts.Token);
                    await WaitForAsync(() =>
                    {
                        lock (logGate) return hostLogs.Count(m => m.Contains("会话已建立", StringComparison.Ordinal)) > sessionsBefore;
                    }, 10000).ConfigureAwait(false);
                    bool longRunningWhenQuickStarts = !longTask.IsCompleted;
                    var quickOut = new StringWriter();
                    var quickErr = new StringWriter();
                    var quickSw = Stopwatch.StartNew();
                    Task<HarnessResult> quickTask = HarnessCli.ExecuteAsync(new HarnessOptions
                    {
                        Url = $"http://127.0.0.1:{controller2.Port}",
                        Token = controller2.Token,
                        DeviceId = hostId,
                        Command = "printf 'concurrent-ok\\n'",
                        Shell = "powershell",
                        TimeoutMs = 10_000,
                        WaitTimeoutMs = 15_000,
                        Out = quickOut,
                        Err = quickErr,
                    }, cts.Token);
                    // 关键断言：Host 在首会话（8s 长命令）仍运行时已建立第二会话（串行 accept 会等首会话结束后才建立）
                    bool quickEstablishedWhileLongRunning = false;
                    var overlapSw = Stopwatch.StartNew();
                    while (overlapSw.ElapsedMilliseconds < 12000)
                    {
                        lock (logGate)
                        {
                            if (hostLogs.Count(m => m.Contains("会话已建立", StringComparison.Ordinal)) > sessionsBefore + 1)
                            {
                                quickEstablishedWhileLongRunning = !longTask.IsCompleted;
                                break;
                            }
                        }
                        if (longTask.IsCompleted)
                        {
                            break;
                        }
                        await Task.Delay(25).ConfigureAwait(false);
                    }
                    HarnessResult quick = await quickTask.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                    long quickMs = quickSw.ElapsedMilliseconds;
                    HarnessResult longResult = await longTask.WaitAsync(TimeSpan.FromSeconds(25)).ConfigureAwait(false);
                    check("r3-p1-02-concurrent-controller-accept",
                        longRunningWhenQuickStarts && quickEstablishedWhileLongRunning &&
                        quick.Ok && quick.State == "exited" && quick.ExitCode == 0 && quick.Output.Contains("concurrent-ok", StringComparison.Ordinal) &&
                        longResult.Ok && longResult.State == "exited" && longResult.ExitCode == 0,
                        $"quickOk={quick.Ok} quickMs={quickMs} longRunningStart={longRunningWhenQuickStarts} overlap={quickEstablishedWhileLongRunning} longOk={longResult.Ok} longState={longResult.State} quickErr={quick.Error}");
                }
                else
                {
                    check("r3-p1-02-concurrent-controller-accept", false, $"create controller2 device failed: {controller2Dev.Error}");
                }
            }

            // 等待会话关闭落审计
            await Task.Delay(400, cts.Token).ConfigureAwait(false);
            string hostAuditText = ReadAuditFiles(hostAudit.DirectoryPath);
            string controllerAuditText = ReadAuditFiles(agentSettings.AuditDirectory);
            string sid = result.SessionId ?? string.Empty;
            bool hostAuditOk = hostAuditText.Contains("\"event\":\"session_open\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains($"\"sessionId\":\"{sid}\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"scope\":\"logical\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"event\":\"exec_requested\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"event\":\"confirm_result\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"event\":\"exec_finished\"", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"e2e\":true", StringComparison.Ordinal) &&
                               hostAuditText.Contains("\"sameOwner\":true", StringComparison.Ordinal) &&
                               !hostAuditText.Contains("hostchainsecret", StringComparison.Ordinal) &&
                               !hostAuditText.Contains("full-chain-ok", StringComparison.Ordinal);
            bool controllerAuditOk = controllerAuditText.Contains("\"event\":\"exec_requested\"", StringComparison.Ordinal) &&
                                     controllerAuditText.Contains("\"event\":\"exec_finished\"", StringComparison.Ordinal) &&
                                     controllerAuditText.Contains("\"event\":\"harness_approval_required\"", StringComparison.Ordinal) &&
                                     controllerAuditText.Contains("\"event\":\"harness_approved\"", StringComparison.Ordinal) &&
                                     controllerAuditText.Contains(sid, StringComparison.Ordinal) &&
                                     !controllerAuditText.Contains("hostchainsecret", StringComparison.Ordinal);
            check($"fullchain-{tag}-audit-both-sides", hostAuditOk && controllerAuditOk,
                $"hostOk={hostAuditOk} controllerOk={controllerAuditOk} hostLen={hostAuditText.Length} ctrlLen={controllerAuditText.Length} sid={sid}");

            // 清理：Host runner 取消等待
            hostCts.Cancel();
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }
}
