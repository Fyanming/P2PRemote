using System.Diagnostics;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;

namespace P2PRemote.AgentIT;

/// <summary>
/// Windows 实机验证（真实 PowerShell/cmd 执行器、DPAPI、逐条确认、可见性、审计与 Harness）：
/// 运行 `AgentIT winsmoke`。使用临时目录，不修改系统显示/永久设置，不重启。
/// </summary>
internal static class WindowsSmoke
{
    private sealed class CheckList
    {
        public readonly List<(string Name, bool Ok, string? Detail)> Items = new();
        public void Add(string name, bool ok, string? detail = null)
        {
            Items.Add((name, ok, detail));
            Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
            Console.Out.Flush();
        }
    }

    public static async Task<int> RunAsync()
    {
        var checks = new CheckList();
        if (!OperatingSystem.IsWindows())
        {
            checks.Add("winsmoke-requires-windows", false, $"当前 OS: {Environment.OSVersion}");
            return Print(checks);
        }
        Console.WriteLine($"WINSMOKE_ENV os={Environment.OSVersion} user={Environment.UserName} session={Process.GetCurrentProcess().SessionId} " +
                          $"dotnet={Environment.Version} defaultAudit={new HostSettings().AuditDirectory}");

        // ---------- DPAPI：设备身份 ----------
        string tempRoot = Path.Combine(Path.GetTempPath(), "p2prm-winsmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            {
                string keyPath = Path.Combine(tempRoot, "keys", "device_identity.key");
                DeviceIdentity id1 = DeviceIdentityStore.LoadOrCreate(keyPath);
                DeviceIdentity id2 = DeviceIdentityStore.LoadOrCreate(keyPath);
                string raw = File.ReadAllText(keyPath);
                bool dpapiOk = id1.PublicKeyBase64Url == id2.PublicKeyBase64Url &&
                               id1.PublicKeyBase64Url.Length == 43 &&
                               raw.Contains("\"Protector\":\"dpapi-current-user\"", StringComparison.Ordinal) &&
                               !raw.Contains(Convert.ToBase64String(id1.ExportSeed()), StringComparison.Ordinal) &&
                               !raw.Contains(Convert.ToHexString(id1.ExportSeed()), StringComparison.OrdinalIgnoreCase);
                byte[] msg = Encoding.UTF8.GetBytes("windows-dpapi-sign");
                bool signOk = DeviceIdentity.VerifyBase64Url(id1.PublicKeyBase64Url, msg, id1.SignBase64Url(msg));
                checks.Add("windows-dpapi-device-identity", dpapiOk && signOk,
                    $"protector={ExtractProtector(raw)} pub={id1.PublicKeyBase64Url[..10]}… sign={signOk}");
            }

            // ---------- DPAPI：Agent API token ----------
            {
                string tokenPath = Path.Combine(tempRoot, "agent", "api-token.dat");
                var store1 = new AgentTokenStore(tokenPath);
                string token1 = store1.EnsureToken();
                var store2 = new AgentTokenStore(tokenPath);
                bool reloadOk = store2.IsConfigured && store2.Verify(token1) && store2.CurrentToken == token1;
                string token2 = store2.Rotate();
                var store3 = new AgentTokenStore(tokenPath);
                bool rotateOk = token2 != token1 && token2.Length == 64 && store3.Verify(token2) && !store3.Verify(token1);
                string tokenRaw = File.ReadAllText(tokenPath);
                bool noPlaintext = !tokenRaw.Contains(token2, StringComparison.OrdinalIgnoreCase) &&
                                   tokenRaw.Contains("\"Protector\":\"dpapi-current-user\"", StringComparison.Ordinal);
                store3.Clear();
                var store4 = new AgentTokenStore(tokenPath);
                checks.Add("windows-dpapi-agent-token", reloadOk && rotateOk && noPlaintext && !store4.IsConfigured,
                    $"reload={reloadOk} rotate={rotateOk} no_plaintext={noPlaintext} cleared={!store4.IsConfigured}");
            }

            // ---------- 确认提示默认拒绝语义 ----------
            {
                var sw = new StringWriter();
                var rejectPrompt = new ConsoleHostConfirmPrompt(new StringReader("n\n"), sw);
                HostConfirmRequest req = new("cf_test", "job_test", "ses_test", "powershell", "Write-Output hi", null, null, null, null,
                    "normal", "powershell: Write-Output hi", "111111111", DateTimeOffset.UtcNow.AddSeconds(30));
                HostConfirmDecision nDecision = await rejectPrompt.RequestConfirmationAsync(req, CancellationToken.None);
                var allowPrompt = new ConsoleHostConfirmPrompt(new StringReader("y\n"), new StringWriter());
                HostConfirmDecision yDecision = await allowPrompt.RequestConfirmationAsync(req, CancellationToken.None);
                var eofPrompt = new ConsoleHostConfirmPrompt(new StringReader(string.Empty), new StringWriter());
                HostConfirmDecision eofDecision = await eofPrompt.RequestConfirmationAsync(req, CancellationToken.None);
                var adminReq = new HostAdminConfirmRequest("ses_test", "111111111", "test", DateTimeOffset.UtcNow.AddSeconds(30));
                var adminReject = new ConsoleHostConfirmPrompt(new StringReader("\n"), new StringWriter());
                HostConfirmDecision adminDecision = await adminReject.RequestAdminModeConfirmationAsync(adminReq, CancellationToken.None);
                checks.Add("windows-console-confirm-default-reject",
                    nDecision == HostConfirmDecision.Rejected && yDecision == HostConfirmDecision.Allowed &&
                    eofDecision == HostConfirmDecision.Rejected && adminDecision == HostConfirmDecision.Rejected,
                    $"n={nDecision} y={yDecision} eof={eofDecision} admin_default={adminDecision}");
            }

            // ---------- Host + API 端到端：真实 PowerShell / cmd ----------
            await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions
            {
                ConfirmTimeoutMs = 5000,
                HostMaxOutputBytes = 4096,
                HostCancelGraceMs = 500,
                HostMaxTimeoutMs = 30000,
            });
            bool visibleDuringConfirm = false;
            string? summaryDuringConfirm = null;
            env.ConfirmPrompt.OnCommand = (confirmReq, cancelCt) =>
            {
                visibleDuringConfirm = env.Visibility.IsVisible && env.Visibility.CurrentJobSummary is not null;
                summaryDuringConfirm = env.Visibility.CurrentJobSummary;
                if (confirmReq.Command.Contains("DENY_WIN", StringComparison.Ordinal))
                {
                    return Task.FromResult(HostConfirmDecision.Rejected);
                }
                return Task.FromResult(HostConfirmDecision.Allowed);
            };

