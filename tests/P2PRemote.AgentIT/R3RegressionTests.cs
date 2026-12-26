using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session;
using P2PRemote.Session.Channel4;
using P2PRemote.Session.Host;
using P2PRemote.Session.Security;
using P2PRemote.Transport;
using P2PRemote.Video;

namespace P2PRemote.AgentIT;

/// <summary>R3 缺陷报告（P0/P1）新增回归：Harness 范围、Agent-only 生命周期、管理员联动、审计链严格校验、Console 竞态、UI 快照、脱敏白名单等。</summary>
internal static class R3RegressionTests
{
    private static string FreshDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2prm-r3-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string AuditFile(string dir, string pattern) =>
        Directory.EnumerateFiles(dir, pattern).Where(f => !AuditChain.IsExportFile(f)).OrderBy(f => f).Last();

    private sealed class FixedResolver : IHarnessProcessResolver
    {
        public HarnessProcessInfo Info { get; set; } = new("r3-harness.exe", "/opt/r3-harness", 4242, new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero), true);
        public HarnessProcessInfo Resolve(string remoteAddress, int remotePort, int serverPort) => Info;
    }

    private sealed class ScriptedLineReader : TextReader
    {
        private readonly ConcurrentQueue<TaskCompletionSource<string?>> _reads = new();
        private readonly List<TaskCompletionSource<string?>> _all = new();
        private readonly object _gate = new();

        public override string? ReadLine()
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _all.Add(tcs);
                Monitor.PulseAll(_gate);
            }
            return tcs.Task.GetAwaiter().GetResult();
        }

        public int ReadCount
        {
            get { lock (_gate) return _all.Count; }
        }

        public void CompleteRead(int index, string? line)
        {
            TaskCompletionSource<string?> tcs;
            lock (_gate)
            {
                while (_all.Count <= index)
                {
                    Monitor.Wait(_gate, 2000);
                }
                tcs = _all[index];
            }
            tcs.TrySetResult(line);
        }
    }

    private sealed class DummyCapture : IVideoCapture
    {
        public string Name => "dummy";
        public VideoFormat Format => new(320, 180, 60);
        public ValueTask<RawVideoFrame?> CaptureAsync(CancellationToken ct) => ValueTask.FromResult<RawVideoFrame?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyEncoder : IVideoEncoder
    {
        public string Name => "dummy-encoder";
        public VideoCodec Codec => VideoCodec.H264;
        public bool IsHardware => false;
        public string? FallbackReason => null;
        public ValueTask<IReadOnlyList<EncodedVideoFrame>> EncodeAsync(RawVideoFrame frame, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<EncodedVideoFrame>>(Array.Empty<EncodedVideoFrame>());
        public void RequestKeyFrame() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelayedChannel4Handler : IHostChannel4Handler
    {
        private readonly int _delayMs;
        public DelayedChannel4Handler(int delayMs) => _delayMs = delayMs;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CompletedNormally { get; private set; }
        public bool Cancelled { get; private set; }

        public async Task RunAsync(ArqConnection connection, HostChannel4Context context, CancellationToken ct)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(_delayMs, ct).ConfigureAwait(false);
                CompletedNormally = true;
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
            }
        }
    }

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        await TestAuditChainStrictAsync(check).ConfigureAwait(false);
        await TestConsoleStaleInputRaceAsync(check).ConfigureAwait(false);
        await TestJobSnapshotConcurrencyAsync(check).ConfigureAwait(false);
        await TestAuditReaderLatestAndExportAsync(check).ConfigureAwait(false);
        await TestAdminPerCommandAndRevokeAsync(check).ConfigureAwait(false);
        await TestAgentOnlyLifetimeAsync(check).ConfigureAwait(false);
        await TestHarnessScopeAsync(check).ConfigureAwait(false);
        await TestGateCooldownUnknownExpiryAsync(check).ConfigureAwait(false);
        await TestSharedStoreAndAuditDirAsync(check).ConfigureAwait(false);
        TestRedactionWhitelist(check);
        await CliApprovalTests.RunAsync(check).ConfigureAwait(false);
    }

    private static async Task TestAuditChainStrictAsync(Action<string, bool, string?> check)
    {
        // 空目录 / 删光 / 仅 export / 删 checkpoint 截尾 / 前缀删除 / 崩溃恢复 / 并发写 + verify
        string emptyDir = FreshDir("empty");
        string d1 = FreshDir("audit1");
        string d2 = FreshDir("audit2");
        string d3 = FreshDir("audit3");
        string d4 = FreshDir("audit4");
        try
        {
            AuditVerificationResult emptyRes = AuditChain.VerifyDirectory(emptyDir, "agent-host-*.jsonl", "host");
            check("r3-p0-04-empty-dir-fails", !emptyRes.Ok, $"ok={emptyRes.Ok} err={emptyRes.Error}");

            var h1 = new HostAuditLog(d1);
            for (int i = 1; i <= 5; i++)
            {
                h1.Write("exec_requested", e => { e.JobId = "job_" + i; e.Command = "echo " + i; });
            }
            check("r3-p0-04-baseline-ok", AuditChain.VerifyDirectory(d1, "agent-host-*.jsonl", "host").Ok, "baseline verify failed");
            // 删光日志文件保留 key/checkpoint
            foreach (string f in Directory.EnumerateFiles(d1, "agent-host-*.jsonl")) File.Delete(f);
            AuditVerificationResult goneRes = AuditChain.VerifyDirectory(d1, "agent-host-*.jsonl", "host");
            check("r3-p0-04-delete-all-logs-fails", !goneRes.Ok && goneRes.Error == "NO_ENTRIES_BUT_CHECKPOINT",
                $"ok={goneRes.Ok} err={goneRes.Error}");
            // 仅 export 文件（根目录内 export 命名）→ FAIL
            var h2 = new HostAuditLog(d2);
            h2.Write("session_open", e => e.SessionId = "ses_x");
            string onlyExportFile = Path.Combine(d2, "agent-host-export-20261226-000001-def.jsonl");
            File.Copy(AuditFile(d2, "agent-host-*.jsonl"), onlyExportFile, overwrite: true);
            foreach (string f in Directory.EnumerateFiles(d2, "agent-host-*.jsonl").Where(f => !AuditChain.IsExportFile(f)).ToList())
            {
                File.Delete(f);
            }
            AuditVerificationResult exportRes = AuditChain.VerifyDirectory(d2, "agent-host-*.jsonl", "host");
            check("r3-p0-04-export-only-fails", !exportRes.Ok, $"ok={exportRes.Ok} err={exportRes.Error}");

            // 删 checkpoint + 截尾 → 后续 Write 必须拒绝（不得重锚），verify 仍 FAIL
            var h3 = new HostAuditLog(d3);
            for (int i = 1; i <= 5; i++)
            {
                h3.Write("exec_requested", e => { e.JobId = "job_" + i; e.Command = "echo " + i; });
            }
            string file3 = AuditFile(d3, "agent-host-*.jsonl");
            string[] lines3 = File.ReadAllLines(file3);
            File.WriteAllLines(file3, lines3.Take(lines3.Length - 2));
            File.Delete(AuditChain.CheckpointPath(d3, "host"));
            var h3b = new HostAuditLog(d3);
            h3b.Write("exec_requested", e => { e.JobId = "job_after"; e.Command = "echo after"; });
            AuditVerificationResult reanchorRes = AuditChain.VerifyDirectory(d3, "agent-host-*.jsonl", "host");
            bool noCheckpointRecreated = !File.Exists(AuditChain.CheckpointPath(d3, "host"));
            check("r3-p0-04-delete-checkpoint-truncate-no-reanchor",
                h3b.WriteFailures > 0 && !reanchorRes.Ok && noCheckpointRecreated &&
                File.ReadAllLines(file3).Length == 3,
                $"failures={h3b.WriteFailures} verifyOk={reanchorRes.Ok} err={reanchorRes.Error} cpRecreated={!noCheckpointRecreated} lines={File.ReadAllLines(file3).Length}");

            // 删前缀无清理记录 → FAIL
            var h4 = new HostAuditLog(d4);
            for (int i = 1; i <= 5; i++)
            {
                h4.Write("exec_requested", e => { e.JobId = "job_" + i; e.Command = "echo " + i; });
            }
            string file4 = AuditFile(d4, "agent-host-*.jsonl");
            string[] lines4 = File.ReadAllLines(file4);
            File.WriteAllLines(file4, lines4.Skip(2));
            AuditVerificationResult prefixRes = AuditChain.VerifyDirectory(d4, "agent-host-*.jsonl", "host");
            check("r3-p0-04-prefix-delete-fails", !prefixRes.Ok && prefixRes.Errors.Any(e => e.Contains("firstSeq", StringComparison.Ordinal)),
                $"ok={prefixRes.Ok} err={prefixRes.Error} details={string.Join("; ", prefixRes.Errors.Take(2))}");
        }
        finally
        {
            foreach (string d in new[] { emptyDir, d1, d2, d3, d4 })
            {
                try { Directory.Delete(d, true); } catch { }
            }
        }

        // 崩溃恢复：append 成功但 checkpoint 未更新（尾多 1 条且 HMAC 衔接）→ 下次 Write 接续并 verify PASS
        string crashDir = FreshDir("crash");
        try
        {
            var h = new HostAuditLog(crashDir);
            for (int i = 1; i <= 3; i++) h.Write("exec_requested", e => e.JobId = "job_" + i);
            string cp3 = File.ReadAllText(AuditChain.CheckpointPath(crashDir, "host"));
            h.Write("exec_requested", e => e.JobId = "job_" + 4);
            File.WriteAllText(AuditChain.CheckpointPath(crashDir, "host"), cp3);
            AuditVerificationResult crashVerify = AuditChain.VerifyDirectory(crashDir, "agent-host-*.jsonl", "host");
            var h2 = new HostAuditLog(crashDir);
            h2.Write("exec_requested", e => e.JobId = "job_5");
            AuditVerificationResult recovered = AuditChain.VerifyDirectory(crashDir, "agent-host-*.jsonl", "host");
            check("r3-p1-04-crash-window-recovery",
                crashVerify.Ok && h2.WriteFailures == 0 && recovered.Ok && recovered.EntriesChecked == 5,
                $"crashVerify={crashVerify.Ok}/{crashVerify.Error} failures={h2.WriteFailures} recovered={recovered.Ok}/{recovered.EntriesChecked}/{recovered.Error}");
        }
        finally
        {
            try { Directory.Delete(crashDir, true); } catch { }
        }

        // 并发写 + 并发 verify：无重复 seq、无读写共享冲突、最终 verify PASS
        string concDir = FreshDir("conc");
        try
        {
            var seed = new HostAuditLog(concDir);
            seed.Write("session_open", e => e.SessionId = "seed");
            var logA = new HostAuditLog(concDir);
            var logB = new HostAuditLog(concDir);
            int verifyFailures = 0;
            Task writerA = Task.Run(() => { for (int i = 0; i < 25; i++) logA.Write("exec_requested", e => e.JobId = "A" + i); });
            Task writerB = Task.Run(() => { for (int i = 0; i < 25; i++) logB.Write("exec_requested", e => e.JobId = "B" + i); });
            Task verifier = Task.Run(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    AuditVerificationResult r = AuditChain.VerifyDirectory(concDir, "agent-host-*.jsonl", "host");
                    if (!r.Ok)
                    {
                        Interlocked.Increment(ref verifyFailures);
                    }
                    Thread.Sleep(10);
                }
            });
            await Task.WhenAll(writerA, writerB, verifier).ConfigureAwait(false);
            AuditVerificationResult final = AuditChain.VerifyDirectory(concDir, "agent-host-*.jsonl", "host");
            check("r3-p1-04-concurrent-write-verify",
                logA.WriteFailures == 0 && logB.WriteFailures == 0 && verifyFailures == 0 && final.Ok && final.EntriesChecked == 51,
                $"writeFailures={logA.WriteFailures}/{logB.WriteFailures} verifyFails={verifyFailures} final={final.Ok}/{final.EntriesChecked}/{final.Error}");
        }
        finally
        {
            try { Directory.Delete(concDir, true); } catch { }
        }
    }

    private static async Task TestConsoleStaleInputRaceAsync(Action<string, bool, string?> check)
    {
        // P1-03：A 取消后旧 ReadLine 返回的 y 不得批准已入队的 B
        var reader = new ScriptedLineReader();
        var prompt = new ConsoleHostConfirmPrompt(reader, new StringWriter());
        HostConfirmRequest req = new("cf_r3", "job_r3", "ses_r3", "powershell", "Write-Output ok", null, null, null, null,
            "normal", "powershell: Write-Output ok", "111111111", DateTimeOffset.UtcNow.AddSeconds(60));
        using var ctsA = new CancellationTokenSource();
        Task<HostConfirmDecision> taskA = prompt.RequestConfirmationAsync(req, ctsA.Token);
        await Task.Delay(150).ConfigureAwait(false);
        ctsA.Cancel();
        HostConfirmDecision a = await taskA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // A 取消后立即启动 B（B 入队并开始读取前）→ 旧 A 的 ReadLine 返回 y
        Task<HostConfirmDecision> taskB = prompt.RequestConfirmationAsync(req, CancellationToken.None);
        await Task.Delay(120).ConfigureAwait(false);
        reader.CompleteRead(0, "y");
        await Task.Delay(200).ConfigureAwait(false);
        bool bStillWaiting = !taskB.IsCompleted;
        reader.CompleteRead(1, "n");
        HostConfirmDecision b = await taskB.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check("r3-p1-03-stale-line-cannot-approve-next-waiter",
            a == HostConfirmDecision.TimedOut && bStillWaiting && b == HostConfirmDecision.Rejected,
            $"A={a} bStillWaiting={bStillWaiting} B={b} reads={reader.ReadCount}");

        // 并发确认串行化：两个不同风险提示依次显示，不串线
        var reader2 = new ScriptedLineReader();
        var prompt2 = new ConsoleHostConfirmPrompt(reader2, new StringWriter());
        HostConfirmRequest req2 = req with { Command = "Write-Output second", RiskLevel = "normal" };
        Task<HostConfirmDecision> t1 = prompt2.RequestConfirmationAsync(req, CancellationToken.None);
        Task<HostConfirmDecision> t2 = prompt2.RequestConfirmationAsync(req2, CancellationToken.None);
        await Task.Delay(200).ConfigureAwait(false);
        reader2.CompleteRead(0, "y");
        HostConfirmDecision d1 = await t1.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        int readsAfterFirst = reader2.ReadCount;
        reader2.CompleteRead(1, "n");
        HostConfirmDecision d2 = await t2.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        check("r3-p1-03-concurrent-confirm-serialized",
            d1 == HostConfirmDecision.Allowed && d2 == HostConfirmDecision.Rejected && readsAfterFirst == 2 && reader2.ReadCount == 2,
            $"d1={d1} d2={d2} reads={readsAfterFirst}/{reader2.ReadCount}");
        await Task.CompletedTask;
    }

    private static Task TestJobSnapshotConcurrencyAsync(Action<string, bool, string?> check)
    {
        var store = new JobStore();
        JobRecord job = store.Create("ses_snap", "222222222", new JobSubmission { Command = "echo snap" });
        Exception? error = null;
        Task writer = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    store.AppendOutput(job.JobId, new ExecOutput { Stream = "stdout", Encoding = "utf-8", Data = "chunk-" + i + "\n" }, 1024 * 1024);
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        int maxLen = 0;
        bool enumerationsOk = true;
        for (int round = 0; round < 50; round++)
        {
            try
            {
                IReadOnlyList<JobRecord> clones = store.SnapshotAllClones();
                foreach (JobRecord c in clones)
                {
                    int count = 0;
                    foreach (JobOutputChunk chunk in c.Chunks)
                    {
                        count++;
                        _ = chunk.Data.Length;
                    }
                    if (c.Chunks.Count != count)
                    {
                        enumerationsOk = false;
                    }
                    maxLen = Math.Max(maxLen, count);
                }
            }
            catch
            {
                enumerationsOk = false;
            }
            Thread.Sleep(1);
        }
        writer.Wait(5000);
        check("r3-p1-09-job-snapshot-clones-thread-safe", error is null && enumerationsOk && maxLen <= 200,
            $"error={error?.Message} ok={enumerationsOk} maxLen={maxLen}");
        return Task.CompletedTask;
    }

    private static Task TestAuditReaderLatestAndExportAsync(Action<string, bool, string?> check)
    {
        string dir = FreshDir("reader");
        try
        {
            string file = Path.Combine(dir, "agent-controller-202612.jsonl");
            var sb = new StringBuilder();
            for (int i = 1; i <= 120; i++)
            {
                sb.Append("{\"ts\":\"2026-12-26T12:").Append((i / 60).ToString("00")).Append(':').Append((i % 60).ToString("00"))
                    .Append(".000Z\",\"event\":\"api_request\",\"seq\":").Append(i).Append("}\n");
            }
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            string exportFile = Path.Combine(dir, "agent-controller-export-20261226-000000-aaa.jsonl");
            File.WriteAllText(exportFile,
                "{\"ts\":\"2026-12-26T23:59:59.000Z\",\"event\":\"api_request\",\"seq\":9999}\n", new UTF8Encoding(false));
            IReadOnlyList<AuditLogRow> rows = AuditLogReader.ReadDirectory(dir, "agent-controller-*.jsonl", 50);
            bool latestOk = rows.Count == 50 && rows[0].Timestamp.StartsWith("2026-12-26T12:02:00", StringComparison.Ordinal) &&
                            rows.All(r => r.Timestamp != "2026-12-26T23:59:59.000Z");
            check("r3-p1-05-reader-latest-and-excludes-export", latestOk,
                $"count={rows.Count} newest={rows.FirstOrDefault()?.Timestamp} exportedIncluded={rows.Any(r => r.Timestamp.EndsWith("23:59:59.000Z"))}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        return Task.CompletedTask;
    }

    private static async Task TestAdminPerCommandAndRevokeAsync(Action<string, bool, string?> check)
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions
        {
            AdminAllowed = true,
            AllowAdminRequest = true,
            ElevatedOverride = true,
            ConfirmTimeoutMs = 4000,
        });
        env.ConfirmPrompt.OnAdmin = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        var (_, open) = await env.RequestAsync(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 }).ConfigureAwait(false);
        string sid = open.GetProperty("sessionId").GetString() ?? "";
        await using var ws = await TestWsClient.ConnectAsync(env.Server.Port, env.Token).ConfigureAwait(false);
        await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/admin-request", new { reason = "r3-admin" }).ConfigureAwait(false);
        await Task.Delay(500).ConfigureAwait(false);
        // 管理员会话中执行普通命令 → 不得以管理员模式执行
        var (_, execResp) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/exec", new { command = "echo normal-in-admin-session", timeoutMs = 5000 }).ConfigureAwait(false);
        string normalJobId = execResp.TryGetProperty("jobId", out var nj) ? nj.GetString() ?? "" : "";
        for (int i = 0; i < 60; i++)
        {
            var (_, jb) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{normalJobId}").ConfigureAwait(false);
            if (jb.TryGetProperty("job", out var je) && je.GetProperty("state").GetString() is "exited" or "failed" or "denied")
            {
                break;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        await Task.Delay(400).ConfigureAwait(false);
        string hostAudit = ReadAuditFiles(env.HostAudit.DirectoryPath);
        bool normalNotAdmin = hostAudit.Contains("\"adminMode\":false") && hostAudit.Contains("\"riskLevel\":\"normal\"");
        bool adminEnabled = hostAudit.Contains("\"event\":\"admin_mode_result\"") && hostAudit.Contains("\"state\":\"enabled\"");

        // 关闭 AdminAllowed → 立即撤销会话管理员模式并审计；管理员命令被拒 ADMIN_REQUIRED
        env.HostSettings.AdminAllowed = false;
        await Task.Delay(500).ConfigureAwait(false);
        string hostAudit2 = ReadAuditFiles(env.HostAudit.DirectoryPath);
        bool revokedAudit = hostAudit2.Contains("\"event\":\"admin_mode_result\"") &&
                            hostAudit2.Contains("\"state\":\"disabled\"") && hostAudit2.Contains("\"reason\":\"policy_changed\"");
        var (_, adminExec) = await env.RequestAsync(HttpMethod.Post, $"/v1/sessions/{sid}/exec",
            new { command = "Set-Service -Name x -StartupType Disabled", shell = "powershell", timeoutMs = 5000 }).ConfigureAwait(false);
        string adminJobId = adminExec.TryGetProperty("jobId", out var aj) ? aj.GetString() ?? "" : "";
        bool adminDenied = false;
        for (int i = 0; i < 40; i++)
        {
            var (_, jb) = await env.RequestAsync(HttpMethod.Get, $"/v1/jobs/{adminJobId}").ConfigureAwait(false);
            if (jb.TryGetProperty("job", out var je) && je.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.Object &&
                er.TryGetProperty("code", out var code) && code.GetString() == "ADMIN_REQUIRED")
            {
                adminDenied = true;
                break;
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
        check("r3-p0-03-normal-command-not-admin-and-admin-off-revokes",
            adminEnabled && normalNotAdmin && revokedAudit && adminDenied,
            $"enabled={adminEnabled} normalNotAdmin={normalNotAdmin} revoked={revokedAudit} adminDenied={adminDenied}");
    }

    private static async Task TestAgentOnlyLifetimeAsync(Action<string, bool, string?> check)
    {
        await using var serverLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientLink = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)serverLink.LocalEndPoint!);
        Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(serverLink);
        await using var guest = await ArqConnection.ConnectAsync(clientLink).ConfigureAwait(false);
        await using var host = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var handler = new DelayedChannel4Handler(1200);
        var options = new HostSessionOptions
        {
            HostDeviceId = "222222222",
            Capture = new DummyCapture(),
            Encoder = new DummyEncoder(),
            Channel4Handler = handler,
            Channel4Context = new HostChannel4Context("ses_agent_only", "111111111", "fp", true, true, "direct", "same_owner"),
            StartVideoTimeout = TimeSpan.FromMilliseconds(200),
        };
        await using var runner = new HostSessionRunner(host, options);
        using var cts = new CancellationTokenSource();
        Task<HostSessionRunResult> runTask = Task.Run(() => runner.RunAsync(cts.Token));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // 视频 start_video 超时 200ms 后，信道 4 必须仍存活到 1200ms 正常完成
        await Task.Delay(600).ConfigureAwait(false);
        bool aliveAfterTimeout = handler.CompletedNormally == false && handler.Cancelled == false && !runTask.IsCompleted;
        HostSessionRunResult result = await runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        check("r3-p0-02-agent-only-survives-video-timeout",
            aliveAfterTimeout && handler.CompletedNormally && !handler.Cancelled && result.Video.FramesEncoded == 0,
            $"alive={aliveAfterTimeout} completed={handler.CompletedNormally} cancelled={handler.Cancelled} frames={result.Video.FramesEncoded}");
        cts.Cancel();
    }

    private static async Task TestHarnessScopeAsync(Action<string, bool, string?> check)
    {
        await using TestEnv env = await TestEnv.StartAsync(new TestEnvOptions { AllowAdminRequest = true }).ConfigureAwait(false);
        env.ConfirmPrompt.OnCommand = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        env.ConfirmPrompt.OnAdmin = (_, _) => Task.FromResult(HostConfirmDecision.Allowed);
        var resolver = new FixedResolver();
        var store = new AgentHarnessAuthStore(Path.Combine(env.TempDir, "harness-auth.json"));
        var gate = new AgentHarnessGate(store, 0, resolver, env.AuditSink);
        await env.Server.DisposeAsync().ConfigureAwait(false);
        lock (env.Settings.AllowedDeviceIds)
        {
            if (!env.Settings.AllowedDeviceIds.Contains("333333333"))
            {
                env.Settings.AllowedDeviceIds.Add("333333333");
            }
        }
        env.Settings.ListenPort = 0;
        await using var server = new AgentApiServer(env.Settings, env.TokenStore, env.Directory, env.Pool, env.Jobs, env.AuditSink, harnessGate: gate);
        server.Start(port => gate.ServerPort = port);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", env.Token);
        async Task<(int Status, JsonElement Body)> Send(HttpMethod method, string path, object? body = null)
        {
            using var req = new HttpRequestMessage(method, path.TrimStart('/'));
            if (body is not null)
            {
                req.Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), Encoding.UTF8, "application/json");
            }
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            JsonElement el = text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default;
            return ((int)resp.StatusCode, el);
        }
        string tokenFp = HarnessFingerprint.TokenFingerprint(env.Token);
        string fp = HarnessFingerprint.Compute(resolver.Info, tokenFp);
        var approvalReq = new HarnessApprovalRequest(fp, tokenFp, resolver.Info, DateTimeOffset.UtcNow, "/v1/health");
        HarnessAuthorization? initial = gate.Approve(approvalReq, ["222222222", "333333333"]);
        var (sAStatus, sABody) = await Send(HttpMethod.Post, "/v1/sessions", new { deviceId = "222222222", waitMs = 10000 }).ConfigureAwait(false);
        var (sBStatus, sBBody) = await Send(HttpMethod.Post, "/v1/sessions", new { deviceId = "333333333", waitMs = 10000 }).ConfigureAwait(false);
        string sidA = sABody.TryGetProperty("sessionId", out var sa) ? sa.GetString() ?? "" : "";
        string sidB = sBBody.TryGetProperty("sessionId", out var sb) ? sb.GetString() ?? "" : "";
        // 在 B 上执行一个作业
        string jobB = "";
        if (sBStatus is 200 or 201)
        {
            var (_, execB) = await Send(HttpMethod.Post, $"/v1/sessions/{sidB}/exec", new { command = "echo scope-secret-B", timeoutMs = 5000 }).ConfigureAwait(false);
            jobB = execB.TryGetProperty("jobId", out var jb) ? jb.GetString() ?? "" : "";
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
                if (env.Jobs.TrySnapshot(jobB, out JobSnapshot? snap) && snap is not null && Channel4JobStates.IsTerminal(snap.State))
                {
                    break;
                }
            }
        }
        // 收窄 Harness 授权范围到仅 222（同指纹替换）
        HarnessAuthorization? narrowed = gate.Approve(approvalReq, ["222222222"]);
        var (_, sessList) = await Send(HttpMethod.Get, "/v1/sessions").ConfigureAwait(false);
        bool sessionsFiltered = sessList.TryGetProperty("sessions", out var se) && se.ValueKind == JsonValueKind.Array &&
                                se.EnumerateArray().All(x => x.GetProperty("deviceId").GetString() == "222222222");
        var (getBStatus, getBBody) = await Send(HttpMethod.Get, $"/v1/sessions/{sidB}").ConfigureAwait(false);
        var (delBStatus, _) = await Send(HttpMethod.Delete, $"/v1/sessions/{sidB}").ConfigureAwait(false);
        var (jobGetStatus, _) = await Send(HttpMethod.Get, $"/v1/jobs/{jobB}").ConfigureAwait(false);
        var (jobOutStatus, _) = await Send(HttpMethod.Get, $"/v1/jobs/{jobB}/output?afterSeq=0").ConfigureAwait(false);
        var (jobCancelStatus, _) = await Send(HttpMethod.Post, $"/v1/jobs/{jobB}/cancel", new { reason = "x" }).ConfigureAwait(false);
        var (auditBStatus, _) = await Send(HttpMethod.Get, "/v1/audit?deviceId=333333333").ConfigureAwait(false);
        var (auditAllStatus, auditAllBody) = await Send(HttpMethod.Get, "/v1/audit?limit=200").ConfigureAwait(false);
        bool auditNoB = auditAllBody.TryGetProperty("items", out var ai) && ai.ValueKind == JsonValueKind.Array &&
                        ai.EnumerateArray().All(x => !x.TryGetProperty("deviceId", out var d) || d.ValueKind != JsonValueKind.String || d.GetString() != "333333333");
        var (settingsGetStatus, settingsGetBody) = await Send(HttpMethod.Get, "/v1/settings").ConfigureAwait(false);
        bool settingsFiltered = settingsGetBody.TryGetProperty("settings", out var st) && st.TryGetProperty("allowedDeviceIds", out var ad) &&
                                ad.EnumerateArray().Select(x => x.GetString()).SequenceEqual(["222222222"]);
        var (patchStatus, patchBody) = await Send(HttpMethod.Patch, "/v1/settings", new { allowedDeviceIds = new[] { "222222222", "333333333" } }).ConfigureAwait(false);
        var (devicesStatus, devicesBody) = await Send(HttpMethod.Get, "/v1/devices").ConfigureAwait(false);
        bool devicesFiltered = devicesBody.TryGetProperty("devices", out var de) && de.EnumerateArray().All(x => x.GetProperty("deviceId").GetString() != "333333333");
        var (policyBStatus, _) = await Send(HttpMethod.Get, "/v1/devices/333333333/policy").ConfigureAwait(false);
        // WS 事件按设备过滤：B 事件不推送，A 事件推送
        await using var ws = await TestWsClient.ConnectAsync(server.Port, env.Token).ConfigureAwait(false);
        server.Publish("job.output", sidB, jobB, new { deviceId = "333333333", data = "B-secret" });
        server.Publish("job.output", sidA, null, new { deviceId = "222222222", data = "A-ok" });
        await Task.Delay(300).ConfigureAwait(false);
        bool wsHasA = ws.Events.Any(e => e.TryGetProperty("event", out var ev) && ev.GetString() == "job.output" &&
                                          e.TryGetProperty("sessionId", out var sev) && sev.GetString() == sidA);
        bool wsHasB = ws.Events.Any(e => e.TryGetProperty("event", out var ev) && ev.GetString() == "job.output" &&
                                          e.TryGetProperty("sessionId", out var sev) && sev.GetString() == sidB);
        var (subStatus, _) = await Send(HttpMethod.Post, "/v1/sessions", new { deviceId = "333333333", waitMs = 0 }).ConfigureAwait(false);

        bool scopeOk = initial is not null && narrowed is not null && sAStatus is 200 or 201 && sBStatus is 200 or 201 &&
                       !string.IsNullOrEmpty(sidB) && !string.IsNullOrEmpty(jobB);
        check("r3-p0-01-harness-scope-all-paths",
            scopeOk && sessionsFiltered && getBStatus == 403 && getBBody.TryGetProperty("code", out var c1) && c1.GetString() == "DEVICE_NOT_ALLOWED" &&
            delBStatus == 403 && jobGetStatus == 403 && jobOutStatus == 403 && jobCancelStatus == 403 &&
            auditBStatus == 403 && auditAllStatus == 200 && auditNoB &&
            settingsGetStatus == 200 && settingsFiltered && patchStatus == 403 &&
            patchBody.TryGetProperty("code", out var c2) && c2.GetString() == "HARNESS_SETTINGS_READONLY" &&
            devicesStatus == 200 && devicesFiltered && policyBStatus == 403 && subStatus == 403 &&
            wsHasA && !wsHasB,
            $"scope={scopeOk} sessions={sessionsFiltered} getB={getBStatus} delB={delBStatus} job={jobGetStatus}/{jobOutStatus}/{jobCancelStatus} audit={auditBStatus}/{auditNoB} settings={settingsFiltered}/patch={patchStatus} devices={devicesFiltered} policyB={policyBStatus} postB={subStatus} wsA={wsHasA} wsB={wsHasB}");
    }

    private static async Task TestGateCooldownUnknownExpiryAsync(Action<string, bool, string?> check)
    {
        string dir = FreshDir("gate");
        try
        {
            var audit = new ControllerAuditSink(Path.Combine(dir, "audit"));
            var store = new AgentHarnessAuthStore(Path.Combine(dir, "harness-auth.json"));
            var resolver = new FixedResolver();
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero));
            string token1 = new string('a', 64);
            string currentToken = token1;
            var gate = new AgentHarnessGate(store, 47821, resolver, audit, time, () => currentToken);
            int approvals = 0;
            HarnessApprovalRequest? lastReq = null;
            gate.ApprovalRequired += r => { lock (store) { approvals++; lastReq = r; } };
            // 首次请求 403 + 异步派发审批
            HarnessGateResult r1 = gate.Authenticate("127.0.0.1", 50001, token1, "/v1/health");
            for (int i = 0; i < 30 && lastReq is null; i++) await Task.Delay(20).ConfigureAwait(false);
            HarnessApprovalRequest req1 = lastReq!;
            // 拒绝后冷却内不重复弹窗，冷却后可重新触发
            gate.Deny(req1, "user_rejected");
            HarnessGateResult r2 = gate.Authenticate("127.0.0.1", 50002, token1, "/v1/health");
            int countAfterDeny = approvals;
            time.Advance(TimeSpan.FromSeconds(GateDeniedCooldown() + 1));
            HarnessGateResult r3 = gate.Authenticate("127.0.0.1", 50003, token1, "/v1/health");
            for (int i = 0; i < 30 && approvals <= countAfterDeny; i++) await Task.Delay(20).ConfigureAwait(false);
            bool reprompted = approvals > countAfterDeny;
            // 旧请求在 Token 轮换后批准必须被拒
            currentToken = new string('b', 64);
            HarnessApprovalRequest stale = req1 with { TokenFingerprint = HarnessFingerprint.TokenFingerprint(token1) };
            HarnessAuthorization? expired = gate.Approve(stale, ["222222222"]);
            string auditText = string.Join("\n", Directory.EnumerateFiles(Path.Combine(dir, "audit"), "*.jsonl").Select(File.ReadAllText));
            bool expiredAudited = auditText.Contains("\"event\":\"approval_expired\"");
            // Unknown 进程直接拒绝、不共享授权
            resolver.Info = HarnessProcessInfo.Unknown;
            HarnessGateResult u1 = gate.Authenticate("127.0.0.1", 50004, token1, "/v1/health");
            HarnessGateResult u2 = gate.Authenticate("127.0.0.1", 50005, token1, "/v1/health");
            bool unknownDenied = u1.Code == "HARNESS_PROCESS_UNRESOLVED" && u2.Code == "HARNESS_PROCESS_UNRESOLVED" && store.List().Count == 0;
            check("r3-p1-06-07-gate-cooldown-reprompt-token-expiry-unknown",
                !r1.Authorized && r2.Code == "HARNESS_APPROVAL_REQUIRED" && !r3.Authorized && reprompted &&
                expired is null && expiredAudited && unknownDenied,
                $"r1={r1.Authorized}/{r1.Code} r2={r2.Code} r3={r3.Code} reprompt={reprompted} expiredNull={expired is null} expiredAudit={expiredAudited} unknown={unknownDenied}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static double GateDeniedCooldown() => (double)AgentHarnessGate.DeniedCooldownSeconds;

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static async Task TestSharedStoreAndAuditDirAsync(Action<string, bool, string?> check)
    {
        string dir = FreshDir("shared");
        try
        {
            // P1-01：runner 与 UI 共享同一个 AgentHarnessAuthStore，审批/撤销/轮换后列表即时同步
            string authPath = Path.Combine(dir, "harness-auth.json");
            var shared = new AgentHarnessAuthStore(authPath);
            int changed = 0;
            shared.Changed += () => Interlocked.Increment(ref changed);
            var resolver = new FixedResolver();
            var settings = new AgentSettings
            {
                ListenHost = "127.0.0.1",
                ListenPort = 0,
                AllowedDeviceIds = ["222222222"],
                CurrentDeviceId = "111111111",
                AuditDirectory = Path.Combine(dir, "controller-audit"),
            };
            var runner = new AgentControllerRunner(new AgentControllerRunnerOptions
            {
                Settings = settings,
                DeviceId = "111111111",
                DeviceSecret = "secret",
                AccountToken = "acct",
                Identity = DeviceIdentity.Create(),
                TokenProtector = new PassThroughProtector(),
                TokenPath = Path.Combine(dir, "agent", "api-token.dat"),
                HarnessAuthStore = shared,
                HarnessResolver = resolver,
                SkipIdentityRegistration = true,
            });
            await using var runnerDisposable = runner;
            await runner.StartAsync().ConfigureAwait(false);
            bool sameStore = ReferenceEquals(runner.HarnessGate?.Store, shared);
            string tokenFp = HarnessFingerprint.TokenFingerprint(runner.Token);
            string fp = HarnessFingerprint.Compute(resolver.Info, tokenFp);
            var approvalRequest = new HarnessApprovalRequest(fp, tokenFp, resolver.Info, DateTimeOffset.UtcNow, "/v1/health");
            int approvals = 0;
            runner.HarnessGate!.ApprovalRequired += _ => Interlocked.Increment(ref approvals);
            HarnessAuthorization? granted = runner.HarnessGate.Approve(approvalRequest, ["222222222"]);
            bool visibleAfterApprove = granted is not null && shared.List().Any(a => a.Id == granted.Id);
            bool revoked = granted is not null && shared.Revoke(granted.Id);
            HarnessGateResult afterRevoke = runner.HarnessGate.Authenticate("127.0.0.1", 55000, runner.Token, "/v1/health");
            for (int i = 0; i < 40 && Volatile.Read(ref approvals) == 0; i++)
            {
                await Task.Delay(20).ConfigureAwait(false);
            }
            bool reprompted = Volatile.Read(ref approvals) > 0 && !afterRevoke.Authorized && afterRevoke.Code == "HARNESS_APPROVAL_REQUIRED";
            runner.RotateToken();
            bool clearedOnRotate = shared.List().Count == 0;
            bool changedFired = Volatile.Read(ref changed) >= 3;
            check("r3-p1-01-shared-harness-store-sync",
                sameStore && visibleAfterApprove && revoked && reprompted && clearedOnRotate && changedFired,
                $"same={sameStore} visible={visibleAfterApprove} revoked={revoked} reprompt={reprompted} cleared={clearedOnRotate} changed={changed}");

            // P1-10：审计目录私有权限（Unix 700）；写入与链校验正常
            string hostAuditDir = Path.Combine(dir, "host-audit");
            var hostAudit = new HostAuditLog(hostAuditDir);
            hostAudit.Write("session_open", e =>
            {
                e.SessionId = "ses_perm";
                e.PeerDeviceId = "111111111";
            });
            bool dirModeOk = true;
            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(hostAuditDir);
                dirModeOk = mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            AuditVerificationResult verified = AuditChain.VerifyDirectory(hostAuditDir, "agent-host-*.jsonl", "host");
            check("r3-p1-10-audit-dir-private-and-verify",
                dirModeOk && hostAudit.DirectoryFallbackReason is null && verified.Ok,
                $"mode={dirModeOk} fallback={hostAudit.DirectoryFallbackReason} verify={verified.Ok}/{verified.Error}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestRedactionWhitelist(Action<string, bool, string?> check)
    {
        object? redacted = SensitiveDataRedactor.RedactObject(new Dictionary<string, object?>
        {
            ["tokenFingerprint"] = "abcd1234ef567890",
            ["harnessFingerprint"] = "ffff0000",
            ["usedRestrictedToken"] = true,
            ["token"] = "secret-token-value",
            ["password"] = "pw",
        });
        string json = JsonSerializer.Serialize(redacted);
        bool ok = json.Contains("\"tokenFingerprint\":\"abcd1234ef567890\"") &&
                  json.Contains("\"harnessFingerprint\":\"ffff0000\"") &&
                  json.Contains("\"usedRestrictedToken\":true") &&
                  !json.Contains("secret-token-value") && !json.Contains("\"pw\"");
        check("r3-p1-11-tokenFingerprint-not-masked", ok, json);
    }

    private static string ReadAuditFiles(string directory)
    {
        if (!Directory.Exists(directory)) return string.Empty;
        return string.Join("\n", Directory.EnumerateFiles(directory, "*.jsonl").Select(File.ReadAllText));
    }
}
