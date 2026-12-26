using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session;
using P2PRemote.Session.Security;

internal static class Program
{
    private static int _pass, _fail;
    private static void Check(string name, bool ok, string detail)
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name} :: {detail}");
    }

    private sealed class StubDirectory : IAccountDeviceDirectory
    {
        public Task<IReadOnlyList<AccountDeviceEntry>> GetDevicesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountDeviceEntry>>(new[]
            {
                new AccountDeviceEntry { DeviceId = "111111111", IsCurrentDevice = true },
                new AccountDeviceEntry { DeviceId = "222222222" },
                new AccountDeviceEntry { DeviceId = "333333333" },
            });
    }
    private sealed class StubTransport : IAgentTransport
    {
        public Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class DeferredSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }
        public void Publish(string eventName, string? sessionId, string? jobId, object data) => Target?.Publish(eventName, sessionId, jobId, data);
    }
    private sealed class FakeResolver : IHarnessProcessResolver
    {
        public HarnessProcessInfo Info { get; } = new("indep-harness.exe", @"C:\fake\indep-harness.exe", 4242, new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero), true);
        public HarnessProcessInfo Resolve(string remoteAddress, int remotePort, int serverPort) => Info;
    }

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        await ScopedApiTestsAsync();
        VideoPolicyTests();
        AuditChainTests();
        Console.WriteLine($"INDEP_FINAL_RESULT pass={_pass} fail={_fail}");
        return _fail == 0 ? 0 : 1;
    }

    // ===== P0-01 scoped API independent checks =====
    private static async Task ScopedApiTestsAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "indep-final-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        AgentApiServer? server = null;
        AgentSessionPool? pool = null;
        try
        {
            var settings = new AgentSettings
            {
                ListenHost = "127.0.0.1",
                ListenPort = 0,
                AllowedDeviceIds = ["222222222", "333333333"],
                CurrentDeviceId = "111111111",
                RateLimitPerRequestMinute = 1000,
                AuditDirectory = Path.Combine(dir, "audit"),
            };
            var tokens = new AgentTokenStore(Path.Combine(dir, "token.dat"), new PassThroughProtector());
            var jobs = new JobStore();
            var audit = new ControllerAuditSink(settings.AuditDirectory);
            var sink = new DeferredSink();
            pool = new AgentSessionPool(settings, new StubTransport(), new StubDirectory(), jobs, audit, sink);
            var resolver = new FakeResolver();
            var store = new AgentHarnessAuthStore(Path.Combine(dir, "harness-auth.json"));
            var gate = new AgentHarnessGate(store, 0, resolver, audit, currentTokenProvider: () => tokens.CurrentToken);
            HarnessApprovalRequest? captured = null;
            int fired = 0;
            gate.ApprovalRequired += req => { Interlocked.Increment(ref fired); captured = req; };
            server = new AgentApiServer(settings, tokens, new StubDirectory(), pool, jobs, audit, harnessGate: gate);
            sink.Target = server;
            server.Start(port => gate.ServerPort = port);
            string token = tokens.CurrentToken!;

            async Task<(int Status, JsonElement Json, string Text)> Send(HttpMethod method, string path, object? body = null)
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(10) };
                using var req = new HttpRequestMessage(method, path.TrimStart('/'));
                req.Headers.Add("Authorization", "Bearer " + token);
                if (body is not null)
                {
                    req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                }
                using var resp = await http.SendAsync(req);
                string text = await resp.Content.ReadAsStringAsync();
                JsonElement el = default;
                try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch { }
                return ((int)resp.StatusCode, el, text);
            }

            // 未审批 → 403 HARNESS_APPROVAL_REQUIRED 且触发 ApprovalRequired 事件（gate 本身正常）
            var (s0, j0, _) = await Send(HttpMethod.Get, "/v1/health");
            await Task.Delay(400);
            string c0s = j0.ValueKind == JsonValueKind.Object && j0.TryGetProperty("code", out var c0) ? (c0.GetString() ?? "") : "";
            Check("p0-01-unapproved-403-and-event-fires", s0 == 403 && c0s == "HARNESS_APPROVAL_REQUIRED" && fired == 1 && captured is not null,
                $"http={s0} code={c0s} fired={fired}");

            // 批准 scope 仅 222222222
            HarnessAuthorization? auth = captured is null ? null : gate.Approve(captured, ["222222222"]);
            Check("p0-01-approve-subset-scope", auth is not null && auth.AllowedDeviceIds.SequenceEqual(["222222222"]), $"granted={auth?.Id}");

            var (s1, j1, t1) = await Send(HttpMethod.Get, "/v1/health");
            Check("p0-01-approved-health-200", s1 == 200, $"http={s1}");

            // settings GET 只返回交集；PATCH 403 HARNESS_SETTINGS_READONLY
            var (s2, j2, _) = await Send(HttpMethod.Get, "/v1/settings");
            var allowed = j2.TryGetProperty("settings", out var st) && st.TryGetProperty("allowedDeviceIds", out var ad)
                ? ad.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string?>();
            Check("p0-01-settings-scoped-read", s2 == 200 && allowed.SequenceEqual(["222222222"]), $"http={s2} allowed={string.Join(",", allowed)}");

            var (s3, j3, _) = await Send(HttpMethod.Patch, "/v1/settings", new { allowedDeviceIds = new[] { "222222222", "333333333" } });
            string c3s = j3.ValueKind == JsonValueKind.Object && j3.TryGetProperty("code", out var c3) ? (c3.GetString() ?? "") : "";
            Check("p0-01-settings-patch-403-readonly", s3 == 403 && c3s == "HARNESS_SETTINGS_READONLY", $"http={s3} code={c3s}");

            var (s4, j4, _) = await Send(HttpMethod.Get, "/v1/settings");
            var allowed2 = j4.TryGetProperty("settings", out var st4) && st4.TryGetProperty("allowedDeviceIds", out var ad4)
                ? ad4.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string?>();
            Check("p0-01-settings-unchanged", allowed2.SequenceEqual(["222222222"]), $"allowed={string.Join(",", allowed2)}");

            // devices 过滤
            var (s5, j5, _) = await Send(HttpMethod.Get, "/v1/devices");
            var devs = j5.TryGetProperty("devices", out var de) ? de.EnumerateArray().Select(x => x.GetProperty("deviceId").GetString()).ToArray() : Array.Empty<string?>();
            Check("p0-01-devices-filtered", s5 == 200 && devs.SequenceEqual(["222222222"]), $"http={s5} devices={string.Join(",", devs)}");

            // audit 显式越权 deviceId → 403；全量按范围过滤
            var (s6, j6, _) = await Send(HttpMethod.Get, "/v1/audit?deviceId=333333333");
            Check("p0-01-audit-out-of-scope-403", s6 == 403, $"http={s6} code={(j6.ValueKind == JsonValueKind.Object && j6.TryGetProperty("code", out var c6) ? c6.GetString() : "")}");
            var (s7, _, _) = await Send(HttpMethod.Get, "/v1/audit?limit=50");
            Check("p0-01-audit-all-scoped-ok", s7 == 200, $"http={s7}");

            // WS：auth 后订阅非范围会话 → DEVICE_NOT_ALLOWED + 关闭 4003
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/v1/events"), CancellationToken.None);
            await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "auth", token })), WebSocketMessageType.Text, true, CancellationToken.None);
            var buf = new byte[8192];
            string first = "";
            for (int i = 0; i < 3; i++)
            {
                var r = await ws.ReceiveAsync(buf, new CancellationTokenSource(2000).Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                first += Encoding.UTF8.GetString(buf, 0, r.Count);
                if (first.Contains("auth_ok")) break;
            }
            Check("p0-01-ws-auth-ok", first.Contains("auth_ok"), first);
            await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "subscribe", sessionId = "ses_000000000000" })), WebSocketMessageType.Text, true, CancellationToken.None);
            string second = "";
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    var r = await ws.ReceiveAsync(buf, new CancellationTokenSource(2000).Token);
                    if (r.MessageType == WebSocketMessageType.Close) { second += $"CLOSE:{(int)(r.CloseStatus ?? 0)}"; break; }
                    second += Encoding.UTF8.GetString(buf, 0, r.Count);
                    if (second.Contains("DEVICE_NOT_ALLOWED")) break;
                }
            }
            catch (Exception ex) { second += ex.GetType().Name; }
            Check("p0-01-ws-out-of-scope-subscribe-denied", second.Contains("DEVICE_NOT_ALLOWED"), second);
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
            if (pool is not null) await pool.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ===== 中继视频策略独立断言 =====
    private static void VideoPolicyTests()
    {
        var relay4K = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Check("video-relay-4k-degrade-2.5k60", relay4K.IsRelay && relay4K.Adaptive && relay4K.TargetWidth == 2560 && relay4K.TargetHeight == 1440 && relay4K.TargetFps == 60 &&
            relay4K.Degraded && relay4K.Notice != null && relay4K.Notice.Contains("2560") && relay4K.InitialBitrateKbps == 500 && relay4K.MinBitrateKbps == 200 && relay4K.MaxBitrateKbps == 800,
            $"target={relay4K.TargetWidth}x{relay4K.TargetHeight}@{relay4K.TargetFps} bitrate={relay4K.InitialBitrateKbps}/{relay4K.MinBitrateKbps}-{relay4K.MaxBitrateKbps} degraded={relay4K.Degraded} notice={relay4K.Notice}");

        var relay25K = VideoStreamPolicy.Resolve("relay", 2560, 1600, 60, 2560, 1600, 60);
        Check("video-relay-2560x1600-60-allowed", !relay25K.Degraded && relay25K.TargetWidth == 2560 && relay25K.TargetHeight == 1600 && relay25K.TargetFps == 60, $"target={relay25K.TargetWidth}x{relay25K.TargetHeight}@{relay25K.TargetFps} degraded={relay25K.Degraded}");

        var relay120 = VideoStreamPolicy.Resolve("relay", 1920, 1080, 120, 1920, 1080, 120);
        Check("video-relay-120fps-degrade-60", relay120.TargetFps == 60 && relay120.Degraded, $"fps={relay120.TargetFps} degraded={relay120.Degraded}");

        var direct4K = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Check("video-direct-4k60-preserved", !direct4K.IsRelay && !direct4K.Degraded && direct4K.TargetWidth == 3840 && direct4K.TargetHeight == 2160 && direct4K.TargetFps == 60 && direct4K.InitialBitrateKbps == 20_000 && !direct4K.Adaptive,
            $"target={direct4K.TargetWidth}x{direct4K.TargetHeight}@{direct4K.TargetFps} bitrate={direct4K.InitialBitrateKbps} degraded={direct4K.Degraded}");

        var directReq = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        var relayReq = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        Check("video-requested-resolution-effective", directReq.TargetWidth == 1920 && directReq.TargetHeight == 1080 && relayReq.TargetWidth == 1920 && relayReq.TargetHeight == 1080,
            $"direct={directReq.TargetWidth}x{directReq.TargetHeight} relay={relayReq.TargetWidth}x{relayReq.TargetHeight}");

        var unknown4K = VideoStreamPolicy.Resolve("unknown", 3840, 2160, 60);
        Check("video-unknown-path-failclosed-relay", unknown4K.IsRelay && unknown4K.TargetWidth == 2560 && unknown4K.TargetHeight == 1440 && unknown4K.InitialBitrateKbps == 500 && unknown4K.Degraded && (unknown4K.Notice ?? "").Contains("fail-closed"),
            $"target={unknown4K.TargetWidth}x{unknown4K.TargetHeight} bitrate={unknown4K.InitialBitrateKbps} degraded={unknown4K.Degraded}");
        Check("video-normalize-path-exact", VideoStreamPolicy.NormalizePath("wlan") == "unknown" && VideoStreamPolicy.NormalizePath("plan") == "unknown" && VideoStreamPolicy.NormalizePath("lan") == "lan" && VideoStreamPolicy.NormalizePath("direct") == "direct",
            $"wlan={VideoStreamPolicy.NormalizePath("wlan")} lan={VideoStreamPolicy.NormalizePath("lan")}");

        // 自适应：500 → 350 → 250 → 200 → fps 30 → 15 → scale 75 → 50；健康 5s 后 +50 至 800
        var a = new RelayAdaptiveBitrateController();
        DateTimeOffset t = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        AdaptiveSample Cong(DateTimeOffset ts) => new(ts, 1.0, 450, 0.12, 600, 400, 800, 20, 20, 50);
        AdaptiveSample Healthy(DateTimeOffset ts) => new(ts, 1.0, 220, 0.002, 80, 20, 60, 1, 64, 60);
        var steps = new List<string>();
        var d1 = a.Evaluate(Cong(t)); steps.Add($"{d1.BitrateKbps}/{d1.Fps}/{d1.ScalePercent}");
        var d2 = a.Evaluate(Cong(t.AddSeconds(2))); steps.Add($"{d2.BitrateKbps}/{d2.Fps}/{d2.ScalePercent}");
        var d3 = a.Evaluate(Cong(t.AddSeconds(4))); steps.Add($"{d3.BitrateKbps}/{d3.Fps}/{d3.ScalePercent}");
        var d4 = a.Evaluate(Cong(t.AddSeconds(6))); steps.Add($"{d4.BitrateKbps}/{d4.Fps}/{d4.ScalePercent}");
        var d5 = a.Evaluate(Cong(t.AddSeconds(8))); steps.Add($"{d5.BitrateKbps}/{d5.Fps}/{d5.ScalePercent}");
        var d6 = a.Evaluate(Cong(t.AddSeconds(10))); steps.Add($"{d6.BitrateKbps}/{d6.Fps}/{d6.ScalePercent}");
        var d7 = a.Evaluate(Cong(t.AddSeconds(12))); steps.Add($"{d7.BitrateKbps}/{d7.Fps}/{d7.ScalePercent}");
        bool ladderOk = d1.BitrateKbps == 350 && d2.BitrateKbps == 250 && d3.BitrateKbps == 200 && d4.Fps == 30 && d5.Fps == 15 && d6.ScalePercent == 75 && d7.ScalePercent == 50 &&
                        d1.Changed && d2.Changed && d3.Changed && d4.Changed && d5.Changed && d6.Changed && d7.Changed;
        Check("video-adaptive-degrade-ladder", ladderOk, string.Join(" -> ", steps));

        DateTimeOffset th = t.AddSeconds(16);
        var probes = new List<string>();
        for (int i = 0; i < 8; i++)
        {
            var dh = a.Evaluate(Healthy(th.AddSeconds(i)));
            if (dh.Changed) probes.Add($"{i}s:{dh.BitrateKbps}kbps/{dh.Fps}fps/{dh.ScalePercent}%");
        }
        Check("video-adaptive-healthy-probe-up", a.CurrentBitrateKbps > 200 && a.CurrentBitrateKbps <= 800 && a.CurrentFps == 15 && a.CurrentScalePercent == 50,
            $"final={a.CurrentBitrateKbps}kbps fps={a.CurrentFps} scale={a.CurrentScalePercent}% changes={string.Join(",", probes)}");
    }

    // ===== AuditChain 独立用例 =====
    private static void AuditChainTests()
    {
        string root = Path.Combine(Path.GetTempPath(), "indep-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string d0 = Path.Combine(root, "ok");
            var log = new HostAuditLog(d0);
            for (int i = 0; i < 5; i++) log.Write("exec_requested", e => { e.JobId = "job_" + i; e.Command = "echo " + i; });
            var baseRes = AuditChain.VerifyDirectory(d0, "agent-host-*.jsonl", "host");
            Check("audit-baseline-pass", baseRes.Ok, $"ok={baseRes.Ok} err={baseRes.Error} entries={baseRes.EntriesChecked}");

            string file = Directory.EnumerateFiles(d0, "agent-host-*.jsonl").First();
            string[] lines = File.ReadAllLines(file);

            string d1 = Path.Combine(root, "tamper"); CopyDir(d0, d1);
            string f1 = Directory.EnumerateFiles(d1, "agent-host-*.jsonl").First();
            File.WriteAllText(f1, File.ReadAllText(f1).Replace("\"session_open\"", "\"session_openX\"").Replace("\"exec_requested\"", "\"exec_requestedX\""));
            var r1 = AuditChain.VerifyDirectory(d1, "agent-host-*.jsonl", "host");
            Check("audit-content-tamper-fail", !r1.Ok, $"ok={r1.Ok} err={r1.Error}");

            string d2 = Path.Combine(root, "trunc"); CopyDir(d0, d2);
            string f2 = Directory.EnumerateFiles(d2, "agent-host-*.jsonl").First();
            File.WriteAllLines(f2, lines.Take(lines.Length - 1));
            var r2 = AuditChain.VerifyDirectory(d2, "agent-host-*.jsonl", "host");
            Check("audit-tail-truncate-fail", !r2.Ok, $"ok={r2.Ok} err={r2.Error}");

            string d3 = Path.Combine(root, "empty"); CopyDir(d0, d3);
            foreach (string f in Directory.EnumerateFiles(d3, "agent-host-*.jsonl").ToList()) File.Delete(f);
            var r3 = AuditChain.VerifyDirectory(d3, "agent-host-*.jsonl", "host");
            Check("audit-delete-all-fail", !r3.Ok && r3.Error == "NO_ENTRIES_BUT_CHECKPOINT", $"ok={r3.Ok} err={r3.Error}");

            string d4 = Path.Combine(root, "nockpt"); CopyDir(d0, d4);
            string f4 = Directory.EnumerateFiles(d4, "agent-host-*.jsonl").First();
            File.WriteAllLines(f4, lines.Take(lines.Length - 1));
            foreach (string cf in Directory.EnumerateFiles(d4, "*checkpoint*").ToList()) File.Delete(cf);
            var r4 = AuditChain.VerifyDirectory(d4, "agent-host-*.jsonl", "host");
            Check("audit-delete-checkpoint-truncate-fail", !r4.Ok, $"ok={r4.Ok} err={r4.Error}");

            string d5 = Path.Combine(root, "prefix"); CopyDir(d0, d5);
            string f5 = Directory.EnumerateFiles(d5, "agent-host-*.jsonl").First();
            File.WriteAllLines(f5, lines.Skip(1));
            var r5 = AuditChain.VerifyDirectory(d5, "agent-host-*.jsonl", "host");
            Check("audit-prefix-delete-fail", !r5.Ok, $"ok={r5.Ok} err={r5.Error}");

            // 删 checkpoint + 截尾后继续写：必须拒绝重锚
            string d6 = Path.Combine(root, "noanchor"); CopyDir(d0, d6);
            string f6 = Directory.EnumerateFiles(d6, "agent-host-*.jsonl").First();
            File.WriteAllLines(f6, lines.Take(lines.Length - 1));
            foreach (string cf in Directory.EnumerateFiles(d6, "*checkpoint*").ToList()) File.Delete(cf);
            var log6 = new HostAuditLog(d6);
            log6.Write("exec_requested", e => { e.JobId = "job_after"; e.Command = "echo after"; });
            var r6 = AuditChain.VerifyDirectory(d6, "agent-host-*.jsonl", "host");
            bool cpRecreated = Directory.EnumerateFiles(d6, "*checkpoint*").Any();
            Check("audit-no-reanchor-after-checkpoint-delete", !r6.Ok && !cpRecreated, $"ok={r6.Ok} err={r6.Error} cpRecreated={cpRecreated} failures={log6.WriteFailures}");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src))
        {
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }
    }
}