            var (openStatus, openBody) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
            string sessionId = openBody.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() ?? "" : "";
            checks.Add("windows-session-open", openStatus is 200 or 201 && openBody.GetProperty("state").GetString() == "connected",
                $"http={openStatus} state={(openBody.TryGetProperty("state", out var stEl) ? stEl.GetString() : "?")}");
            await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);

            // PowerShell：stdout/stderr/退出码 + 可见性
            {
                int start = ws.EventCount;
                string marker = "OUT_" + "MARKER_WIN_" + Guid.NewGuid().ToString("N")[..6];
                // 命令文本中不连续出现完整 marker，便于断言输出全文未写入审计
                string ps = $"Write-Output ('OUT_' + 'MARKER_WIN_{marker[^6..]}'); [Console]::Error.WriteLine('ps-err-' + 'OUT_' + 'MARKER_WIN_{marker[^6..]}'); Write-Output 'password=winsecret123'; exit 0";
                var (status, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = ps, shell = "powershell", timeoutMs = 10000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 15000).ConfigureAwait(false);
                await Task.Delay(150);
                var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
                JsonElement job = jobBody.GetProperty("job");
                var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                string stdout = string.Concat(outBody.GetProperty("chunks").EnumerateArray()
                    .Where(c => c.GetProperty("stream").GetString() == "stdout")
                    .Select(c => c.GetProperty("data").GetString()));
                string stderr = string.Concat(outBody.GetProperty("chunks").EnumerateArray()
                    .Where(c => c.GetProperty("stream").GetString() == "stderr")
                    .Select(c => c.GetProperty("data").GetString()));
                bool visibleCleared = env.Visibility.CurrentJobSummary is null;
                checks.Add("windows-powershell-streaming-exit",
                    status == 202 && fin.GetProperty("data").GetProperty("state").GetString() == "exited" &&
                    job.GetProperty("exitCode").GetInt32() == 0 &&
                    stdout.Contains(marker) && stderr.Contains("ps-err-" + marker) &&
                    !job.GetProperty("truncated").GetBoolean(),
                    $"exit={job.GetProperty("exitCode")} stdout_len={stdout.Length} stderr_len={stderr.Length}");
                checks.Add("windows-visible-indicator", visibleDuringConfirm && visibleCleared && !string.IsNullOrEmpty(summaryDuringConfirm),
                    $"during={visibleDuringConfirm} cleared={visibleCleared} summary={summaryDuringConfirm}");

                // 审计：事件完整、输出全文不落盘、口令脱敏
                string hostAudit = ReadAudit(env.HostAudit.DirectoryPath);
                checks.Add("windows-audit-fields-redaction",
                    hostAudit.Contains("\"event\":\"exec_requested\"") &&
                    hostAudit.Contains("\"event\":\"confirm_shown\"") &&
                    hostAudit.Contains("\"event\":\"confirm_result\"") &&
                    hostAudit.Contains("\"event\":\"exec_started\"") &&
                    hostAudit.Contains("\"event\":\"exec_finished\"") &&
                    hostAudit.Contains("\"commandSha256\"") &&
                    hostAudit.Contains("\"hostAuditId\":\"ha_") &&
                    hostAudit.Contains("password=***") &&
                    !hostAudit.Contains("winsecret123", StringComparison.Ordinal) &&
                    !hostAudit.Contains(marker, StringComparison.Ordinal),
                    $"audit_len={hostAudit.Length}");
            }

            // cmd：stdout/stderr/非零退出码
            {
                var (status, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "echo cmd-out-win & echo cmd-err-win 1>&2 & exit /b 7", shell = "cmd", timeoutMs = 10000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 15000).ConfigureAwait(false);
                await Task.Delay(100);
                var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
                JsonElement job = jobBody.GetProperty("job");
                var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                string stdout = string.Concat(outBody.GetProperty("chunks").EnumerateArray()
                    .Where(c => c.GetProperty("stream").GetString() == "stdout").Select(c => c.GetProperty("data").GetString()));
                string stderr = string.Concat(outBody.GetProperty("chunks").EnumerateArray()
                    .Where(c => c.GetProperty("stream").GetString() == "stderr").Select(c => c.GetProperty("data").GetString()));
                checks.Add("windows-cmd-streaming-exit",
                    status == 202 && fin.GetProperty("data").GetProperty("state").GetString() == "exited" &&
                    job.GetProperty("exitCode").GetInt32() == 7 &&
                    stdout.Contains("cmd-out-win") && stderr.Contains("cmd-err-win"),
                    $"exit={job.GetProperty("exitCode")} out={stdout.Trim()} err={stderr.Trim()}");
            }

            // 本机拒绝 → USER_REJECTED
            {
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "Write-Output 'DENY_WIN'", shell = "powershell", timeoutMs = 10000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 10000).ConfigureAwait(false);
                checks.Add("windows-confirm-reject",
                    fin.GetProperty("event").GetString() == "job.denied" &&
                    fin.GetProperty("data").GetProperty("code").GetString() == "USER_REJECTED",
                    fin.GetProperty("data").GetRawText());
            }

            // 危险命令/管理员命令策略（真实命令文本）
            {
                int confirmBefore = env.ConfirmPrompt.SeenRequests.Count;
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "Set-Service -Name wuauserv -StartupType Disabled", shell = "powershell", timeoutMs = 10000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 10000).ConfigureAwait(false);
                checks.Add("windows-admin-policy-deny",
                    fin.GetProperty("event").GetString() == "job.denied" &&
                    fin.GetProperty("data").GetProperty("code").GetString() == "ADMIN_REQUIRED" &&
                    env.ConfirmPrompt.SeenRequests.Count == confirmBefore,
                    fin.GetProperty("data").GetRawText());
            }

            // 取消运行中 PowerShell（含进程树清理标记检查）
            {
                string marker = "cancel-marker-" + Guid.NewGuid().ToString("N")[..8];
                string cmd = $"# {marker}\nStart-Sleep -Seconds 20; Write-Output 'never-reached'";
                int start = ws.EventCount;
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = cmd, shell = "powershell", timeoutMs = 25000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await ws.WaitForAsync(e => IsEvent(e, "job.state", jobId) &&
                    e.GetProperty("data").GetProperty("state").GetString() == "running", 6000, start);
                await Task.Delay(300);
                var sw = Stopwatch.StartNew();
                await env.RequestAsync(HttpMethod.Post, $"/v1/jobs/{jobId}/cancel", new { reason = "winsmoke cancel" });
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 8000).ConfigureAwait(false);
                long elapsed = sw.ElapsedMilliseconds;
                await Task.Delay(500);
                int leftover = CountProcessesByCommandLineMarker("powershell", marker);
                checks.Add("windows-cancel-kills-process-tree",
                    fin.GetProperty("data").GetProperty("state").GetString() == "cancelled" && elapsed < 6000 && leftover == 0,
                    $"elapsed={elapsed}ms leftover={leftover}");
            }

            // 超时强杀
            {
                var sw = Stopwatch.StartNew();
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "Start-Sleep -Seconds 15", shell = "powershell", timeoutMs = 400 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 8000).ConfigureAwait(false);
                long elapsed = sw.ElapsedMilliseconds;
                checks.Add("windows-timeout-kills",
                    fin.GetProperty("data").GetProperty("state").GetString() == "timeout" && elapsed < 6000,
                    $"elapsed={elapsed}ms state={fin.GetProperty("data").GetProperty("state").GetString()}");
            }

            // 输出截断（Host 策略 1024）
            {
                env.HostSettings.MaxOutputBytes = 1024;
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "$s = 'A' * 4000; Write-Output $s", shell = "powershell", timeoutMs = 10000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId, 10000).ConfigureAwait(false);
                var (_, jobBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}");
                JsonElement job = jobBody.GetProperty("job");
                long outputBytes = job.GetProperty("outputBytes").GetInt64();
                checks.Add("windows-output-truncated",
                    job.GetProperty("truncated").GetBoolean() && outputBytes > 0 && outputBytes <= 1024,
                    $"outputBytes={outputBytes} truncated={job.GetProperty("truncated").GetBoolean()}");
                env.HostSettings.MaxOutputBytes = 4096;
            }

            // 审计保留期清理（90 天，临时目录）
            {
                string oldFile = Path.Combine(env.HostAudit.DirectoryPath, "agent-host-202001.jsonl");
                await File.WriteAllTextAsync(oldFile, "{\"event\":\"old\"}\n");
                File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-120));
                int deleted = env.HostAudit.PruneOldLogs(DateTimeOffset.UtcNow);
                checks.Add("windows-audit-retention-prune", deleted >= 1 && !File.Exists(oldFile), $"deleted={deleted}");
            }

            // Harness CLI（真实 PowerShell）
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                HarnessResult result = await HarnessCli.ExecuteAsync(new HarnessOptions
                {
                    Url = env.BaseUrl,
                    Token = env.Token,
                    DeviceId = "222222222",
                    Command = "Write-Output 'win-harness-ok'",
                    Shell = "powershell",
                    TimeoutMs = 10000,
                    WaitTimeoutMs = 15000,
                    Out = stdout,
                    Err = stderr,
                });
                checks.Add("windows-harness-cli-powershell",
                    result.Ok && result.State == "exited" && result.ExitCode == 0 && result.Output.Contains("win-harness-ok"),
                    $"state={result.State} exit={result.ExitCode} err={result.Error}");
            }

            // 会话关闭 → 会话级可见性消失
            var (delStatus, delBody) = await env.RequestAsync(HttpMethod.Delete, $"/v1/sessions/{sessionId}");
            await Task.Delay(150);
            checks.Add("windows-session-close-visibility", delStatus == 200 && !env.Visibility.IsVisible,
                $"delete={delStatus} state={(delBody.TryGetProperty("state", out var ds) ? ds.GetString() : "?")}");
        }
        catch (Exception ex)
        {
            checks.Add("windows-smoke-unexpected", false, $"{ex.GetType().Name}: {ex.Message}");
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
        return Print(checks);
    }

    private static string ExtractProtector(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("Protector", out var p) ? p.GetString() ?? "" : "";
        }
        catch
        {
            return "";
        }
    }

    private static string ReadAudit(string directory)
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

    private static async Task<JsonElement> WaitJobFinishedAsync(TestWsClient ws, string jobId, int timeoutMs)
    {
        return await ws.WaitForAsync(e =>
        {
            if (!e.TryGetProperty("type", out var t) || t.GetString() != "event")
            {
                return false;
            }
            if (!e.TryGetProperty("jobId", out var jid) || jid.GetString() != jobId)
            {
                return false;
            }
            string ev = e.GetProperty("event").GetString() ?? "";
            return ev is "job.finished" or "job.denied";
        }, timeoutMs, 0).ConfigureAwait(false);
    }

    private static bool IsEvent(JsonElement e, string eventName, string jobId)
    {
        return e.TryGetProperty("type", out var t) && t.GetString() == "event" &&
               e.TryGetProperty("event", out var ev) && ev.GetString() == eventName &&
               e.TryGetProperty("jobId", out var jid) && jid.GetString() == jobId;
    }

    private static int CountProcessesByCommandLineMarker(string processName, string marker)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                ArgumentList =
                {
                    "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                    $"@(Get-CimInstance Win32_Process -Filter \"Name='{processName}.exe'\" | Where-Object {{ $_.ProcessId -ne $PID -and $_.CommandLine -like '*{marker}*' }}).Count",
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return -1;
            }
            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(5000);
            return int.TryParse(output, out int count) ? count : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static int Print(CheckList checks)
    {
        int failed = checks.Items.Count(c => !c.Ok);
        Console.WriteLine($"WINSMOKE_RESULT {(failed == 0 ? "PASS" : "FAIL")} ({checks.Items.Count - failed}/{checks.Items.Count})");
        Console.Out.Flush();
        return failed == 0 ? 0 : 1;
    }
}
