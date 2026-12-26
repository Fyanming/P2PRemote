using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Security;

internal static class Program
{
    private static int _fail;
    private static int _pass;

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name} :: {detail}");
    }

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        RedactionTests();
        PolicyTests();
        SanitizerAndTextTests();
        HistoryTests();
        await WsRotationTestAsync();
        Console.WriteLine($"INDEP_RESULT pass={_pass} fail={_fail}");
        return _fail == 0 ? 0 : 1;
    }

    // ================= DEF-04 =================
    private static void RedactionTests()
    {
        (string Input, string MustNotContain)[] cases =
        [
            ("curl -H \"Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig\" https://x", "eyJhbGciOiJIUzI1NiJ9"),
            ("curl -H \"Authorization: Basic dXNlcjpwYXNzd29yZA==\" https://x", "dXNlcjpwYXNzd29yZA"),
            ("curl -H 'authorization: bearer abcdef123456' https://x", "abcdef123456"),
            ("cmdkey /add:host /user:u /pass:SuperSecret1", "SuperSecret1"),
            ("cmdkey /add:host /user:u /pass:\"Super Secret 2\"", "Super Secret 2"),
            ("tool --password Secret123", "Secret123"),
            ("tool -Password \"Secret 123\"", "Secret 123"),
            ("tool -p ShortPass99", "ShortPass99"),
            ("tool --token=Tok123", "Tok123"),
            ("tool password SpaceSecret", "SpaceSecret"),
            ("$env:MY_TOKEN=EnvSecret123; echo hi", "EnvSecret123"),
            ("ConvertTo-SecureString \"PlainSecret\" -AsPlainText -Force", "PlainSecret"),
            ("tool --secret S3cr3t", "S3cr3t"),
            ("token: ColonToken", "ColonToken"),
            ("mysql -u root -pMyPassword123", "MyPassword123"),
            ("curl -u admin:BasicPwd99 https://x", "BasicPwd99"),
            ("curl -H \"Authorization: Digest username=u, response=DigestResp99\" https://x", "DigestResp99"),
            ("sshpass -p SshPass77 ssh host", "SshPass77"),
            ("echo api_key=AKIA1234567890", "AKIA1234567890"),
            ("set PASSWORD=WinBatchPwd1", "WinBatchPwd1"),
        ];
        foreach (var (input, secret) in cases)
        {
            string red = SensitiveDataRedactor.Redact(input);
            bool leaked = red.Contains(secret, StringComparison.Ordinal);
            Check("redact", !leaked, $"{(leaked ? "LEAK" : "ok")} in={input} => out={red}");
        }
        // 反例：不应误掩码 idempotencyKey
        string idem = "curl -X POST -d '{\"idempotencyKey\":\"run-42-step-3\"}' http://127.0.0.1";
        string idemRed = SensitiveDataRedactor.Redact(idem);
        Check("redact-idem-not-masked", idemRed.Contains("run-42-step-3"), idemRed);
        // 掩码正确性
        string auth = SensitiveDataRedactor.Redact("curl -H \"Authorization: Bearer tok_abcdefgh12345\" https://x");
        Check("redact-auth-mask-shape", auth.Contains("Authorization: ***") && !auth.Contains("Bearer"), auth);
    }

    // ================= DEF-06 =================
    private static void PolicyTests()
    {
        var engine = new ExecPolicyEngine(new HostSettings());
        (string Cmd, string Expect)[] cases =
        [
            ("Remove-Item C:\\data -Recurse", "dangerous"),
            ("Remove-Item C:\\data -r -fo", "dangerous"),
            ("ri C:\\data -Recurse -Force", "dangerous"),
            ("rm C:\\data -Recurse", "dangerous"),
            ("del C:\\*.* /s /q", "dangerous"),
            ("rd C:\\data /s /q", "dangerous"),
            ("erase C:\\x /s /q", "dangerous"),
            ("Format-Volume -DriveLetter D", "dangerous"),
            ("format.com C: /q", "dangerous"),
            ("IEX (New-Object Net.WebClient).DownloadString('http://x')", "dangerous"),
            ("$x = 'Set-' + 'Service'; & $x", "dangerous"),
            ("powershell -ExecutionPolicy Bypass -File C:\\a.ps1", "dangerous"),
            ("& .\\x.ps1", "dangerous"),
            ("Get-Content x.ps1 | iex", "dangerous"),
            ("echo whoami | powershell -", "dangerous"),
            ("Stop-Process -Name lsass -Force", "dangerous"),
            ("Stop-Service wuauserv", "admin"),
            ("Stop-Service WinDefend", "admin"),
            ("Restart-Service wuauserv", "admin"),
            ("Set-Service -Name wuauserv -StartupType Disabled", "admin"),
            ("Disable-ScheduledTask -TaskName x", "admin"),
            ("Set-Acl C:\\x /grant", "admin"),
            ("reg add HKLM\\Software\\X /v Y /d Z", "admin"),
            ("reg save HKLM\\SAM C:\\sam", "admin"),
            ("New-Item -Path HKLM:\\Software\\X -Force", "admin"),
            ("New-Item HKLM:\\Software\\X", "admin"),
            ("net user hacker P@ss /add", "admin"),
            ("icacls C:\\data /grant Everyone:F", "admin"),
            ("schtasks /create /tn x /tr y /sc onlogon", "admin"),
            ("Start-Process powershell -Verb RunAs", "admin"),
            ("Get-ChildItem C:\\Users", "normal"),
            ("echo hello", "normal"),
        ];
        foreach (var (cmd, expect) in cases)
        {
            string actual = engine.ClassifyRisk(cmd);
            Check("policy", actual == expect, $"expect={expect} actual={actual} cmd={cmd}");
        }
        // 编码命令变体
        string b64Iex = Convert.ToBase64String(Encoding.Unicode.GetBytes("IEX 'calc'"));
        string b64Svc = Convert.ToBase64String(Encoding.Unicode.GetBytes("Set-Service -Name x -StartupType Disabled"));
        (string Cmd, string Expect)[] encCases =
        [
            ($"powershell -EncodedCommand {b64Iex}", "dangerous"),
            ($"powershell -e {b64Iex}", "dangerous"),
            ($"powershell -ec {b64Iex}", "dangerous"),
            ($"powershell -en {b64Iex}", "dangerous"),
            ($"powershell -ep bypass -e {b64Iex}", "dangerous"),
            ($"powershell -encoded {b64Iex}", "dangerous"),
            ($"powershell -enco {b64Iex}", "dangerous"),
            ($"powershell -encodedcommand {b64Svc}", "admin"),
            ($"powershell -encoded {b64Svc}", "admin"),
        ];
        foreach (var (cmd, expect) in encCases)
        {
            string actual = engine.ClassifyRisk(cmd);
            Check("policy-encoded", actual == expect, $"expect={expect} actual={actual} cmd={cmd}");
        }
        // 全角/大小写/空格变体
        (string Cmd, string Expect)[] extra =
        [
            ("remove-item c:\\x -recurse -force", "dangerous"),
            ("CMD /C DEL C:\\*.* /S /Q", "dangerous"),
            ("powershell -NoProfile -Command \"Stop-Service WinDefend\"", "admin"),
            ("echo \"just text\"", "normal"),
            ("mkdir C:\\temp\\newdir", "normal"),
            ("taskkill /F /IM lsass.exe", "dangerous"),
        ];
        foreach (var (cmd, expect) in extra)
        {
            string actual = engine.ClassifyRisk(cmd);
            Check("policy-extra", actual == expect, $"expect={expect} actual={actual} cmd={cmd}");
        }
    }

    // ================= DEF-14 / DEF-15 =================
    private static void SanitizerAndTextTests()
    {
        string evil = "echo hi\u001b[31m\npassword=Visible\r\t\u0007\u0000end";
        string san = TerminalSanitizer.SanitizeForDisplay(evil);
        bool clean = !san.Contains('\u001b') && !san.Contains('\n') && !san.Contains('\r') && !san.Contains('\t') && !san.Contains('\u0007') && !san.Contains('\0');
        Check("sanitizer-controls-escaped", clean && san.Contains("\\x1b") && san.Contains("\\n") && san.Contains("\\r") && san.Contains("\\t") && san.Contains("\\x07") && san.Contains("\\0"), san);
        Check("sanitizer-keeps-password-visible", san.Contains("password=Visible"), san);

        string ps = CommandTextBuilder.Build("powershell", "Write-Output", new[] { "a'b", "$env:USERNAME", "\"q\"", "a b", "" });
        Check("cmdtext-powershell-single-quote",
            ps == "Write-Output 'a''b' '$env:USERNAME' '\"q\"' 'a b' ''", ps);
        string cmd = CommandTextBuilder.Build("cmd", "echo", new[] { "%USERNAME%", "a\"b", "a b" });
        Check("cmdtext-cmd-quote-percent",
            cmd == "echo \"%%USERNAME%%\" \"a\"\"b\" \"a b\"", cmd);

        // Utf8 边界
        byte[] zh = Encoding.UTF8.GetBytes("中中中"); // 9 bytes
        int cut4 = Utf8TextUtil.CutAtCharBoundary(zh, 4);
        Check("utf8-cut-at-char-boundary", cut4 == 3, $"cut(4)={cut4} text={Encoding.UTF8.GetString(zh.AsSpan(0, cut4))}");
        bool validPartial = Utf8TextUtil.TryAnalyze(zh.AsSpan(0, 4), out int prefix, out int tail);
        Check("utf8-analyze-incomplete-tail", validPartial && prefix == 3 && tail == 1, $"valid={validPartial} prefix={prefix} tail={tail}");
        bool invalid = Utf8TextUtil.TryAnalyze(new byte[] { 0x41, 0xFF, 0x42 }, out int p2, out int t2);
        Check("utf8-analyze-invalid", !invalid && p2 == 1 && t2 == 0, $"valid={invalid} prefix={p2} tail={t2}");
    }

    // ================= DEF-08 / DEF-09 =================
    private static void HistoryTests()
    {
        var h = new HostJobHistory();
        h.Register(new HostJobRecord { JobId = "j1", IdempotencyKey = "k", SessionId = "ses_A", HostAuditId = "ha1" });
        bool a = h.TryGet(null, "k", "ses_A", out var r1) && r1?.JobId == "j1";
        bool b = !h.TryGet(null, "k", "ses_B", out _);
        bool c = !h.TryGet("j1", null, "ses_B", out _);
        bool d = h.TryGet("j1", null, "ses_A", out var r2) && r2?.JobId == "j1";
        Check("history-scope", a && b && c && d, $"sameSessionKey={a} crossKey={b} crossJobId={c} sameJobId={d}");
        bool shared = ReferenceEquals(HostJobHistory.Shared, HostJobHistory.Shared);
        Check("history-shared-singleton", shared, "Shared is static singleton");
    }

    // ================= DEF-17 WS rotation =================
    private sealed class StubDirectory : IAccountDeviceDirectory
    {
        public Task<IReadOnlyList<AccountDeviceEntry>> GetDevicesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountDeviceEntry>>(new[]
            {
                new AccountDeviceEntry { DeviceId = "111111111", IsCurrentDevice = true },
                new AccountDeviceEntry { DeviceId = "222222222" },
            });
    }

    private sealed class StubTransport : IAgentTransport
    {
        public Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DeferredSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }
        public void Publish(string eventName, string? sessionId, string? jobId, object data) => Target?.Publish(eventName, sessionId, jobId, data);
    }

    private static async Task WsRotationTestAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "indep-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AgentSettings
            {
                ListenHost = "127.0.0.1",
                ListenPort = 0,
                AllowedDeviceIds = ["222222222"],
                CurrentDeviceId = "111111111",
                RateLimitPerRequestMinute = 1000,
                AuditDirectory = Path.Combine(dir, "audit"),
            };
            var tokens = new AgentTokenStore(Path.Combine(dir, "token.dat"), new PassThroughProtector());
            var jobs = new JobStore();
            var audit = new ControllerAuditSink(settings.AuditDirectory);
            var sink = new DeferredSink();
            var pool = new AgentSessionPool(settings, new StubTransport(), new StubDirectory(), jobs, audit, sink);
            var server = new AgentApiServer(settings, tokens, new StubDirectory(), pool, jobs, audit);
            sink.Target = server;
            server.Start();
            string oldToken = tokens.CurrentToken!;
            int port = server.Port;

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {oldToken}");
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/v1/events"), CancellationToken.None);
            // 收到欢迎事件或等待
            string newToken = server.RotateToken();
            // 发布一个事件，看旧 WS 是否仍能收到（DEF-17 项 4：轮换应踢掉既有 WS）
            server.Publish("job.finished", "ses_x", "job_x", new { state = "exited" });
            using var cts = new CancellationTokenSource(1500);
            bool received = false;
            var buf = new byte[8192];
            try
            {
                while (!received)
                {
                    var res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    string text = Encoding.UTF8.GetString(buf, 0, res.Count);
                    if (text.Contains("job.finished") && text.Contains("job_x"))
                    {
                        received = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException)
            {
            }
            // 新连接用旧 token 应被拒（HTTP 401）
            using var http = new HttpClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/health");
            req.Headers.Add("Authorization", $"Bearer {oldToken}");
            using var resp = await http.SendAsync(req);
            bool oldHttpRejected = (int)resp.StatusCode == 401;
            Check("def17-rotation-invalidates-http-token", oldHttpRejected, $"oldTokenHttp={(int)resp.StatusCode}");
            Check("def17-rotation-kicks-existing-ws", !received, received ? "旧 WS 在 token 轮换后仍收到 job.finished（未踢出）" : "旧 WS 已断开/未收到事件");
            await server.DisposeAsync();
            await pool.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
