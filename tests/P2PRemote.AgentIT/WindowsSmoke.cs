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
                HostMaxOutputBytes = 200_000,
                HostCancelGraceMs = 500,
                HostMaxTimeoutMs = 30000,
                Trace = msg => Console.WriteLine("TRACE " + msg),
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
            bool hostElevated = HostPrivilege.IsElevated();
            JsonElement caps = openBody.GetProperty("capabilities");
            bool capElevated = caps.TryGetProperty("elevated", out var elevEl) && elevEl.GetBoolean();
            bool capRestricted = caps.TryGetProperty("restrictedToken", out var restEl) && restEl.GetBoolean();
            await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token);

            // DEF-05：权限上报一致性 + 普通命令不得以管理员身份运行
            {
                string roleScript = "try { $role = ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)); Write-Output ('ROLE=' + $role) } catch { Write-Output ('ERR=' + $_.Exception.Message) }; whoami.exe /priv";
                var (_, respPriv) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = roleScript, shell = "powershell", timeoutMs = 10000 });
                string jobId = respPriv.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId, 15000).ConfigureAwait(false);
                var (_, outBodyPriv) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                var decodedPriv = DecodeOutput(outBodyPriv);
                // 再跑一次（首个命令可能使用完整过滤令牌；后续普通命令走稳定降级路径）
                var (_, respPriv2) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = roleScript, shell = "powershell", timeoutMs = 10000 });
                string jobId2 = respPriv2.TryGetProperty("jobId", out var jid2) ? jid2.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId2, 15000).ConfigureAwait(false);
                var (_, outBodyPriv2) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId2}/output?afterSeq=0");
                var decodedPriv2 = DecodeOutput(outBodyPriv2);
                bool role1Present = decodedPriv.Stdout.Contains("ROLE=", StringComparison.OrdinalIgnoreCase);
                bool role2Present = decodedPriv2.Stdout.Contains("ROLE=", StringComparison.OrdinalIgnoreCase);
                bool role1Admin = decodedPriv.Stdout.Contains("ROLE=True", StringComparison.OrdinalIgnoreCase);
                bool role2Admin = decodedPriv2.Stdout.Contains("ROLE=True", StringComparison.OrdinalIgnoreCase);
                bool privilegesStripped = !decodedPriv2.Stdout.Contains("SeDebugPrivilege", StringComparison.Ordinal) &&
                                          !decodedPriv2.Stdout.Contains("SeTakeOwnershipPrivilege", StringComparison.Ordinal);
                // DEF-05：完整 UAC 过滤令牌（Administrators 仅拒绝组）在 Session 0 通过私有窗口站/桌面运行；普通命令不得为管理员角色。
                checks.Add("windows-privilege-downgrade-normal-command",
                    capElevated == hostElevated && (hostElevated
                        ? capRestricted && role1Present && role2Present && privilegesStripped && !role1Admin && !role2Admin
                        : role1Present && role2Present && !role1Admin && !role2Admin),
                    $"hostElevated={hostElevated} capElevated={capElevated} restricted={capRestricted} privilegesStripped={privilegesStripped} roleAdminFirst={role1Admin} roleAdminFallback={role2Admin} (Session={Process.GetCurrentProcess().SessionId})");
            }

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
                var decodedPs = DecodeOutput(outBody);
                string stdout = decodedPs.Stdout;
                string stderr = decodedPs.Stderr;
                bool visibleCleared = env.Visibility.CurrentJobSummary is null;
                if (fin.GetProperty("data").GetProperty("state").GetString() != "exited")
                {
                    Console.WriteLine("PS_JOB_FIN=" + fin.GetRawText());
                }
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
                var decodedCmd = DecodeOutput(outBody);
                string stdout = decodedCmd.Stdout;
                string stderr = decodedCmd.Stderr;
                checks.Add("windows-cmd-streaming-exit",
                    status == 202 && fin.GetProperty("data").GetProperty("state").GetString() == "exited" &&
                    job.GetProperty("exitCode").GetInt32() == 7 &&
                    stdout.Contains("cmd-out-win") && stderr.Contains("cmd-err-win"),
                    $"exit={job.GetProperty("exitCode")} out={stdout.Trim()} err={stderr.Trim()}");
            }

            // P0-05：受限令牌/Session 0 回退不得二次执行（命令以 0xC0000142 结束且无输出，副作用只允许一次）
            {
                string countFile = Path.Combine(env.TempDir, "p0-05-double-" + Guid.NewGuid().ToString("N") + ".txt");
                string escaped = countFile.Replace("'", "''");
                string doubleScript = $"$c = '{escaped}'; Add-Content -LiteralPath $c 'x'; exit -1073741502";
                var (_, respDouble) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = doubleScript, shell = "powershell", timeoutMs = 10000 });
                string doubleJobId = respDouble.TryGetProperty("jobId", out var dj) ? dj.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, doubleJobId, 10000).ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
                int lines = File.Exists(countFile) ? File.ReadAllLines(countFile).Length : -1;
                string auditAfter = ReadAudit(env.HostAudit.DirectoryPath);
                bool hasLaunchMode = auditAfter.Contains("\"launchMode\":\"restricted-", StringComparison.Ordinal) ||
                                     auditAfter.Contains("\"launchMode\":\"admin-full-token\"", StringComparison.Ordinal) ||
                                     auditAfter.Contains("\"launchMode\":\"standard-user\"", StringComparison.Ordinal);
                checks.Add("windows-p0-05-no-double-exec-and-launch-audit",
                    lines == 1 && hasLaunchMode,
                    $"execCount={lines} launchModeAudited={hasLaunchMode}");

                string missingCwd = Path.Combine(env.TempDir, "p0-05-missing-" + Guid.NewGuid().ToString("N"));
                var (_, respMissing) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "Write-Output 'SHOULD_NOT_RUN'", shell = "powershell", cwd = missingCwd, timeoutMs = 5000 });
                string missingJobId = respMissing.TryGetProperty("jobId", out var mj) ? mj.GetString() ?? "" : "";
                JsonElement missingFin = await WaitJobFinishedAsync(ws, missingJobId, 8000).ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
                string auditMissing = ReadAudit(env.HostAudit.DirectoryPath);
                checks.Add("windows-p0-05-missing-cwd-fails-once",
                    missingFin.GetProperty("data").GetProperty("state").GetString() == "failed" &&
                    auditMissing.Contains("工作目录不存在", StringComparison.Ordinal),
                    missingFin.GetProperty("data").GetRawText());
            }

            // DEF-02：Windows 中文输出（PowerShell >16KB 多字节 / cmd chcp 65001）与二进制 base64 往返
            {
                var (_, respCn) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "Write-Output '中文输出测试'; Write-Output ('汉字' * 5000)", shell = "powershell", timeoutMs = 15000 });
                string jobId = respCn.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId, 15000).ConfigureAwait(false);
                var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                var dec = DecodeOutput(outBody);
                int hanCount = dec.Stdout.Count(c => c == '汉');
                checks.Add("windows-powershell-chinese-utf8",
                    dec.Stdout.Contains("中文输出测试") && hanCount == 5000 && !dec.Stdout.Contains('\uFFFD'),
                    $"stdoutUtf8={dec.AllUtf8} hanCount={hanCount} len={dec.Stdout.Length} stderrLen={dec.StderrBytes.Length}");
            }
            {
                var (_, respCnCmd) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "echo 中文CMD输出", shell = "cmd", timeoutMs = 10000 });
                string jobId = respCnCmd.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId, 10000).ConfigureAwait(false);
                var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                var dec = DecodeOutput(outBody);
                checks.Add("windows-cmd-chinese-utf8", dec.Stdout.Contains("中文CMD输出", StringComparison.Ordinal),
                    $"out={dec.Stdout.Trim()} utf8={dec.AllUtf8}");
            }
            {
                var (_, respBin) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = "$s=[Console]::OpenStandardOutput(); $s.WriteByte(0x41); $s.WriteByte(0xFF); $s.WriteByte(0xFE); $s.WriteByte(0x42); $s.WriteByte(0x00); $s.WriteByte(0x43); $s.Flush()", shell = "powershell", timeoutMs = 10000 });
                string jobId = respBin.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await WaitJobFinishedAsync(ws, jobId, 10000).ConfigureAwait(false);
                var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                var dec = DecodeOutput(outBody);
                byte[] expected = [0x41, 0xFF, 0xFE, 0x42, 0x00, 0x43];
                checks.Add("windows-binary-output-base64", !dec.AllUtf8 && dec.StdoutBytes.SequenceEqual(expected),
                    $"utf8={dec.AllUtf8} stdout={Convert.ToHexString(dec.StdoutBytes)} stderrLen={dec.StderrBytes.Length}");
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

            // 取消运行中 PowerShell（Job Object 杀整棵进程树，含 Start-Process 子进程）
            {
                string marker = "cancel-marker-" + Guid.NewGuid().ToString("N")[..8];
                string cmd = $"# {marker}\n$p = Start-Process powershell -ArgumentList '-NoProfile','-WindowStyle','Hidden','-Command','Start-Sleep -Seconds 25' -PassThru; Write-Output ('CHILD_PID=' + $p.Id); Start-Sleep -Seconds 25";
                int start = ws.EventCount;
                var (_, resp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/exec",
                    new { command = cmd, shell = "powershell", timeoutMs = 30000 });
                string jobId = resp.TryGetProperty("jobId", out var jid) ? jid.GetString() ?? "" : "";
                await ws.WaitForAsync(e => IsEvent(e, "job.state", jobId) &&
                    e.GetProperty("data").GetProperty("state").GetString() == "running", 6000, start);
                int childPid = 0;
                for (int i = 0; i < 30 && childPid == 0; i++)
                {
                    await Task.Delay(150);
                    var (_, outBody) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{jobId}/output?afterSeq=0");
                    var dec = DecodeOutput(outBody);
                    int idx = dec.Stdout.IndexOf("CHILD_PID=", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        string tail = dec.Stdout[(idx + "CHILD_PID=".Length)..];
                        int nl = tail.IndexOfAny(new[] { '\r', '\n', ' ' });
                        string digits = nl >= 0 ? tail[..nl] : tail;
                        int.TryParse(digits.Trim(), out childPid);
                    }
                }
                var sw = Stopwatch.StartNew();
                await env.RequestAsync(HttpMethod.Post, $"/v1/jobs/{jobId}/cancel", new { reason = "winsmoke cancel" });
                JsonElement fin = await WaitJobFinishedAsync(ws, jobId, 8000).ConfigureAwait(false);
                long elapsed = sw.ElapsedMilliseconds;
                await Task.Delay(600);
                int leftover = CountProcessesByCommandLineMarker("powershell", marker);
                bool childAlive = childPid > 0 && IsProcessAlive(childPid);
                checks.Add("windows-cancel-kills-process-tree",
                    fin.GetProperty("data").GetProperty("state").GetString() == "cancelled" && elapsed < 6000 &&
                    leftover == 0 && childPid > 0 && !childAlive,
                    $"elapsed={elapsed}ms leftover={leftover} childPid={childPid} childAlive={childAlive}");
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
                env.HostSettings.MaxOutputBytes = 200_000;
            }

            // P0-03：管理员会话中普通命令仍走受限令牌；关闭 AdminAllowed 立即撤销会话管理员模式
            {
                await using TestEnv adminEnv = await TestEnv.StartAsync(new TestEnvOptions
                {
                    AdminAllowed = true,
                    AllowAdminRequest = true,
                    ConfirmTimeoutMs = 5000,
                    HostMaxOutputBytes = 200_000,
                    HostCancelGraceMs = 500,
                    HostMaxTimeoutMs = 30000,
                    Trace = msg => Console.WriteLine("TRACE-ADMIN " + msg),
                });
                adminEnv.ConfirmPrompt.OnAdmin = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
                adminEnv.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
                var (_, adminOpen) = await adminEnv.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 });
                string adminSid = adminOpen.TryGetProperty("sessionId", out var asid) ? asid.GetString() ?? "" : "";
                await using var adminWs = await TestWsClient.ConnectAsync(adminEnv.Server.Port, adminEnv.Token);
                var (adminReqStatus, _) = await adminEnv.RequestAsync(HttpMethod.Post, $"/v1/sessions/{adminSid}/admin-request", new { reason = "winsmoke-p0-03" });
                await Task.Delay(800).ConfigureAwait(false);
                string auditAfterAdmin = ReadAudit(adminEnv.HostAudit.DirectoryPath);
                bool adminEnabled = auditAfterAdmin.Contains("\"event\":\"admin_mode_result\"", StringComparison.Ordinal) &&
                                    auditAfterAdmin.Contains("\"state\":\"enabled\"", StringComparison.Ordinal);
                bool adminElevated = HostPrivilege.IsElevated();

                bool normalRoleNotAdmin = true;
                bool normalAuditOk = true;
                if (adminElevated)
                {
                    string roleScript = "try { $role = ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)); Write-Output ('ROLE=' + $role) } catch { Write-Output ('ERR=' + $_.Exception.Message) }; whoami.exe /priv";
                    var (_, respNormal) = await adminEnv.RequestAsync(HttpMethod.Post, $"/v1/sessions/{adminSid}/exec",
                        new { command = roleScript, shell = "powershell", timeoutMs = 10000 });
                    string normalJobId = respNormal.TryGetProperty("jobId", out var nj) ? nj.GetString() ?? "" : "";
                    await WaitJobFinishedAsync(adminWs, normalJobId, 15000).ConfigureAwait(false);
                    await Task.Delay(200).ConfigureAwait(false);
                    var (_, outNormal) = await adminEnv.RequestAsync(HttpMethod.Get, $"/v1/jobs/{normalJobId}/output?afterSeq=0");
                    var decodedNormal = DecodeOutput(outNormal);
                    normalRoleNotAdmin = decodedNormal.Stdout.Contains("ROLE=False", StringComparison.OrdinalIgnoreCase) &&
                                         !decodedNormal.Stdout.Contains("ROLE=True", StringComparison.OrdinalIgnoreCase);
                    string auditNormal = ReadAudit(adminEnv.HostAudit.DirectoryPath);
                    normalAuditOk = auditNormal.Contains("\"adminMode\":false", StringComparison.Ordinal) &&
                                    auditNormal.Contains("\"usedRestrictedToken\":true", StringComparison.Ordinal);
                }

                adminEnv.HostSettings.AdminAllowed = false;
                await Task.Delay(800).ConfigureAwait(false);
                string auditRevoked = ReadAudit(adminEnv.HostAudit.DirectoryPath);
                bool revokedAudit = !adminElevated ||
                                    (auditRevoked.Contains("\"event\":\"admin_mode_result\"", StringComparison.Ordinal) &&
                                     auditRevoked.Contains("\"state\":\"disabled\"", StringComparison.Ordinal) &&
                                     auditRevoked.Contains("\"reason\":\"policy_changed\"", StringComparison.Ordinal));
                var (_, respAdminDenied) = await adminEnv.RequestAsync(HttpMethod.Post, $"/v1/sessions/{adminSid}/exec",
                    new { command = "Set-Service -Name p2ptest -StartupType Disabled", shell = "powershell", timeoutMs = 5000 });
                string adminDeniedJobId = respAdminDenied.TryGetProperty("jobId", out var aj) ? aj.GetString() ?? "" : "";
                JsonElement adminDeniedFin = await WaitJobFinishedAsync(adminWs, adminDeniedJobId, 8000).ConfigureAwait(false);
                bool adminDenied = adminDeniedFin.GetProperty("event").GetString() == "job.denied" &&
                                   adminDeniedFin.GetProperty("data").GetProperty("code").GetString() == "ADMIN_REQUIRED";
                checks.Add("windows-p0-03-admin-per-command-and-revoke",
                    adminReqStatus is 202 or 200 &&
                    (adminElevated ? adminEnabled && normalRoleNotAdmin && normalAuditOk : true) &&
                    revokedAudit && adminDenied,
                    $"elevated={adminElevated} adminStatus={adminReqStatus} enabled={adminEnabled} normalRoleNotAdmin={normalRoleNotAdmin} normalAudit={normalAuditOk} revoked={revokedAudit} adminDenied={adminDenied}");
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

            // BLK-01：真实 AgentCli 子进程 --harness-approval prompt/auto/deny（Windows 实机）
            await CliApprovalTests.RunAsync((name, ok, detail) => checks.Add("windows-" + name, ok, detail));

            // NEW-R5-01：WPF Host/App WAN 设备身份与 offer e2e:true（Windows 实机直连+强制中继）
            await WpfParityTests.RunAsync((name, ok, detail) => checks.Add("windows-" + name, ok, detail));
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

    private static (string Stdout, string Stderr, byte[] StdoutBytes, byte[] StderrBytes, byte[] AllBytes, bool AllUtf8) DecodeOutput(JsonElement outBody)
    {
        var stdoutText = new StringBuilder();
        var stderrText = new StringBuilder();
        var stdoutBytes = new List<byte>();
        var stderrBytes = new List<byte>();
        var allBytes = new List<byte>();
        bool allUtf8 = true;
        foreach (JsonElement c in outBody.GetProperty("chunks").EnumerateArray())
        {
            string stream = c.GetProperty("stream").GetString() ?? "stdout";
            string enc = c.TryGetProperty("encoding", out var e) ? e.GetString() ?? "utf-8" : "utf-8";
            string data = c.GetProperty("data").GetString() ?? "";
            byte[] raw;
            string text;
            if (enc == "base64")
            {
                allUtf8 = false;
                raw = Convert.FromBase64String(data);
                text = Encoding.UTF8.GetString(raw);
            }
            else
            {
                raw = Encoding.UTF8.GetBytes(data);
                text = data;
            }
            allBytes.AddRange(raw);
            if (stream == "stderr")
            {
                stderrText.Append(text);
                stderrBytes.AddRange(raw);
            }
            else
            {
                stdoutText.Append(text);
                stdoutBytes.AddRange(raw);
            }
        }
        return (stdoutText.ToString(), stderrText.ToString(), stdoutBytes.ToArray(), stderrBytes.ToArray(), allBytes.ToArray(), allUtf8);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static int CountOf(string text, string needle)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle))
        {
            return 0;
        }
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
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
