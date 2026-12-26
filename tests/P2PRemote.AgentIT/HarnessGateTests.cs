using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;

namespace P2PRemote.AgentIT;

/// <summary>HARNESS_APPROVAL_REQUIRED 首次接入门控回归（UI §5.6/§10.3）：403、进程指纹、授权、设备范围、WS、Token 轮换清空、审计。</summary>
internal static class HarnessGateTests
{
    private sealed class FixedResolver : IHarnessProcessResolver
    {
        public HarnessProcessInfo Info { get; set; } = new("claude-code.exe", @"C:\Users\lin\AppData\Local\Programs\claude\claude.exe", 18244, new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero), true);

        public HarnessProcessInfo Resolve(string remoteAddress, int remotePort, int serverPort) => Info;
    }

    private sealed class ThrowingTransport : IAgentTransport
    {
        public Task<AgentTransportSession> ConnectAsync(string deviceId, CancellationToken ct = default) =>
            throw new AgentTransportException("CONNECT_FAILED", "mock connect failure");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DeferredSink : IAgentEventSink
    {
        public IAgentEventSink? Target { get; set; }

        public void Publish(string eventName, string? sessionId, string? jobId, object data) => Target?.Publish(eventName, sessionId, jobId, data);
    }

    private static async Task<string> RawHttpAsync(int port, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request)).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        // 只读响应头（WS 101 升级成功后连接保持打开，不能等待 EOF）
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new char[1024];
        while (true)
        {
            int n;
            try
            {
                n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (n <= 0)
            {
                break;
            }
            sb.Append(buffer, 0, n);
            string current = sb.ToString();
            if (current.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                if (current.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
                {
                    break;
                }
                if (current.Contains("\"Content-Length\"", StringComparison.Ordinal) || current.Contains("Content-Length:", StringComparison.Ordinal))
                {
                    // 读取完整响应体（403 JSON 含 HARNESS_APPROVAL_REQUIRED）
                    string[] parts = current.Split("\r\n\r\n", 2);
                    int idx = current.IndexOf("Content-Length:", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string line = current.Substring(idx).Split('\r')[0].Split(':')[1].Trim();
                        if (int.TryParse(line, out int contentLength) && parts.Length > 1 && Encoding.UTF8.GetByteCount(parts[1]) >= contentLength)
                        {
                            break;
                        }
                    }
                }
            }
        }
        return sb.ToString();
    }

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2prm-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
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
            var tokens = new AgentTokenStore(Path.Combine(dir, "token.dat"), new P2PRemote.Crypto.PassThroughProtector());
            var jobs = new JobStore();
            var audit = new ControllerAuditSink(settings.AuditDirectory);
            var sink = new DeferredSink();
            var pool = new AgentSessionPool(settings, new ThrowingTransport(), new StubDirectory(), jobs, audit, sink);
            var resolver = new FixedResolver();
            var store = new AgentHarnessAuthStore(Path.Combine(dir, "harness-auth.json"));
            var gate = new AgentHarnessGate(store, 0, resolver, audit);
            var approvals = new List<HarnessApprovalRequest>();
            gate.ApprovalRequired += request => { lock (approvals) approvals.Add(request); };
            var server = new AgentApiServer(settings, tokens, new StubDirectory(), pool, jobs, audit, harnessGate: gate);
            sink.Target = server;
            server.Start();
            gate.ServerPort = server.Port;
            string token = tokens.CurrentToken!;
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            async Task<(int Status, string Body, string? Code)> Send(HttpMethod method, string path, object? body = null)
            {
                using var req = new HttpRequestMessage(method, path.TrimStart('/'));
                if (body is not null)
                {
                    req.Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), Encoding.UTF8, "application/json");
                }
                using var resp = await http.SendAsync(req).ConfigureAwait(false);
                string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                string? code = null;
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("code", out JsonElement c))
                    {
                        code = c.GetString();
                    }
                }
                catch
                {
                }
                return ((int)resp.StatusCode, text, code);
            }

            async Task WaitApprovalsAsync(int min)
            {
                for (int i = 0; i < 100; i++)
                {
                    lock (approvals)
                    {
                        if (approvals.Count >= min)
                        {
                            break;
                        }
                    }
                    await Task.Delay(20).ConfigureAwait(false);
                }
            }

            // 1) 未授权：健康检查 403 HARNESS_APPROVAL_REQUIRED，事件只触发一次（审批事件异步派发，等待其到达）
            var first = await Send(HttpMethod.Get, "/v1/health");
            var second = await Send(HttpMethod.Get, "/v1/health");
            await WaitApprovalsAsync(1).ConfigureAwait(false);
            await Task.Delay(80).ConfigureAwait(false);
            int eventCount;
            lock (approvals) eventCount = approvals.Count;
            bool fingerprintOk;
            lock (approvals)
            {
                fingerprintOk = approvals.Count > 0 && approvals[0].Fingerprint.Length == 64 &&
                                approvals[0].TokenFingerprint == HarnessFingerprint.TokenFingerprint(token) &&
                                approvals[0].Process.Pid == 18244 && approvals[0].Process.ProcessName == "claude-code.exe";
            }
            check("harness-gate-403-approval-required", first.Status == 403 && first.Code == "HARNESS_APPROVAL_REQUIRED" &&
                second.Status == 403 && eventCount == 1 && fingerprintOk,
                $"http={first.Status}/{second.Status} code={first.Code} events={eventCount} fpOk={fingerprintOk}");

            // 2) 未授权 WS（头鉴权）也返回 403
            string wsRaw = await RawHttpAsync(server.Port,
                $"GET /v1/events HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nAuthorization: Bearer {token}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
            check("harness-gate-ws-403", wsRaw.StartsWith("HTTP/1.1 403", StringComparison.Ordinal) && wsRaw.Contains("HARNESS_APPROVAL_REQUIRED"),
                wsRaw.Split('\n')[0].Trim());

            // 3) 用户允许接入但只勾选设备 222222222：全局允许 333333333 不在 Harness 范围 → DEVICE_NOT_ALLOWED
            HarnessApprovalRequest req;
            for (int i = 0; i < 50; i++)
            {
                lock (approvals)
                {
                    if (approvals.Count > 0)
                    {
                        break;
                    }
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
            lock (approvals) req = approvals[0];
            HarnessAuthorization? granted = gate.Approve(req, ["222222222"]);
            var allowedDevice = await Send(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 0 });
            var deniedDevice = await Send(HttpMethod.Post, "/v1/sessions", new { deviceId = "333333333", waitMs = 0 });
            var healthAfter = await Send(HttpMethod.Get, "/v1/health");
            string wsAfter = await RawHttpAsync(server.Port,
                $"GET /v1/events HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nAuthorization: Bearer {token}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
            check("harness-gate-approve-scope-and-ws", healthAfter.Status == 200 && wsAfter.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) &&
                allowedDevice.Status != 403 && deniedDevice.Status == 403 && deniedDevice.Code == "DEVICE_NOT_ALLOWED" && granted is not null && granted.AllowedDeviceIds.SequenceEqual(["222222222"]),
                $"health={healthAfter.Status} ws101={wsAfter.StartsWith("HTTP/1.1 101")} allowed={allowedDevice.Status} denied={deniedDevice.Status}/{deniedDevice.Code}");

            // 4) Token 轮换：清空 Harness 授权，旧 token 401，新 token 再次 403 并重新触发授权事件
            string newToken = server.RotateToken();
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", newToken);
            var oldTokenResp = await RawHttpAsync(server.Port, $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nAuthorization: Bearer {token}\r\nConnection: close\r\n\r\n");
            var afterRotate = await Send(HttpMethod.Get, "/v1/health");
            await WaitApprovalsAsync(2).ConfigureAwait(false);
            int eventsAfterRotate;
            lock (approvals) eventsAfterRotate = approvals.Count;
            string auditText = string.Join("\n", Directory.EnumerateFiles(settings.AuditDirectory, "*.jsonl").Select(File.ReadAllText));
            check("harness-gate-rotation-clears-grants", oldTokenResp.StartsWith("HTTP/1.1 401", StringComparison.Ordinal) &&
                afterRotate.Status == 403 && afterRotate.Code == "HARNESS_APPROVAL_REQUIRED" && eventsAfterRotate == 2 &&
                store.List().Count == 0 &&
                auditText.Contains("\"event\":\"harness_approval_required\"") &&
                auditText.Contains("\"event\":\"harness_approved\"") &&
                auditText.Contains("\"action\":\"harness_authorizations_cleared\"") &&
                !auditText.Contains(token) && !auditText.Contains(newToken),
                $"old401={oldTokenResp.StartsWith("HTTP/1.1 401")} after={afterRotate.Status}/{afterRotate.Code} events={eventsAfterRotate} grants={store.List().Count}");

            // 5) 进程指纹变化（新 PID/启动时间）→ 需重新授权
            lock (approvals) req = approvals[^1];
            gate.Approve(req, ["222222222"]);
            resolver.Info = resolver.Info with { Pid = 5555, StartedAt = resolver.Info.StartedAt!.Value.AddMinutes(1) };
            var newProcessResp = await Send(HttpMethod.Get, "/v1/health");
            check("harness-gate-new-process-reapproval", newProcessResp.Status == 403 && newProcessResp.Code == "HARNESS_APPROVAL_REQUIRED",
                $"http={newProcessResp.Status} code={newProcessResp.Code}");

            await server.DisposeAsync();
            await pool.DisposeAsync();
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }
}
