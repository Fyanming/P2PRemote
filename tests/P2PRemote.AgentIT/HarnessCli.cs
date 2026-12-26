using System.Text;
using System.Text.Json;

namespace P2PRemote.AgentIT;

internal sealed class HarnessOptions
{
    public required string Url { get; init; }
    public required string Token { get; init; }
    public required string DeviceId { get; init; }
    public string Command { get; init; } = "echo hello";
    public string Shell { get; init; } = "powershell";
    public string? Cwd { get; init; }
    public int TimeoutMs { get; init; } = 60_000;
    public int WaitTimeoutMs { get; init; } = 20_000;
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
}

internal sealed class HarnessResult
{
    public bool Ok { get; init; }
    public string? SessionId { get; init; }
    public string? JobId { get; init; }
    public string? State { get; init; }
    public int? ExitCode { get; init; }
    public string? Error { get; init; }
    public string Output { get; init; } = string.Empty;
    public string ErrorOutput { get; init; } = string.Empty;
}

/// <summary>模拟 Harness：仅通过本机 HTTP/WS API（Bearer token）驱动 P2PRemote，不接触任何密钥/模型。</summary>
internal static class HarnessCli
{
    public static async Task<HarnessResult> ExecuteAsync(HarnessOptions o, CancellationToken ct = default)
    {
        using var http = new HttpClient { BaseAddress = new Uri(o.Url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", o.Token);

        async Task<(int Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
        {
            using var req = new HttpRequestMessage(method, path.TrimStart('/'));
            if (body is not null)
            {
                string json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            return ((int)resp.StatusCode, doc.RootElement.Clone());
        }

        (int Status, JsonElement Body) health = await Send(HttpMethod.Get, "v1/health").ConfigureAwait(false);
        for (int retry = 0; retry < 30 && health.Status == 403 &&
            health.Body.TryGetProperty("code", out var gateCode) && gateCode.GetString() == "HARNESS_APPROVAL_REQUIRED"; retry++)
        {
            // UI §5.6：未授权时本机返回 403，Harness 等待用户在控制端确认后重试
            o.Out.WriteLine("health: HTTP 403 HARNESS_APPROVAL_REQUIRED（等待本机用户授权，重试中…）");
            await Task.Delay(200, ct).ConfigureAwait(false);
            health = await Send(HttpMethod.Get, "v1/health").ConfigureAwait(false);
        }
        o.Out.WriteLine($"health: HTTP {health.Status} {health.Body.GetRawText()}");
        if (health.Status != 200)
        {
            return new HarnessResult { Ok = false, Error = $"health HTTP {health.Status}" };
        }
        var devices = await Send(HttpMethod.Get, "v1/devices").ConfigureAwait(false);
        o.Out.WriteLine($"devices: HTTP {devices.Status} count={devices.Body.GetProperty("devices").GetArrayLength()}");
        var settings = await Send(HttpMethod.Get, "v1/settings").ConfigureAwait(false);
        o.Out.WriteLine($"settings: HTTP {settings.Status}");

        int port = new Uri(o.Url).Port;
        await using TestWsClient ws = await TestWsClient.ConnectAsync(port, o.Token, ct).ConfigureAwait(false);
        o.Out.WriteLine("ws: connected (header auth)");
        var sub = await Send(HttpMethod.Post, "v1/sessions", new { deviceId = o.DeviceId, waitMs = 20000 }).ConfigureAwait(false);
        for (int retry = 0; retry < 30 && sub.Status == 403 &&
            sub.Body.TryGetProperty("code", out var gateCode2) && gateCode2.GetString() == "HARNESS_APPROVAL_REQUIRED"; retry++)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
            sub = await Send(HttpMethod.Post, "v1/sessions", new { deviceId = o.DeviceId, waitMs = 20000 }).ConfigureAwait(false);
        }
        o.Out.WriteLine($"session: HTTP {sub.Status} {sub.Body.GetRawText()}");
        if (sub.Status is not (200 or 201))
        {
            return new HarnessResult { Ok = false, Error = $"session HTTP {sub.Status}: {sub.Body.GetRawText()}" };
        }
        string sessionId = sub.Body.GetProperty("sessionId").GetString()!;

        var exec = await Send(HttpMethod.Post, $"v1/sessions/{sessionId}/exec", new
        {
            command = o.Command,
            shell = o.Shell,
            cwd = o.Cwd,
            timeoutMs = o.TimeoutMs,
            idempotencyKey = "harness-" + Guid.NewGuid().ToString("N"),
            reason = "harness CLI 模拟调用",
        }).ConfigureAwait(false);
        if (exec.Status != 202)
        {
            return new HarnessResult { Ok = false, SessionId = sessionId, Error = $"exec HTTP {exec.Status}: {exec.Body.GetRawText()}" };
        }
        string jobId = exec.Body.GetProperty("jobId").GetString()!;
        o.Out.WriteLine($"exec: HTTP 202 jobId={jobId} state={exec.Body.GetProperty("state").GetString()}");

        JsonElement finalEvent;
        try
        {
            finalEvent = await ws.WaitForAsync(e =>
            {
                if (!e.TryGetProperty("type", out var t) || t.GetString() != "event")
                {
                    return false;
                }
                if (!e.TryGetProperty("jobId", out var jid) || jid.GetString() != jobId)
                {
                    return false;
                }
                string ev = e.GetProperty("event").GetString() ?? string.Empty;
                return ev is "job.finished" or "job.denied";
            }, o.WaitTimeoutMs, 0, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new HarnessResult { Ok = false, SessionId = sessionId, JobId = jobId, Error = "等待 job.finished/job.denied 超时（命令可能仍在等待被控端本机确认）" };
        }

        // 输出所有与 job 相关的事件（等待确认 → 状态 → 输出 → 完成/拒绝）
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        string state = "unknown";
        int? exitCode = null;
        string? errorCode = null;
        foreach (JsonElement ev in ws.Events)
        {
            if (!ev.TryGetProperty("jobId", out var jid) || jid.GetString() != jobId)
            {
                continue;
            }
            string name = ev.GetProperty("event").GetString() ?? string.Empty;
            if (!ev.TryGetProperty("data", out var data))
            {
                continue;
            }
            switch (name)
            {
                case "job.waiting_confirm":
                    o.Out.WriteLine($"event job.waiting_confirm risk={data.GetProperty("riskLevel").GetString()} summary={data.GetProperty("summary").GetString()} (等待被控端本机用户确认)");
                    break;
                case "job.state":
                    o.Out.WriteLine($"event job.state state={data.GetProperty("state").GetString()}");
                    break;
                case "job.output":
                    string stream = data.GetProperty("stream").GetString() ?? "stdout";
                    string encoding = data.TryGetProperty("encoding", out var encEl) ? encEl.GetString() ?? "utf-8" : "utf-8";
                    string text = data.GetProperty("data").GetString() ?? string.Empty;
                    if (encoding == "base64")
                    {
                        try
                        {
                            text = Encoding.UTF8.GetString(Convert.FromBase64String(text));
                        }
                        catch (FormatException)
                        {
                        }
                    }
                    if (stream == "stderr")
                    {
                        stderr.Append(text);
                    }
                    else
                    {
                        stdout.Append(text);
                    }
                    break;
                case "job.finished":
                    state = data.GetProperty("state").GetString() ?? "unknown";
                    if (data.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number)
                    {
                        exitCode = ec.GetInt32();
                    }
                    break;
                case "job.denied":
                    state = "denied";
                    errorCode = data.GetProperty("code").GetString();
                    break;
            }
        }
        if (state == "unknown" && finalEvent.TryGetProperty("event", out var fe))
        {
            if (fe.GetString() == "job.denied")
            {
                state = "denied";
                errorCode = finalEvent.GetProperty("data").GetProperty("code").GetString();
            }
        }
        o.Out.Write(stdout.ToString());
        if (stderr.Length > 0)
        {
            o.Err.Write(stderr.ToString());
        }
        o.Out.WriteLine();
        o.Out.WriteLine($"events: {ws.Events.Count} 条（含 job.* 事件）");

        var jobGet = await Send(HttpMethod.Get, $"v1/jobs/{jobId}").ConfigureAwait(false);
        o.Out.WriteLine($"job: HTTP {jobGet.Status} {jobGet.Body.GetProperty("job").GetRawText()}");
        var audit = await Send(HttpMethod.Get, $"v1/audit?jobId={Uri.EscapeDataString(jobId)}&limit=200").ConfigureAwait(false);
        o.Out.WriteLine($"audit: HTTP {audit.Status} items={audit.Body.GetProperty("items").GetArrayLength()}");
        var close = await Send(HttpMethod.Delete, $"v1/sessions/{sessionId}").ConfigureAwait(false);
        o.Out.WriteLine($"session close: HTTP {close.Status}");

        bool ok = state is "exited" or "cancelled" or "timeout" && (state != "exited" || exitCode == 0);
        return new HarnessResult
        {
            Ok = ok,
            SessionId = sessionId,
            JobId = jobId,
            State = state,
            ExitCode = exitCode,
            Error = errorCode,
            Output = stdout.ToString(),
            ErrorOutput = stderr.ToString(),
        };
    }
}
