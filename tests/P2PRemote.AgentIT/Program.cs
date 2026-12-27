using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session.Channel4;
using P2PRemote.Transport;

namespace P2PRemote.AgentIT;

internal static class Program
{
    private static readonly List<(string Name, bool Ok, string? Detail)> Checks = new();
    private static JsonElement _contracts;

    private static void Check(string name, bool ok, string? detail = null)
    {
        Checks.Add((name, ok, detail));
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
    }

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "harness")
        {
            var opts = CliOptions.Parse(args.Skip(1));
            var result = await HarnessCli.ExecuteAsync(new HarnessOptions
            {
                Url = opts.Require("url"),
                Token = opts.Require("token"),
                DeviceId = opts.Require("device"),
                Command = opts.TryGet("command", out string? cmd) && !string.IsNullOrEmpty(cmd) ? cmd : "echo hello",
                Shell = opts.TryGet("shell", out string? shell) && !string.IsNullOrEmpty(shell) ? shell : "powershell",
                Cwd = opts.TryGet("cwd", out string? cwd) ? cwd : null,
                TimeoutMs = opts.GetInt("timeout", 60_000),
                WaitTimeoutMs = opts.GetInt("wait-timeout", 20_000),
            }).ConfigureAwait(false);
            Console.WriteLine($"HARNESS_RESULT {(result.Ok ? "PASS" : "FAIL")} state={result.State} exitCode={result.ExitCode} job={result.JobId}{(result.Error is null ? "" : " error=" + result.Error)}");
            return result.Ok ? 0 : 1;
        }
        if (args.Length > 0 && args[0] == "serve-demo")
        {
            return await ServeDemoAsync(CliOptions.Parse(args.Skip(1))).ConfigureAwait(false);
        }
        if (args.Length > 0 && args[0] == "winsmoke")
        {
            return await WindowsSmoke.RunAsync().ConfigureAwait(false);
        }

        _contracts = LoadContracts();
        Console.WriteLine("=== P2PRemote Agent 操作客户端集成测试（最小垂直切片） ===");
        await RunTest("本机 API 鉴权/安全/WS", TestAuthSecurityAsync);
        await RunTest("会话/执行/流式输出/确认/取消/超时/截断/队列/审计/设置", TestSessionAndExecAsync);
        await RunTest("管理员模式（默认关/会话级/本机确认）", TestAdminModeAsync);
        await RunTest("被控端总开关与连接错误映射", TestAgentDisabledAndErrorMappingAsync);
        await RunTest("断线重连对账（终态补回执 / unknown 不重跑 / at-most-once）", TestReconnectAsync);
        await RunTest("信道 4 直连协议（幂等去重/job_status/版本与错误）", TestChannel4DirectAsync);
        await RunTest("模拟 Harness CLI 端到端", TestHarnessCliAsync);
        await RunTest("缺陷报告回归（DEF-01~DEF-23 客户端归属项）", () => DefectRegressionTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));
        await RunTest("生产全链路 E2E（Harness→API→PPE1 加密会话→信道4→Host 确认→输出→审计）", () => FullChainTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));
        await RunTest("HARNESS_APPROVAL_REQUIRED 首次接入门控（403/进程指纹/设备范围/WS/轮换清空/审计）", () => HarnessGateTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));
        await RunTest("审计 HMAC-SHA256 哈希链（写入/校验/篡改/删除/截断/检查点/旧格式/缺密钥）", () => AuditChainTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));
        await RunTest("R3 缺陷回归（Harness 全路径范围/Agent-only/管理员联动/审计链严格校验/Console/并发/脱敏）", () => R3RegressionTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));
        await RunTest("NEW-R5-01 WPF Host/App WAN 设备身份与 offer e2e:true（直连+强制中继）", () => WpfParityTests.RunAsync((name, ok, detail) => Check(name, ok, detail)));

        Console.WriteLine();
        int failed = Checks.Count(c => !c.Ok);
        Console.WriteLine($"AGENTIT_RESULT {(failed == 0 ? "PASS" : "FAIL")} ({Checks.Count - failed}/{Checks.Count})");
        return failed == 0 ? 0 : 1;
    }

    private static async Task RunTest(string name, Func<Task> test)
    {
        Console.WriteLine();
        Console.WriteLine($"--- {name} ---");
        try
        {
            await test().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Check(name + " 未预期异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static JsonElement LoadContracts()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "tests", "contracts", "api_contracts.json");
            if (File.Exists(candidate))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(candidate));
                return doc.RootElement.Clone();
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException("未找到 tests/contracts/api_contracts.json");
    }

    private static bool HasRequired(JsonElement element, string[] required, out string missing)
    {
        foreach (string name in required)
        {
            if (!element.TryGetProperty(name, out _))
            {
                missing = name;
                return false;
            }
        }
        missing = string.Empty;
        return true;
    }

    private static string[] RequiredFields(string contractKey, string field = "required")
    {
        if (_contracts.TryGetProperty("responses", out var responses) &&
            responses.TryGetProperty(contractKey, out var node) &&
            node.TryGetProperty(field, out var arr))
        {
            return arr.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        }
        return Array.Empty<string>();
    }

    private static bool ValidateResponse(string contractKey, JsonElement body, out string detail, string field = "required")
    {
        string[] required = RequiredFields(contractKey, field);
        bool ok = required.Length == 0 || HasRequired(body, required, out _);
        detail = ok ? string.Empty : $"缺少字段: {required.First(f => !body.TryGetProperty(f, out _))}";
        return ok;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsEvent(JsonElement e, string? eventName = null, string? jobId = null)
    {
        if (!e.TryGetProperty("type", out var t) || t.GetString() != "event")
        {
            return false;
        }
        if (eventName is not null && Str(e, "event") != eventName)
        {
            return false;
        }
        if (jobId is not null && Str(e, "jobId") != jobId)
        {
            return false;
        }
        return true;
    }

    private static List<JsonElement> JobEvents(TestWsClient ws, string jobId, int fromIndex = 0)
    {
        List<JsonElement> all = ws.Events;
        return all.Skip(fromIndex).Where(e => IsEvent(e, null, jobId)).ToList();
    }

    private static async Task<string> RawHttpAsync(int port, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request)).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static string ReadAllAuditFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return string.Empty;
        }
        var sb = new StringBuilder();
        foreach (string file in Directory.EnumerateFiles(directory, "*.jsonl").OrderBy(f => f))
        {
            sb.AppendLine(File.ReadAllText(file));
        }
        return sb.ToString();
    }

    private static async Task<(int Status, JsonElement Resp, string JobId)> StartJobAsync(
        TestEnv env, TestWsClient ws, string sessionId, object body, int waitTimeoutMs = 12_000)
    {
        int status;
        JsonElement resp;
        int attempts = 0;
        while (true)
        {
            (status, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec", body).ConfigureAwait(false);
            if (status == 202 || status != 429 || attempts++ >= 20)
            {
                break;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        if (status != 202)
        {
            return (status, resp, string.Empty);
        }
        string jobId = resp.GetProperty("jobId").GetString()!;
        await ws.WaitForAsync(e => IsEvent(e, "job.finished", jobId) || IsEvent(e, "job.denied", jobId), waitTimeoutMs, 0).ConfigureAwait(false);
        return (status, resp, jobId);
    }

    // ================= 1. 本机 API 鉴权/安全/WS =================

    private static async Task TestAuthSecurityAsync()
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions());
        int port = env.Server.Port;
        string validToken = env.Token;

        // 无 token（原始 HTTP）
        string noToken = await RawHttpAsync(port,
            $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
        Check("api-no-token-401", noToken.StartsWith("HTTP/1.1 401", StringComparison.Ordinal) && noToken.Contains("TOKEN_MISSING"), noToken.Split('\n')[0].Trim());

        var (badTokenStatus, badTokenBody) = await env.RequestAsync(HttpMethod.Get, "/v1/health", tokenOverride: "deadbeef");
        Check("api-invalid-token-401", badTokenStatus == 401 && Str(badTokenBody, "code") == "TOKEN_INVALID", $"http={badTokenStatus}");

        string oldToken = validToken;
        string newToken = env.Server.RotateToken();
        var (oldStatus, oldBody) = await env.RequestAsync(HttpMethod.Get, "/v1/health", tokenOverride: oldToken);
        var (newStatus, newBody) = await env.RequestAsync(HttpMethod.Get, "/v1/health", tokenOverride: newToken);
        Check("api-token-rotation", oldStatus == 401 && Str(oldBody, "code") == "TOKEN_INVALID" && newStatus == 200 && newBody.GetProperty("ok").GetBoolean(),
            $"old={oldStatus} new={newStatus}");

        string tokenQuery = await RawHttpAsync(port,
            $"GET /v1/health?token={newToken} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {newToken}\r\nConnection: close\r\n\r\n");
        Check("api-token-in-query-rejected", tokenQuery.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && tokenQuery.Contains("VALIDATION_ERROR"));

        string badHost = await RawHttpAsync(port,
            $"GET /v1/health HTTP/1.1\r\nHost: evil.example\r\nAuthorization: Bearer {newToken}\r\nConnection: close\r\n\r\n");
        Check("api-host-header-validation", badHost.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && badHost.Contains("Host"), badHost.Split('\n')[0].Trim());

        string badHostPort = await RawHttpAsync(port,
            $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:1\r\nAuthorization: Bearer {newToken}\r\nConnection: close\r\n\r\n");
        Check("api-host-header-wrong-port-rejected", badHostPort.StartsWith("HTTP/1.1 400", StringComparison.Ordinal));

        string bigBody = await RawHttpAsync(port,
            $"POST /v1/sessions HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {newToken}\r\nContent-Type: application/json\r\nContent-Length: 70000\r\nConnection: close\r\n\r\n");
        Check("api-body-too-large-rejected", bigBody.StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && bigBody.Contains("64 KiB"), bigBody.Split('\n')[0].Trim());

        // 无 CORS 通配头
        string healthRaw = await RawHttpAsync(port,
            $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {newToken}\r\nConnection: close\r\n\r\n");
        Check("api-no-cors-wildcard", !healthRaw.Contains("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase));

        // WS 头鉴权
        bool headerWsOk;
        try
        {
            await using var wsHeader = await TestWsClient.ConnectAsync(port, newToken);
            headerWsOk = wsHeader.Socket.State == System.Net.WebSockets.WebSocketState.Open;
        }
        catch
        {
            headerWsOk = false;
        }
        Check("ws-auth-header", headerWsOk);

        // WS 首帧鉴权
        bool frameAuthOk;
        try
        {
            await using var wsFrame = await TestWsClient.ConnectAsync(port, null);
            frameAuthOk = await wsFrame.SendAuthAsync(newToken);
        }
        catch
        {
            frameAuthOk = false;
        }
        Check("ws-auth-first-frame", frameAuthOk);

        // WS 无效首帧 token → 关闭 4001
        bool invalidFrameClosed;
        int invalidCloseCode = 0;
        try
        {
            await using var wsBad = await TestWsClient.ConnectAsync(port, null);
            await wsBad.SendAsync(new { type = "auth", token = "bad-token" });
            await wsBad.WaitClosedAsync(2500);
            invalidCloseCode = wsBad.CloseStatus is { } cs ? (int)cs : 0;
            invalidFrameClosed = invalidCloseCode == 4001;
        }
        catch
        {
            invalidFrameClosed = false;
        }
        Check("ws-auth-invalid-first-frame-close-4001", invalidFrameClosed, $"close={invalidCloseCode}");

        // WS 头 token 无效 → HTTP 401（升级前）
        string badWsHeader = await RawHttpAsync(port,
            $"GET /v1/events HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nAuthorization: Bearer bad-token\r\n\r\n");
        Check("ws-auth-invalid-header-401", badWsHeader.StartsWith("HTTP/1.1 401", StringComparison.Ordinal) && badWsHeader.Contains("TOKEN_INVALID"));

        // WS 首帧认证超时（5 秒）关闭 4001
        bool timeoutClosed = false;
        int timeoutCloseCode = 0;
        try
        {
            await using var wsTimeout = await TestWsClient.ConnectAsync(port, null);
            await wsTimeout.WaitClosedAsync(7000);
            timeoutCloseCode = wsTimeout.CloseStatus is { } cs2 ? (int)cs2 : 0;
            timeoutClosed = timeoutCloseCode == 4001;
        }
        catch
        {
            timeoutClosed = false;
        }
        Check("ws-auth-first-frame-timeout-close-4001", timeoutClosed, $"close={timeoutCloseCode}");

        // 限流
        await using TestEnv rl = await TestEnv.StartAsync(new TestEnvOptions { RateLimitPerRequestMinute = 2 });
        var (r1, _) = await rl.RequestAsync(HttpMethod.Get, "/v1/health");
        var (r2, _) = await rl.RequestAsync(HttpMethod.Get, "/v1/health");
        var (r3, body3) = await rl.RequestAsync(HttpMethod.Get, "/v1/health");
        Check("api-rate-limit-429", r1 == 200 && r2 == 200 && r3 == 429 && Str(body3, "code") == "RATE_LIMITED" &&
            body3.TryGetProperty("retryAfterMs", out var ra) && ra.GetInt32() > 0, $"statuses={r1}/{r2}/{r3}");
    }

    // ================= 2. 会话/执行/确认/取消/超时/截断/队列/审计/设置 =================

    private static async Task TestSessionAndExecAsync()
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions { ConfirmTimeoutMs = 3000 });
        env.Settings.AllowedDeviceIds.Add("999999999");
        object visibilitySync = new();
        bool visibilityDuringConfirm = false;
        string? summaryDuringConfirm = null;
        env.ConfirmPrompt.OnCommand = async (req, ct) =>
        {
            lock (visibilitySync)
            {
                visibilityDuringConfirm = env.Visibility.IsVisible && env.Visibility.CurrentJobSummary is not null;
                summaryDuringConfirm = env.Visibility.CurrentJobSummary;
            }
            if (req.Command.Contains("TIMEOUT_CMD", StringComparison.Ordinal))
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return HostConfirmDecision.TimedOut;
                }
            }
            if (req.Command.Contains("REJECT", StringComparison.Ordinal) || req.Command.Contains("Remove-Item", StringComparison.Ordinal))
            {
                return HostConfirmDecision.Rejected;
            }
            return HostConfirmDecision.Allowed;
        };

        // health / devices / settings 契约字段
        var (healthStatus, health) = await env.RequestAsync(HttpMethod.Get, "/v1/health");
        Check("contract-health", healthStatus == 200 && ValidateResponse("health", health, out _), health.GetRawText());
        var (devStatus, devices) = await env.RequestAsync(HttpMethod.Get, "/v1/devices");
        JsonElement firstDevice = devices.GetProperty("devices")[0];
        Check("devices-list-contract", devStatus == 200 && ValidateResponse("devices", devices, out _) &&
            ValidateResponse("devices", firstDevice, out _, "itemRequired") &&
            devices.GetProperty("devices").EnumerateArray().All(d => Str(d, "presence") == "unknown") &&
            devices.GetProperty("devices").EnumerateArray().Any(d => d.GetProperty("isCurrentDevice").GetBoolean()),
            $"count={devices.GetProperty("devices").GetArrayLength()}");
        var (setStatus, settingsBody) = await env.RequestAsync(HttpMethod.Get, "/v1/settings");
        Check("settings-get-contract", setStatus == 200 && ValidateResponse("settings", settingsBody, out _) &&
            ValidateResponse("settings", settingsBody.GetProperty("settings"), out _, "itemRequired"));

        // 会话错误码
        var (stBad, badBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "123" });
        Check("session-invalid-deviceid-400", stBad == 400 && Str(badBody, "code") == "VALIDATION_ERROR" &&
            ValidateResponse("error", badBody, out _), badBody.GetRawText());
        var (stNotAllowed, notAllowedBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "333333333", waitMs = 1000 });
        Check("session-device-not-allowed-403", stNotAllowed == 403 && Str(notAllowedBody, "code") == "DEVICE_NOT_ALLOWED", notAllowedBody.GetRawText());
        var (stCross, crossBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "999999999", waitMs = 1000 });
        Check("session-cross-account-not-allowed-403", stCross == 403 && Str(crossBody, "code") == "CROSS_ACCOUNT_NOT_ALLOWED", crossBody.GetRawText());
        var (stNotFound, notFoundBody) = await env.RequestAsync(HttpMethod.Get, "/v1/sessions/ses_doesnotexist");
        Check("session-not-found-404", stNotFound == 404 && Str(notFoundBody, "code") == "NOT_FOUND");

        // 建立会话（同账号）
        var (openStatus, openBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
        Check("session-open-connected", openStatus is 200 or 201 && Str(openBody, "state") == "connected" &&
            ValidateResponse("session", openBody, out _) &&
            ValidateResponse("session", openBody.GetProperty("capabilities"), out _, "capabilitiesRequired") &&
            ValidateResponse("session", openBody.GetProperty("policy"), out _, "policyRequired") &&
            openBody.GetProperty("capabilities").GetProperty("requirePerCommandConfirm").GetBoolean() &&
            !openBody.GetProperty("capabilities").GetProperty("unattendedAllowed").GetBoolean() &&
            openBody.GetProperty("policy").GetProperty("agentEnabled").GetBoolean(),
            $"http={openStatus} state={Str(openBody, "state")}");
        string sessionId = Str(openBody, "sessionId") ?? string.Empty;
        var (reuseStatus, reuseBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 5000 });
        Check("session-reuse-same-device", reuseStatus == 200 && reuseBody.GetProperty("reused").GetBoolean() &&
            Str(reuseBody, "sessionId") == sessionId, $"http={reuseStatus} reused={reuseBody.GetProperty("reused")}");
        var (listStatus, listBody) = await env.RequestAsync(HttpMethod.Get, "/v1/sessions");
        Check("session-list", listStatus == 200 && listBody.GetProperty("sessions").EnumerateArray().Any(s => Str(s, "sessionId") == sessionId));
        var (getStatus, getBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}");
        Check("session-get", getStatus == 200 && Str(getBody, "sessionId") == sessionId && Str(getBody, "state") == "connected");
        Check("session-visibility-active", env.Visibility.IsVisible && env.Visibility.ActiveSessionCount == 1);
        var (polStatus, polBody) = await env.RequestAsync(HttpMethod.Get, "/v1/devices/222222222/policy");
        Check("device-policy-connected", polStatus == 200 && !polBody.GetProperty("stale").GetBoolean() &&
            polBody.GetProperty("capabilities").GetProperty("exec").GetBoolean());
        var (polStaleStatus, polStaleBody) = await env.RequestAsync(HttpMethod.Get, "/v1/devices/333333333/policy");
        Check("device-policy-unknown-stale", polStaleStatus == 200 && polStaleBody.GetProperty("stale").GetBoolean() &&
            polStaleBody.GetProperty("policy").ValueKind == JsonValueKind.Null);

        await using TestWsClient ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);

        // ---- 允许执行 + 流式输出 + 事件序列 + 可见性 + 审计 ----
        {
            int start = ws.EventCount;
            string command = "echo out-ALLOW; echo OUT_\"\"MARKER_ONE; echo err-ALLOW 1>&2; echo done";
            var (status, resp, jobId) = await StartJobAsync(env, ws, sessionId, new
            {
                command,
                shell = "powershell",
                timeoutMs = 5000,
                maxOutputBytes = 4096,
                idempotencyKey = "allow-1",
                reason = "列出用户目录",
            });
            Check("exec-accepted-202", status == 202 && ValidateResponse("execAccepted", resp, out _), resp.GetRawText());
            List<JsonElement> events = JobEvents(ws, jobId, start);
            var names = events.Select(e => Str(e, "event") ?? "").ToList();
            int idxWaiting = names.IndexOf("job.waiting_confirm");
            int idxState = names.IndexOf("job.state");
            int idxOutput = names.IndexOf("job.output");
            int idxFinished = names.IndexOf("job.finished");
            Check("ws-event-order", idxWaiting >= 0 && idxState > idxWaiting && idxOutput > idxWaiting && idxFinished > idxOutput,
                string.Join(",", names));
            JsonElement waitingEvent = events.First(e => Str(e, "event") == "job.waiting_confirm");
            JsonElement waitingData = waitingEvent.GetProperty("data");
            string[] waitingRequired = _contracts.GetProperty("events").GetProperty("waitingConfirmRequired").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Check("ws-waiting-confirm-contract", HasRequired(waitingData, waitingRequired, out _) && Str(waitingData, "riskLevel") == "normal",
                waitingData.GetRawText());
            JsonElement finishedEvent = events.First(e => Str(e, "event") == "job.finished");
            JsonElement finishedData = finishedEvent.GetProperty("data");
            string[] finishedRequired = _contracts.GetProperty("events").GetProperty("jobFinishedRequired").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Check("ws-job-finished-contract", HasRequired(finishedData, finishedRequired, out _) && Str(finishedData, "state") == "exited" &&
                finishedData.GetProperty("exitCode").GetInt32() == 0 && finishedData.GetProperty("truncated").GetBoolean() == false &&
                (Str(finishedData, "hostAuditId") ?? "").StartsWith("ha_", StringComparison.Ordinal),
                finishedData.GetRawText());
            string stdout = string.Concat(events.Where(e => Str(e, "event") == "job.output" && Str(e.GetProperty("data"), "stream") == "stdout")
                .Select(e => Str(e.GetProperty("data"), "data")));
            string stderr = string.Concat(events.Where(e => Str(e, "event") == "job.output" && Str(e.GetProperty("data"), "stream") == "stderr")
                .Select(e => Str(e.GetProperty("data"), "data")));
            Check("exec-stream-stdout-stderr", stdout.Contains("out-ALLOW") && stdout.Contains("OUT_MARKER_ONE") && stdout.Contains("done") && stderr.Contains("err-ALLOW"),
                $"stdout={stdout.Replace("\n", "\\n")} stderr={stderr.Replace("\n", "\\n")}");
            JsonElement outputEvent = events.First(e => Str(e, "event") == "job.output");
            string[] jobOutputRequired = _contracts.GetProperty("events").GetProperty("jobOutputRequired").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Check("ws-job-output-contract", HasRequired(outputEvent.GetProperty("data"), jobOutputRequired, out _));

            lock (visibilitySync)
            {
                Check("host-visible-indicator-during-confirm", visibilityDuringConfirm && !string.IsNullOrEmpty(summaryDuringConfirm), summaryDuringConfirm);
            }
            await Task.Delay(100);
            Check("host-visible-indicator-cleared-after-job", env.Visibility.IsVisible && env.Visibility.CurrentJobSummary is null,
                $"summary={env.Visibility.CurrentJobSummary ?? "(null)"}");

            var (jobStatus, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            Check("job-get-contract", jobStatus == 200 && ValidateResponse("job", jobBody, out _) &&
                ValidateResponse("job", job, out _, "itemRequired") &&
                Str(job, "state") == "exited" && job.GetProperty("exitCode").GetInt32() == 0 &&
                job.GetProperty("outputBytes").GetInt64() > 0 && !job.GetProperty("truncated").GetBoolean() &&
                Str(job, "hostAuditId") == Str(finishedData, "hostAuditId") &&
                Str(job.GetProperty("confirm"), "result") == "allowed" &&
                job.GetProperty("error").ValueKind == JsonValueKind.Null,
                job.GetRawText());

            var (outStatus, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
            Check("job-output-contract", outStatus == 200 && ValidateResponse("output", outBody, out _) &&
                ValidateResponse("output", outBody.GetProperty("chunks")[0], out _, "chunkRequired") &&
                outBody.GetProperty("eof").GetBoolean() &&
                outBody.GetProperty("chunks").GetArrayLength() == outBody.GetProperty("nextSeq").GetInt64(),
                $"chunks={outBody.GetProperty("chunks").GetArrayLength()} nextSeq={outBody.GetProperty("nextSeq").GetInt64()}");
            long nextSeq = outBody.GetProperty("nextSeq").GetInt64();
            if (nextSeq >= 2)
            {
                var (_, tailBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=1");
                JsonElement firstChunk = tailBody.GetProperty("chunks")[0];
                Check("job-output-afterSeq", firstChunk.GetProperty("seq").GetInt64() == 1 &&
                    tailBody.GetProperty("chunks").GetArrayLength() == nextSeq - 1,
                    $"first_seq={firstChunk.GetProperty("seq").GetInt64()}");
            }
            var (badSeqStatus, badSeqBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=-1");
            Check("job-output-invalid-afterSeq-400", badSeqStatus == 400 && Str(badSeqBody, "code") == "VALIDATION_ERROR");
            var (notFoundJobStatus, notFoundJobBody) = await env.RequestAsync(HttpMethod.Get, "/v1/jobs/job_unknown");
            Check("job-not-found-404", notFoundJobStatus == 404 && Str(notFoundJobBody, "code") == "NOT_FOUND");

            string hostAuditText = ReadAllAuditFiles(env.HostAudit.DirectoryPath);
            Check("host-audit-events-complete",
                hostAuditText.Contains("\"event\":\"session_open\"") &&
                hostAuditText.Contains("\"event\":\"exec_requested\"") &&
                hostAuditText.Contains("\"event\":\"confirm_shown\"") &&
                hostAuditText.Contains("\"event\":\"confirm_result\"") &&
                hostAuditText.Contains("\"event\":\"exec_started\"") &&
                hostAuditText.Contains("\"event\":\"exec_finished\"") &&
                hostAuditText.Contains(Str(job, "hostAuditId") ?? "__missing__") &&
                hostAuditText.Contains("\"commandSha256\"") &&
                hostAuditText.Contains("\"policyVersion\":1") &&
                hostAuditText.Contains("\"exitCode\":0"));
            Check("host-audit-no-output-fulltext", !hostAuditText.Contains("OUT_MARKER_ONE", StringComparison.Ordinal),
                "host audit 不应包含 stdout 全文");
            var (auditStatus, auditBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/audit?jobId={jobId}&limit=200");
            List<string> auditEvents = auditBody.GetProperty("items").EnumerateArray().Select(i => Str(i, "event") ?? "").ToList();
            Check("controller-audit-query", auditStatus == 200 && ValidateResponse("audit", auditBody, out _) &&
                auditBody.GetProperty("items").GetArrayLength() > 0 &&
                auditEvents.Contains("exec_requested") && auditEvents.Contains("confirm_result") &&
                auditEvents.Contains("exec_finished") && auditEvents.Contains("job_state") &&
                ValidateResponse("audit", auditBody.GetProperty("items")[0], out _, "itemRequired"),
                string.Join(",", auditEvents.Distinct()));
        }

        // ---- 敏感信息脱敏 ----
        {
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new
            {
                command = "echo password=supersecret123",
                timeoutMs = 5000,
            });
            Check("exec-sensitive-command-finished", status == 202 && jobId.Length > 0);
            string hostAuditText = ReadAllAuditFiles(env.HostAudit.DirectoryPath);
            string controllerAuditText = ReadAllAuditFiles(env.AuditSink.DirectoryPath);
            Check("audit-redacts-password",
                !hostAuditText.Contains("supersecret123", StringComparison.Ordinal) &&
                !controllerAuditText.Contains("supersecret123", StringComparison.Ordinal) &&
                hostAuditText.Contains("password=***"),
                "审计中口令已掩码，不落明文");
        }

        // ---- 本机拒绝 ----
        {
            int start = ws.EventCount;
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "echo REJECT_CMD", timeoutMs = 5000 });
            JsonElement denied = await ws.WaitForAsync(e => IsEvent(e, "job.denied", jobId), 3000, start);
            string[] deniedRequired = _contracts.GetProperty("events").GetProperty("deniedRequired").EnumerateArray().Select(x => x.GetString()!).ToArray();
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            Check("exec-confirm-rejected", status == 202 && HasRequired(denied.GetProperty("data"), deniedRequired, out _) &&
                Str(denied.GetProperty("data"), "code") == "USER_REJECTED" &&
                Str(job, "state") == "denied" && Str(job.GetProperty("error"), "code") == "USER_REJECTED" &&
                Str(job.GetProperty("confirm"), "result") == "rejected",
                job.GetRawText());
            var (oStatus, oBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
            Check("denied-job-output-eof-empty", oStatus == 200 && oBody.GetProperty("chunks").GetArrayLength() == 0 && oBody.GetProperty("eof").GetBoolean());
        }

        // ---- 本机确认超时 ----
        {
            env.HostSettings.ConfirmTimeoutMs = 200;
            int start = ws.EventCount;
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "echo TIMEOUT_CMD", timeoutMs = 5000 });
            env.HostSettings.ConfirmTimeoutMs = 3000;
            JsonElement denied = await ws.WaitForAsync(e => IsEvent(e, "job.denied", jobId), 3000, start);
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            Check("exec-confirm-timeout", status == 202 && Str(denied.GetProperty("data"), "code") == "CONFIRM_TIMEOUT" &&
                Str(jobBody.GetProperty("job"), "state") == "denied" && Str(jobBody.GetProperty("job").GetProperty("error"), "code") == "CONFIRM_TIMEOUT",
                denied.GetProperty("data").GetRawText());
        }

        // ---- 危险命令风险等级（仍需逐条确认）----
        {
            int start = ws.EventCount;
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "Remove-Item C:\\temp -Recurse -Force", timeoutMs = 5000 });
            JsonElement waiting = await ws.WaitForAsync(e => IsEvent(e, "job.waiting_confirm", jobId), 3000, start);
            Check("policy-dangerous-risk-level", status == 202 && Str(waiting.GetProperty("data"), "riskLevel") == "dangerous",
                waiting.GetProperty("data").GetRawText());
        }

        // ---- 管理员命令默认拒绝（AdminAllowed=false）----
        {
            env.HostSettings.AdminAllowed = false;
            int confirmCountBefore = env.ConfirmPrompt.SeenRequests.Count;
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "Set-Service -Name wuauserv -StartupType Disabled", timeoutMs = 5000 });
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            Check("policy-admin-requires-admin-mode",
                status == 202 && Str(job, "state") == "denied" && Str(job.GetProperty("error"), "code") == "ADMIN_REQUIRED" &&
                env.ConfirmPrompt.SeenRequests.Count == confirmCountBefore,
                job.GetRawText());
            string hostAuditText = ReadAllAuditFiles(env.HostAudit.DirectoryPath);
            Check("policy-admin-denied-audited", hostAuditText.Contains("denied_admin_disabled"));
        }

        // ---- 取消运行中作业（先优雅后强杀进程树）----
        {
            int start = ws.EventCount;
            int idxBefore = ws.EventCount;
            var (status, resp, _) = await StartCancelableJob(env, ws, sessionId, new { command = "echo start; sleep 5; echo end", timeoutMs = 15000 });
            string jobId = Str(resp, "jobId") ?? string.Empty;
            await ws.WaitForAsync(e => IsEvent(e, "job.state", jobId) &&
                Str(e.GetProperty("data"), "state") == "running", 5000, idxBefore).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            var (cancelStatus, cancelBody) = await env.RequestAsync(HttpMethod.Post, $"/v1/jobs/{jobId}/cancel", new { reason = "测试取消" });
            JsonElement finished = await ws.WaitForAsync(e => IsEvent(e, "job.finished", jobId), 6000, start);
            long elapsed = sw.ElapsedMilliseconds;
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            Check("exec-cancel-running-job",
                status == 202 && cancelStatus == 202 && Str(cancelBody, "state") == "cancelling" &&
                Str(finished.GetProperty("data"), "state") == "cancelled" &&
                Str(jobBody.GetProperty("job"), "state") == "cancelled" && elapsed < 4000,
                $"elapsed={elapsed}ms state={Str(finished.GetProperty("data"), "state")}");
            var (cancel2Status, _) = await env.RequestAsync(HttpMethod.Post, $"/v1/jobs/{jobId}/cancel", new { });
            Check("exec-cancel-idempotent", cancel2Status == 202);
        }

        // ---- 超时强杀 ----
        {
            int start = ws.EventCount;
            var sw = Stopwatch.StartNew();
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "echo before; sleep 5; echo after", timeoutMs = 300 });
            JsonElement finished = await ws.WaitForAsync(e => IsEvent(e, "job.finished", jobId), 3000, start);
            long elapsed = sw.ElapsedMilliseconds;
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            Check("exec-timeout-kills-job", status == 202 && Str(finished.GetProperty("data"), "state") == "timeout" &&
                Str(jobBody.GetProperty("job"), "state") == "timeout" && elapsed < 4000,
                $"elapsed={elapsed}ms state={Str(finished.GetProperty("data"), "state")}");
        }

        // ---- 大输出截断 ----
        {
            int oldMax = env.HostSettings.MaxOutputBytes;
            env.HostSettings.MaxOutputBytes = 1024;
            int start = ws.EventCount;
            var (status, _, jobId) = await StartJobAsync(env, ws, sessionId, new
            {
                command = "i=0; while [ $i -lt 200 ]; do printf 0123456789; i=$((i+1)); done",
                timeoutMs = 5000,
                maxOutputBytes = 65536,
            });
            env.HostSettings.MaxOutputBytes = oldMax;
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
            int totalDataBytes = outBody.GetProperty("chunks").EnumerateArray().Sum(c => Encoding.UTF8.GetByteCount(Str(c, "data") ?? ""));
            Check("exec-output-truncated-to-host-policy",
                status == 202 && Str(job, "state") == "exited" && job.GetProperty("truncated").GetBoolean() &&
                job.GetProperty("outputBytes").GetInt64() <= 1024 && totalDataBytes <= 1024,
                $"outputBytes={job.GetProperty("outputBytes").GetInt64()} chunksBytes={totalDataBytes}");
        }

        // ---- idempotencyKey 去重（不重复执行）----
        {
            string file = Path.Combine(env.TempDir, "idem.txt");
            string command = $"echo idem >> '{file}'";
            var (s1, r1) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command, idempotencyKey = "idem-key-1", timeoutMs = 5000 });
            string jobId1 = Str(r1, "jobId") ?? string.Empty;
            var (s2, r2) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command, idempotencyKey = "idem-key-1", timeoutMs = 5000 });
            string jobId2 = Str(r2, "jobId") ?? string.Empty;
            await ws.WaitForAsync(e => IsEvent(e, "job.finished", jobId1), 8000, 0);
            await Task.Delay(150);
            int lines = File.Exists(file) ? File.ReadAllLines(file).Length : 0;
            Check("exec-idempotency-key-dedupe", s1 == 202 && s2 == 202 && jobId1 == jobId2 && lines == 1,
                $"job1={jobId1} job2={jobId2} lines={lines}");
        }

        // ---- 同设备串行队列 + 排队取消 ----
        {
            int start = ws.EventCount;
            var (s1, r1) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command = "echo q1-start; sleep 1; echo q1-end", timeoutMs = 8000 });
            var (s2, r2) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command = "echo q2-body", timeoutMs = 8000 });
            string q1 = Str(r1, "jobId") ?? string.Empty;
            string q2 = Str(r2, "jobId") ?? string.Empty;
            Check("exec-second-command-queued", s1 == 202 && s2 == 202 && Str(r2, "state") == "queued" && q1 != q2,
                $"q2_state={Str(r2, "state")}");
            await ws.WaitForAsync(e => IsEvent(e, "job.finished", q1), 8000, start);
            await ws.WaitForAsync(e => IsEvent(e, "job.finished", q2), 8000, start);
            List<JsonElement> events = ws.Events.Skip(start).ToList();
            long finishedSeq1 = events.First(e => IsEvent(e, "job.finished", q1)).GetProperty("eventSeq").GetInt64();
            long waitingSeq2 = events.First(e => IsEvent(e, "job.waiting_confirm", q2)).GetProperty("eventSeq").GetInt64();
            Check("exec-serial-queue-order", waitingSeq2 > finishedSeq1, $"finished1_seq={finishedSeq1} waiting2_seq={waitingSeq2}");

            // 排队作业本地取消：不发送到 Host
            int start2 = ws.EventCount;
            var (_, rLong) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command = "sleep 2", timeoutMs = 8000 });
            string longJob = Str(rLong, "jobId") ?? string.Empty;
            await ws.WaitForAsync(e => IsEvent(e, "job.state", longJob) && Str(e.GetProperty("data"), "state") == "running", 5000, start2);
            var (_, rQueued) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command = "echo queued-cancel", timeoutMs = 8000 });
            string queuedJob = Str(rQueued, "jobId") ?? string.Empty;
            var (qcStatus, _) = await env.RequestAsync(HttpMethod.Post, $"/v1/jobs/{queuedJob}/cancel", new { });
            await Task.Delay(100);
            var (_, queuedBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{queuedJob}");
            await ws.WaitForAsync(e => IsEvent(e, "job.finished", longJob), 8000, start2);
            bool queuedNeverSent = !ws.Events.Skip(start2).Any(e => IsEvent(e, "job.waiting_confirm", queuedJob));
            Check("exec-queued-cancel-local", qcStatus == 202 && Str(queuedBody.GetProperty("job"), "state") == "cancelled" && queuedNeverSent,
                $"state={Str(queuedBody.GetProperty("job"), "state")} neverSent={queuedNeverSent}");
        }

        // ---- PATCH /v1/settings 仅允许字段 + 只读字段拒绝 ----
        {
            var (pStatus, pBody) = await env.RequestAsync(HttpMethod.Patch, "/v1/settings", new
            {
                allowedDeviceIds = new[] { "222222222", "999999999" },
                maxConcurrentSessions = 2,
                defaultTimeoutMs = 30000,
                maxOutputBytes = 2 * 1024 * 1024,
            });
            JsonElement s = pBody.GetProperty("settings");
            Check("settings-patch-allowed-fields", pStatus == 200 && s.GetProperty("maxConcurrentSessions").GetInt32() == 2 &&
                s.GetProperty("defaultTimeoutMs").GetInt32() == 30000 && s.GetProperty("maxOutputBytes").GetInt32() == 2 * 1024 * 1024 &&
                s.GetProperty("allowedDeviceIds").GetArrayLength() == 2);
            foreach (string readOnly in new[] { "apiEnabled", "tokenConfigured", "allowAdminRequest", "listen", "unknownField" })
            {
                object body = readOnly switch
                {
                    "apiEnabled" => new { apiEnabled = false },
                    "tokenConfigured" => new { tokenConfigured = false },
                    "allowAdminRequest" => new { allowAdminRequest = true },
                    "listen" => new { listen = new { host = "0.0.0.0", port = 47821 } },
                    _ => new { unknownField = 1 },
                };
                var (roStatus, roBody) = await env.RequestAsync(HttpMethod.Patch, "/v1/settings", body);
                Check($"settings-patch-readonly-rejected-{readOnly}", roStatus == 400 && Str(roBody, "code") == "VALIDATION_ERROR", roBody.GetRawText());
            }
            var (badValStatus, badValBody) = await env.RequestAsync(HttpMethod.Patch, "/v1/settings", new { allowedDeviceIds = new[] { "abc" } });
            Check("settings-patch-invalid-value-400", badValStatus == 400 && Str(badValBody, "code") == "VALIDATION_ERROR");
        }

        // ---- 审计查询过滤/分页/校验 ----
        {
            var (q1Status, q1Body) = await env.RequestAsync(HttpMethod.Get, "/v1/audit?limit=1");
            JsonElement items1 = q1Body.GetProperty("items");
            string? cursor = Str(q1Body, "nextCursor");
            bool pageOk = q1Status == 200 && items1.GetArrayLength() == 1 && !string.IsNullOrEmpty(cursor);
            if (pageOk)
            {
                var (_, q2Body) = await env.RequestAsync(HttpMethod.Get, $"/v1/audit?limit=1&cursor={Uri.EscapeDataString(cursor!)}");
                pageOk = q2Body.GetProperty("items").GetArrayLength() == 1 &&
                         Str(q2Body.GetProperty("items")[0], "ts") != Str(items1[0], "ts") ||
                         Str(q2Body.GetProperty("items")[0], "event") != Str(items1[0], "event");
            }
            Check("audit-pagination-cursor", pageOk);
            var (_, fBody) = await env.RequestAsync(HttpMethod.Get, "/v1/audit?event=exec_finished&limit=200");
            Check("audit-filter-event", fBody.GetProperty("items").EnumerateArray().All(i => Str(i, "event") == "exec_finished") &&
                fBody.GetProperty("items").GetArrayLength() > 0);
            var (_, dBody) = await env.RequestAsync(HttpMethod.Get, "/v1/audit?deviceId=222222222&limit=200");
            Check("audit-filter-device", dBody.GetProperty("items").EnumerateArray().All(i => Str(i, "deviceId") == "222222222"));
            foreach (string badQuery in new[] { "limit=0", "limit=201", "from=not-a-date" })
            {
                var (bStatus, bBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/audit?{badQuery}");
                Check($"audit-bad-query-{badQuery}", bStatus == 400 && Str(bBody, "code") == "VALIDATION_ERROR");
            }
        }

        // ---- WS subscribe 过滤 ----
        {
            await using TestWsClient filteredWs = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);
            await filteredWs.SendAsync(new { type = "subscribe", sessionId = "ses_other" });
            await Task.Delay(100);
            var (_, _, jobId) = await StartJobAsync(env, ws, sessionId, new { command = "echo filtered", timeoutMs = 5000 });
            await Task.Delay(200);
            bool filteredGotJobEvents = filteredWs.Events.Any(e => Str(e, "jobId") == jobId);
            Check("ws-subscribe-filter", !filteredGotJobEvents);
        }

        // ---- 关闭会话：终止运行中作业 + 可见性关闭 ----
        {
            var (status, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                new { command = "sleep 3", timeoutMs = 8000 });
            string jobId = Str(resp, "jobId") ?? string.Empty;
            await ws.WaitForAsync(e => IsEvent(e, "job.state", jobId) && Str(e.GetProperty("data"), "state") == "running", 5000, 0);
            var (delStatus, delBody) = await env.RequestAsync(HttpMethod.Delete, $"/v1/sessions/{sessionId}");
            await Task.Delay(200);
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            var (getAfterStatus, getAfterBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/sessions/{sessionId}");
            var (execAfterStatus, execAfterBody) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec", new { command = "echo x" });
            Check("session-delete-closes-and-terminates-job",
                status == 202 && delStatus == 200 && Str(delBody, "state") == "closed" &&
                getAfterStatus == 200 && Str(getAfterBody, "state") == "closed" &&
                Str(jobBody.GetProperty("job"), "state") == "cancelled" &&
                execAfterStatus == 409 && Str(execAfterBody, "code") == "SESSION_NOT_CONNECTED" &&
                !env.Visibility.IsVisible,
                $"delete={delStatus} job={Str(jobBody.GetProperty("job"), "state")} execAfter={execAfterStatus}");
        }

        // ---- 输出缓冲淘汰（410 OUTPUT_EVICTED）----
        {
            await using TestEnv ev = await TestEnv.StartAsync(new TestEnvOptions
            {
                MaxTotalOutputBufferBytes = 1024,
                HostMaxOutputBytes = 4096,
            });
            ev.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
            var (_, sess) = await ev.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            string sid = Str(sess, "sessionId")!;
            await using var ws2 = await TestWsClient.ConnectAsync(ev.Server.Port, ev.Token);
            var (_, _, job1) = await StartJobAsync(ev, ws2, sid, new { command = "head -c 800 /dev/zero | tr '\\0' 'A'", timeoutMs = 5000 });
            var (_, _, job2) = await StartJobAsync(ev, ws2, sid, new { command = "head -c 800 /dev/zero | tr '\\0' 'B'", timeoutMs = 5000 });
            var (j2Status, j2Body) = await ev.RequestAsync(HttpMethod.Get, $"/v1/jobs/{job2}/output?afterSeq=0");
            var (j1Status, j1Body) = await ev.RequestAsync(HttpMethod.Get, $"/v1/jobs/{job1}/output?afterSeq=0");
            Check("job-output-evicted-410", j2Status == 200 && j2Body.GetProperty("chunks").GetArrayLength() > 0 &&
                j1Status == 410 && Str(j1Body, "code") == "OUTPUT_EVICTED",
                $"j1={j1Status} j2={j2Status}");
        }

        // ---- 慢消费 WS 断开后不影响作业 + 输出补拉 ----
        {
            await using TestEnv slow = await TestEnv.StartAsync(new TestEnvOptions { WsMaxBufferedBytes = 1 });
            slow.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
            var (_, sess) = await slow.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            string sid = Str(sess, "sessionId")!;
            await using TestWsClient wsSlow = await TestWsClient.ConnectAsync(slow.Server.Port, slow.Token);
            var (execStatus, execResp) = await slow.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/exec",
                new { command = "echo slow-consumer-output", timeoutMs = 5000 });
            string slowJobId = Str(execResp, "jobId") ?? string.Empty;
            string polledState = "unknown";
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(100);
                var (_, pollBody) = await slow.RequestAsync(HttpMethod.Get, $"/v1/jobs/{slowJobId}");
                polledState = Str(pollBody.GetProperty("job"), "state") ?? "unknown";
                if (polledState is "exited" or "failed" or "denied" or "cancelled" or "timeout")
                {
                    break;
                }
            }
            var (outStatus, outBody) = await slow.RequestAsync(HttpMethod.Get, $"/v1/jobs/{slowJobId}/output?afterSeq=0");
            bool wsClosed = await wsSlow.WaitClosedAsync(2000);
            string slowOutput = string.Concat(outBody.GetProperty("chunks").EnumerateArray().Select(c => Str(c, "data")));
            Check("ws-slow-consumer-closed-job-unaffected",
                execStatus == 202 && polledState == "exited" && outStatus == 200 &&
                slowOutput.Contains("slow-consumer-output") && wsClosed,
                $"job={polledState} out={outStatus} wsClosed={wsClosed} close={(wsSlow.CloseStatus is { } sc ? (int)sc : 0)}");
        }
    }

    private static async Task<(int Status, JsonElement Resp, string JobId)> StartCancelableJob(TestEnv env, TestWsClient ws, string sessionId, object body)
    {
        var (status, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec", body);
        string jobId = Str(resp, "jobId") ?? string.Empty;
        return (status, resp, jobId);
    }

    // ================= 3. 管理员模式 =================

    private static async Task TestAdminModeAsync()
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions
        {
            AdminAllowed = true,
            AllowAdminRequest = false,
            ConfirmTimeoutMs = 3000,
        });
        env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        var adminTcs = new TaskCompletionSource<HostConfirmDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.ConfirmPrompt.OnAdmin = (_, _) => adminTcs.Task;

        var (_, open) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
        string sid = Str(open, "sessionId")!;
        await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);
        string adminCmd = "Set-Service -Name wuauserv -StartupType Disabled";

        // AdminAllowed=true 但未开启会话 admin_mode → ADMIN_REQUIRED
        var (_, _, job1) = await StartJobAsync(env, ws, sid, new { command = adminCmd });
        var (_, j1Body) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{job1}");
        Check("admin-command-requires-session-admin-mode", Str(j1Body.GetProperty("job"), "state") == "denied" &&
            Str(j1Body.GetProperty("job").GetProperty("error"), "code") == "ADMIN_REQUIRED", j1Body.GetProperty("job").GetRawText());

        // 控制端 allowAdminRequest=false → ADMIN_REQUEST_DISABLED
        var (st1, b1) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/admin-request", new { reason = "需要安装驱动" });
        Check("admin-request-disabled-on-controller-403", st1 == 403 && Str(b1, "code") == "ADMIN_REQUEST_DISABLED", b1.GetRawText());

        // 模拟设置页开启 allowAdminRequest（API PATCH 不可改，已单独断言）
        env.Settings.AllowAdminRequest = true;
        int start = ws.EventCount;
        var (st2, b2) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/admin-request", new { reason = "需要安装驱动" });
        Check("admin-request-accepted-pending", st2 == 202 && Str(b2, "state") == "pending_confirm", b2.GetRawText());
        await Task.Delay(100);
        adminTcs.SetResult(HostConfirmDecision.Allowed);
        JsonElement policyEvent = await ws.WaitForAsync(e => IsEvent(e, "session.policy") &&
            e.GetProperty("data").TryGetProperty("adminMode", out var am) && am.GetString() == "enabled", 4000, start);
        Check("admin-mode-enabled-session-scoped", Str(policyEvent.GetProperty("data"), "adminMode") == "enabled");

        // 开启后管理员命令仍需逐条确认
        int confirmBefore = env.ConfirmPrompt.SeenRequests.Count;
        var (_, _, job2) = await StartJobAsync(env, ws, sid, new { command = adminCmd, timeoutMs = 5000 });
        var (_, j2Body) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{job2}");
        Check("admin-command-after-enable-still-confirmed",
            Str(j2Body.GetProperty("job"), "state") == "exited" && env.ConfirmPrompt.SeenRequests.Count == confirmBefore + 1,
            j2Body.GetProperty("job").GetRawText());

        // 关闭会话后再开新会话：管理员模式不延续
        await env.RequestAsync(HttpMethod.Delete, $"/v1/sessions/{sid}");
        var (_, open2) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
        string sid2 = Str(open2, "sessionId")!;
        var (_, _, job3) = await StartJobAsync(env, ws, sid2, new { command = adminCmd });
        var (_, j3Body) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{job3}");
        Check("admin-mode-not-persisted-across-sessions", Str(j3Body.GetProperty("job"), "state") == "denied" &&
            Str(j3Body.GetProperty("job").GetProperty("error"), "code") == "ADMIN_REQUIRED", j3Body.GetProperty("job").GetRawText());

        // 被控端 AdminAllowed=false（即使控制端 allowAdminRequest=true）→ ADMIN_NOT_ALLOWED
        await using TestEnv envNoAdmin = await TestEnv.StartAsync(new TestEnvOptions { AdminAllowed = false, AllowAdminRequest = true });
        var (_, open3) = await envNoAdmin.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
        string sid3 = Str(open3, "sessionId")!;
        var (st3, b3) = await envNoAdmin.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid3}/admin-request", new { reason = "x" });
        Check("admin-request-host-not-allowed-403", st3 == 403 && Str(b3, "code") == "ADMIN_NOT_ALLOWED", b3.GetRawText());

        // 本机拒绝管理员请求 → WS session.policy adminMode=denied
        await using TestEnv envDeny = await TestEnv.StartAsync(new TestEnvOptions { AdminAllowed = true, AllowAdminRequest = true });
        envDeny.ConfirmPrompt.OnAdmin = (_, _) => Task.FromResult(HostConfirmDecision.Rejected);
        var (_, open4) = await envDeny.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
        string sid4 = Str(open4, "sessionId")!;
        await using var wsDeny = await TestWsClient.ConnectAsync(envDeny.Server.Port, envDeny.Token);
        await envDeny.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid4}/admin-request", new { reason = "x" });
        JsonElement deniedPolicy = await wsDeny.WaitForAsync(e => IsEvent(e, "session.policy") &&
            e.GetProperty("data").TryGetProperty("adminMode", out var am) && am.GetString() == "denied", 4000, 0);
        Check("admin-mode-denied-locally", Str(deniedPolicy.GetProperty("data"), "adminMode") == "denied");
    }

    // ================= 4. 被控端总开关与连接错误映射 =================

    private static async Task TestAgentDisabledAndErrorMappingAsync()
    {
        await using (TestEnv disabled = await TestEnv.StartAsync(new TestEnvOptions { AgentEnabled = false }))
        {
            var (status, body) = await disabled.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 5000 });
            Check("session-agent-disabled-403", status == 403 && Str(body, "code") == "AGENT_DISABLED", body.GetRawText());
        }
        await using (TestEnv env = await TestEnv.StartAsync(new TestEnvOptions()))
        {
            foreach (var (code, expectedStatus) in new[]
                     {
                         ("PEER_AUTH_FAILED", 502),
                         ("PEER_E2E_UNAVAILABLE", 502),
                         ("CONNECT_FAILED", 502),
                     })
            {
                env.Transport.NextConnectError = new AgentTransportException(code, "mock " + code);
                var (status, body) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 5000 });
                Check($"session-connect-error-{code}", status == expectedStatus && Str(body, "code") == code,
                    $"http={status} body={body.GetRawText()}");
            }
            // 失败后可重新建立
            var (okStatus, okBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            Check("session-recovers-after-connect-failure", okStatus is 200 or 201 && Str(okBody, "state") == "connected");

            // 设备身份未登记前拒绝 Agent 会话（fail-closed）
            var identity = P2PRemote.Crypto.DeviceIdentity.Create();
            var regEndpoints = new P2PRemote.Session.ServerEndpoints { AuthHost = "127.0.0.1", AuthPort = 1 };
            var registrar = new P2PRemote.Session.Auth.DeviceIdentityRegistrar(
                new P2PRemote.Session.Auth.AuthClient(regEndpoints), "111111111", "secret", identity);
            await using var realTransport = new NegotiatorAgentTransport(regEndpoints, "111111111", "secret", identity, registrar);
            string registrarDetail = "no-exception";
            bool registrarBlocked = false;
            try
            {
                await realTransport.ConnectAsync("222222222");
            }
            catch (AgentTransportException ex)
            {
                registrarBlocked = ex.Code == "PEER_AUTH_FAILED";
                registrarDetail = $"{ex.Code}: {ex.Message}";
            }
            Check("agent-fail-closed-before-identity-registered", registrarBlocked, registrarDetail);
        }
    }

    // ================= 5. 断线重连 =================

    private static async Task TestReconnectAsync()
    {
        // (a) 共享历史：重连后 job_status 返回终态（Host 断线终止了作业），不重发 exec_request
        await using (TestEnv env = await TestEnv.StartAsync(new TestEnvOptions
                     {
                         ConfirmTimeoutMs = 3000,
                         ReconnectBackoffMs = [400, 800],
                         ReconnectMaxAttempts = 2,
                         HostCancelGraceMs = 100,
                     }))
        {
            env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
            var (_, open) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            string sid = Str(open, "sessionId")!;
            await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);
            string sideFile = Path.Combine(env.TempDir, "reconnect-side.txt");
            int wsStart = ws.EventCount;
            var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/exec",
                new { command = $"echo run >> '{sideFile}'; echo STARTED; sleep 5", timeoutMs = 15000 });
            string jobId = Str(resp, "jobId")!;
            await ws.WaitForAsync(e => IsEvent(e, "job.output", jobId) && (Str(e.GetProperty("data"), "data") ?? "").Contains("STARTED"), 6000, wsStart);
            await env.Transport.DropLatestAsync();
            JsonElement finished = await ws.WaitForAsync(e => IsEvent(e, "job.finished", jobId), 10_000, wsStart);
            await Task.Delay(150);
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            int lines = File.Exists(sideFile) ? File.ReadAllLines(sideFile).Length : 0;
            int reconnectCount = env.Transport.ConnectCount;
            string auditText = ReadAllAuditFiles(env.AuditSink.DirectoryPath);
            var (_, sessBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/sessions/{sid}");
            Check("reconnect-reconciles-terminal-and-no-rerun",
                Str(job, "state") == "cancelled" && lines == 1 && reconnectCount == 2 &&
                Str(sessBody, "state") == "connected" &&
                Str(finished.GetProperty("data"), "state") == "cancelled" &&
                auditText.Contains("\"event\":\"reconnect\""),
                $"state={Str(job, "state")} lines={lines} connects={reconnectCount} session={Str(sessBody, "state")}");
        }

        // (b) 新 Host 无历史（对端重启/记录丢失）：job_status unknown → 标记结果未知，不自动重跑
        await using (TestEnv env = await TestEnv.StartAsync(new TestEnvOptions
                     {
                         ConfirmTimeoutMs = 3000,
                         ReconnectBackoffMs = [400, 800],
                         ReconnectMaxAttempts = 2,
                         HostCancelGraceMs = 100,
                         FreshHistoryOnReconnect = true,
                     }))
        {
            env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
            var (_, open) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            string sid = Str(open, "sessionId")!;
            await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);
            string sideFile = Path.Combine(env.TempDir, "reconnect-unknown.txt");
            int wsStart = ws.EventCount;
            var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/exec",
                new { command = $"echo run >> '{sideFile}'; echo STARTED; sleep 5", timeoutMs = 15000 });
            string jobId = Str(resp, "jobId")!;
            await ws.WaitForAsync(e => IsEvent(e, "job.output", jobId) && (Str(e.GetProperty("data"), "data") ?? "").Contains("STARTED"), 6000, wsStart);
            await env.Transport.DropLatestAsync();
            JsonElement stateEvent = await ws.WaitForAsync(e => IsEvent(e, "job.state", jobId) &&
                Str(e.GetProperty("data"), "state") == "unknown", 10_000, wsStart);
            await Task.Delay(200);
            var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
            JsonElement job = jobBody.GetProperty("job");
            int lines = File.Exists(sideFile) ? File.ReadAllLines(sideFile).Length : 0;
            Check("reconnect-unknown-status-not-rerun",
                Str(job, "state") == "unknown" && Str(job.GetProperty("error"), "code") == "JOB_STATUS_UNKNOWN" &&
                lines == 1 && env.Transport.ConnectCount == 2 &&
                Str(stateEvent.GetProperty("data").GetProperty("error"), "code") == "JOB_STATUS_UNKNOWN",
                $"state={Str(job, "state")} err={Str(job.GetProperty("error"), "code")} lines={lines}");
        }
    }

    // ================= 6. 信道 4 直连协议 =================

    private static async Task TestChannel4DirectAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "p2prm-ch4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new HostSettings
            {
                HostId = "222222222",
                AgentEnabled = true,
                ConfirmTimeoutMs = 4000,
                AuditDirectory = Path.Combine(tempDir, "audit"),
                CancelGraceMs = 100,
            };
            var audit = new HostAuditLog(settings.AuditDirectory);
            var visibility = new HostVisibilityTracker();
            var history = new HostJobHistory();
            var prompt = new MutableHostConfirmPrompt
            {
                OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed),
            };
            var options = new TransportOptions { ConnectTimeoutMs = 5000 };
            var hostLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), options: options);
            int port = ((IPEndPoint)hostLink.LocalEndPoint!).Port;
            Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(hostLink, options);
            ArqConnection guestConn = await ArqConnection.ConnectAsync(
                new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, port), options), options);
            ArqConnection hostConn = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            var executor = new SystemProcessExecutor(LoopbackHostTransport.CreateTestStartInfo);
            var server = new Channel4Server(hostConn.GetChannel(MuxChannelIds.Terminal), settings, "ses_direct", "111111111", "fp-direct",
                executor, prompt, audit, visibility, history, sameOwner: true, e2e: true);
            Task serverTask = Task.Run(() => server.RunAsync());
            var channel = new MuxChannel4(guestConn.GetChannel(MuxChannelIds.Terminal), guestConn);
            try
            {
                byte[]? helloRaw = await channel.ReceiveRawAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check("ch4-hello", helloRaw is not null && Channel4Codec.TryDeserialize(helloRaw, out Channel4Message? helloMsg, out _) &&
                    helloMsg is AgentHello hello && hello.ProtocolVersion == 1 && hello.Capabilities.Exec && hello.Policy.AgentEnabled);
                var request = new ExecRequest
                {
                    JobId = "job_direct_1",
                    IdempotencyKey = "k-direct",
                    Shell = Channel4Protocol.ShellPowerShell,
                    Command = "echo direct-ok",
                    TimeoutMs = 5000,
                };
                await channel.SendAsync(request);
                Channel4Message? exit = await ReadUntilAsync(channel, m => m is ExecExit, 8000);
                Check("ch4-exec-request-to-exit", exit is ExecExit e1 && e1.State == "exited" && e1.ExitCode == 0 &&
                    !string.IsNullOrEmpty(e1.HostAuditId) && e1.HostAuditId.StartsWith("ha_"), (exit as ExecExit)?.HostAuditId);

                // 相同 jobId 重发：不重复执行，重发既有回执
                await channel.SendAsync(request);
                Channel4Message? replay = await ReadUntilAsync(channel, m => m is ExecExit, 5000);
                string auditText = ReadAllAuditFiles(audit.DirectoryPath);
                int starts = auditText.Split("\"event\":\"exec_started\"").Length - 1;
                Check("ch4-duplicate-jobId-replays-without-reexec",
                    replay is ExecExit e2 && exit is ExecExit e1x && e2.HostAuditId == e1x.HostAuditId && starts == 1,
                    $"exec_started_count={starts}");

                // job_status_query（按 idempotencyKey）
                await channel.SendAsync(new JobStatusQuery { IdempotencyKey = "k-direct" });
                Channel4Message? status = await ReadUntilAsync(channel, m => m is JobStatus, 5000);
                Check("ch4-job-status-query-by-idempotencyKey", status is JobStatus js && js.JobId == "job_direct_1" &&
                    js.State == "exited" && js.ExitCode == 0 && js.HostAuditId == (exit as ExecExit)!.HostAuditId,
                    (status as JobStatus)?.State);
                await channel.SendAsync(new JobStatusQuery { JobId = "job_unknown_x" });
                Channel4Message? unknown = await ReadUntilAsync(channel, m => m is JobStatus, 5000);
                Check("ch4-job-status-unknown", unknown is JobStatus u && u.State == "unknown");

                // 非法消息 / 版本不支持 → agent_error
                await channel.SendBytesAsync(Encoding.UTF8.GetBytes("{not-json"));
                Channel4Message? err1 = await ReadUntilAsync(channel, m => m is AgentError, 4000);
                Check("ch4-invalid-json-agent-error", err1 is AgentError ae1 && ae1.Code == Channel4ErrorCodes.InvalidRequest,
                    (err1 as AgentError)?.Code);
                await channel.SendBytesAsync(Encoding.UTF8.GetBytes("{\"type\":\"exec_request\",\"protocolVersion\":99,\"jobId\":\"j\",\"command\":\"echo x\"}"));
                Channel4Message? err2 = await ReadUntilAsync(channel, m => m is AgentError, 4000);
                Check("ch4-unsupported-version-agent-error", err2 is AgentError ae2 && ae2.Code == Channel4ErrorCodes.Unsupported,
                    (err2 as AgentError)?.Code);
                await channel.SendBytesAsync(Encoding.UTF8.GetBytes("{\"type\":\"no_such_type\",\"protocolVersion\":1}"));
                Channel4Message? err3 = await ReadUntilAsync(channel, m => m is AgentError, 4000);
                Check("ch4-unknown-type-agent-error", err3 is AgentError ae3 && ae3.Code == Channel4ErrorCodes.Unsupported,
                    (err3 as AgentError)?.Code);

                // 等待确认期间取消 → exec_exit(cancelled)，无进程启动
                var tcs = new TaskCompletionSource<HostConfirmDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                prompt.OnCommand = (_, ct) =>
                {
                    ct.Register(() => tcs.TrySetCanceled());
                    return tcs.Task.ContinueWith(_ => HostConfirmDecision.Rejected, TaskScheduler.Default);
                };
                await channel.SendAsync(new ExecRequest
                {
                    JobId = "job_direct_wait",
                    Shell = Channel4Protocol.ShellPowerShell,
                    Command = "echo should-not-run",
                    TimeoutMs = 5000,
                });
                Channel4Message? waiting = await ReadUntilAsync(channel, m => m is ExecWaitingConfirm, 4000);
                await channel.SendAsync(new ExecCancel { JobId = "job_direct_wait", Reason = "test" });
                Channel4Message? cancelled = await ReadUntilAsync(channel, m => m is ExecExit || m is ExecDenied, 5000);
                Check("ch4-cancel-during-waiting-confirm",
                    waiting is ExecWaitingConfirm && cancelled is ExecExit ce && ce.State == "cancelled",
                    (cancelled as ExecExit)?.State ?? (cancelled as ExecDenied)?.Code);
            }
            finally
            {
                await channel.DisposeAsync();
                await server.DisposeAsync();
                await guestConn.DisposeAsync();
                await hostConn.DisposeAsync();
                await serverTask.WaitAsync(TimeSpan.FromSeconds(3)).ContinueWith(_ => { });
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task<Channel4Message?> ReadUntilAsync(IChannel4Channel channel, Func<Channel4Message, bool> predicate, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (!cts.IsCancellationRequested)
        {
            byte[]? raw;
            try
            {
                raw = await channel.ReceiveRawAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (raw is null)
            {
                return null;
            }
            if (Channel4Codec.TryDeserialize(raw, out Channel4Message? message, out _) && message is not null && predicate(message))
            {
                return message;
            }
        }
        return null;
    }

    // ================= 7. 模拟 Harness CLI =================

    private static async Task TestHarnessCliAsync()
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions { ConfirmTimeoutMs = 3000 });
        env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        HarnessResult result = await HarnessCli.ExecuteAsync(new HarnessOptions
        {
            Url = env.BaseUrl,
            Token = env.Token,
            DeviceId = "222222222",
            Command = "echo harness-out; echo harness-err 1>&2",
            Shell = "powershell",
            TimeoutMs = 5000,
            WaitTimeoutMs = 10000,
            Out = stdout,
            Err = stderr,
        });
        string details = $"state={result.State} exit={result.ExitCode} out={result.Output.Replace("\n", "\\n")} err={result.ErrorOutput.Replace("\n", "\\n")}";
        Check("harness-cli-end-to-end", result.Ok && result.State == "exited" && result.ExitCode == 0 &&
            result.Output.Contains("harness-out") && result.ErrorOutput.Contains("harness-err") &&
            stdout.ToString().Contains("health: HTTP 200") && stdout.ToString().Contains("job.waiting_confirm"),
            details);
    }

    private static async Task<int> ServeDemoAsync(CliOptions opts)
    {
        // 手动验证入口：启动本机 API + 回环 Host（真实执行器），打印 token 供 curl / harness CLI 调用
        int port = opts.GetInt("port", 47821);
        string tempDir = Path.Combine(Path.GetTempPath(), "p2prm-demo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var hostSettings = new HostSettings
        {
            HostId = "222222222",
            AgentEnabled = true,
            AdminAllowed = false,
            ConfirmTimeoutMs = 60_000,
            AuditDirectory = Path.Combine(tempDir, "host-audit"),
        };
        var prompt = new ConsoleHostConfirmPrompt();
        var audit = new HostAuditLog(hostSettings.AuditDirectory);
        var visibility = new ConsoleHostVisibility();
        var history = new HostJobHistory();
        var transport = new LoopbackHostTransport(hostSettings, prompt, audit, visibility, _ => history, m => Console.WriteLine("[host] " + m));
        var settings = new AgentSettings
        {
            ListenHost = "127.0.0.1",
            ListenPort = port,
            AllowedDeviceIds = ["222222222"],
            CurrentDeviceId = "111111111",
            AllowAdminRequest = false,
            MaxOutputBytes = 1024 * 1024,
            AuditDirectory = Path.Combine(tempDir, "controller-audit"),
        };
        var tokenStore = new AgentTokenStore(Path.Combine(tempDir, "agent", "api-token.dat"), new PassThroughProtector());
        var sink = new ControllerAuditSink(settings.AuditDirectory);
        var directory = new StubDirectory();
        var jobs = new JobStore();
        var deferred = new ForwardEventSink();
        await using var pool = new AgentSessionPool(settings, transport, directory, jobs, sink, deferred);
        await using var server = new AgentApiServer(settings, tokenStore, directory, pool, jobs, sink, harnessGateDisabled: true);
        deferred.Target = server;
        server.Start();
        string token = tokenStore.CurrentToken!;
        Console.WriteLine($"AGENT_API_READY url=http://127.0.0.1:{server.Port} token={token} device=222222222");
        Console.Out.Flush();
        Console.WriteLine($"示例: dotnet run --project tests/P2PRemote.AgentIT -c Release -- harness --url http://127.0.0.1:{server.Port} --token {token} --device 222222222 --command \"echo hello\"");
        try
        {
            await Task.Delay(Timeout.Infinite);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }

    private sealed class ForwardEventSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }
        public void Publish(string eventName, string? sessionId, string? jobId, object data) => Target?.Publish(eventName, sessionId, jobId, data);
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
    public string Require(string name) => TryGet(name, out string? value) && !string.IsNullOrEmpty(value)
        ? value
        : throw new ArgumentException($"缺少参数 --{name}");

    public bool TryGet(string name, out string? value) => _values.TryGetValue(name, out value);

    public int GetInt(string name, int defaultValue) =>
        TryGet(name, out string? value) && int.TryParse(value, out int parsed) ? parsed : defaultValue;
}
