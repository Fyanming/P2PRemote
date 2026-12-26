using System.Text;
using P2PRemote.Session;
using P2PRemote.Host;
using P2PRemote.Session.Security;

internal static class Program
{
    private static int _pass, _fail;
    private static void Check(string name, bool ok, string detail)
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name} :: {detail}");
    }

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        VideoPolicyTests();
        AdaptiveTests();
        FirstFrameTests();
        AuditChainTests();
        Console.WriteLine($"INDEP_R4_RESULT pass={_pass} fail={_fail}");
        return _fail == 0 ? 0 : 1;
    }

    private static void VideoPolicyTests()
    {
        var relay4K = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Check("blk03-relay-4k-low-bw-initial-1280x720@15",
            relay4K.IsRelay && relay4K.Adaptive && relay4K.TargetWidth == 1280 && relay4K.TargetHeight == 720 && relay4K.TargetFps == 15 &&
            relay4K.InitialBitrateKbps == 100 && relay4K.MinBitrateKbps == 64 && relay4K.MaxBitrateKbps == 800 &&
            relay4K.MaxWidth == 2560 && relay4K.MaxHeight == 1600 && relay4K.MaxFps == 60 && relay4K.Degraded &&
            relay4K.Notice != null && relay4K.Notice.Contains("中继低带宽档") && relay4K.Notice.Contains("100 kbps") &&
            relay4K.Notice.Contains("64-800") && relay4K.Notice.Contains("5fps") && relay4K.Notice.Contains("25%"),
            $"target={relay4K.TargetWidth}x{relay4K.TargetHeight}@{relay4K.TargetFps} bitrate={relay4K.InitialBitrateKbps}/{relay4K.MinBitrateKbps}-{relay4K.MaxBitrateKbps} max={relay4K.MaxWidth}x{relay4K.MaxHeight}@{relay4K.MaxFps} degraded={relay4K.Degraded} notice={relay4K.Notice}");

        var relay25K = VideoStreamPolicy.Resolve("relay", 2560, 1600, 60, 2560, 1600, 60);
        Check("blk03-relay-2560x1600-low-bw-initial-1152x720@15",
            relay25K.TargetWidth == 1152 && relay25K.TargetHeight == 720 && relay25K.TargetFps == 15 && relay25K.Degraded &&
            relay25K.InitialBitrateKbps == 100,
            $"target={relay25K.TargetWidth}x{relay25K.TargetHeight}@{relay25K.TargetFps} bitrate={relay25K.InitialBitrateKbps}");

        var relay720p = VideoStreamPolicy.Resolve("relay", 1280, 720, 60, 1280, 720, 60);
        Check("blk03-relay-720p60-initial-capped-15fps",
            relay720p.TargetWidth == 1280 && relay720p.TargetHeight == 720 && relay720p.TargetFps == 15 && relay720p.Degraded,
            $"target={relay720p.TargetWidth}x{relay720p.TargetHeight}@{relay720p.TargetFps} degraded={relay720p.Degraded}");

        var relaySmall = VideoStreamPolicy.Resolve("relay", 640, 360, 10, 640, 360, 10);
        Check("blk03-relay-small-keeps-request-640x360@10",
            relaySmall.TargetWidth == 640 && relaySmall.TargetHeight == 360 && relaySmall.TargetFps == 10 && relaySmall.Degraded,
            $"target={relaySmall.TargetWidth}x{relaySmall.TargetHeight}@{relaySmall.TargetFps}");

        var unknown4K = VideoStreamPolicy.Resolve("unknown", 3840, 2160, 60);
        Check("blk03-unknown-failclosed-low-bw-relay",
            unknown4K.IsRelay && unknown4K.TargetWidth == 1280 && unknown4K.TargetHeight == 720 && unknown4K.TargetFps == 15 &&
            unknown4K.InitialBitrateKbps == 100 && unknown4K.MinBitrateKbps == 64 && unknown4K.Degraded &&
            (unknown4K.Notice ?? "").Contains("fail-closed"),
            $"target={unknown4K.TargetWidth}x{unknown4K.TargetHeight}@{unknown4K.TargetFps} bitrate={unknown4K.InitialBitrateKbps}/{unknown4K.MinBitrateKbps} degraded={unknown4K.Degraded}");

        var direct4K = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Check("blk03-direct-4k60-not-degraded",
            !direct4K.IsRelay && !direct4K.Degraded && direct4K.TargetWidth == 3840 && direct4K.TargetHeight == 2160 && direct4K.TargetFps == 60 &&
            direct4K.InitialBitrateKbps == 20_000 && !direct4K.Adaptive && string.IsNullOrEmpty(direct4K.Notice),
            $"target={direct4K.TargetWidth}x{direct4K.TargetHeight}@{direct4K.TargetFps} bitrate={direct4K.InitialBitrateKbps} degraded={direct4K.Degraded}");

        var directReq = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        var relayReq = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        Check("blk03-requested-resolution",
            directReq.TargetWidth == 1920 && directReq.TargetHeight == 1080 && relayReq.TargetWidth == 1280 && relayReq.TargetHeight == 720 && relayReq.TargetFps == 15,
            $"direct={directReq.TargetWidth}x{directReq.TargetHeight} relay={relayReq.TargetWidth}x{relayReq.TargetHeight}@{relayReq.TargetFps}");

        // 缩放到 25% → 320×180@5；最低档提示
        var scaled = relay4K.WithAdaptive(64, 5, "low bandwidth floor", 25);
        Check("blk03-scale-25pct-min-320x180@5",
            scaled.TargetWidth == 320 && scaled.TargetHeight == 180 && scaled.TargetFps == 5 && scaled.CurrentBitrateKbps == 64 && scaled.Degraded &&
            scaled.Notice != null && scaled.Notice.Contains("320×180@5") && scaled.Notice.Contains("缩放 25%") && scaled.Notice.Contains("64 kbps") && scaled.Notice.Contains("最低 25%/5fps"),
            $"target={scaled.TargetWidth}x{scaled.TargetHeight}@{scaled.TargetFps} bitrate={scaled.CurrentBitrateKbps} notice={scaled.Notice}");

        var scaledClamp = relay4K.WithAdaptive(10, 1, "clamp", 5);
        Check("blk03-clamp-min-bitrate-fps-scale", scaledClamp.CurrentBitrateKbps == 64 && scaledClamp.TargetFps == 1 && scaledClamp.TargetWidth == 320 && scaledClamp.TargetHeight == 180,
            $"bitrate={scaledClamp.CurrentBitrateKbps} fps={scaledClamp.TargetFps} size={scaledClamp.TargetWidth}x{scaledClamp.TargetHeight}");
    }

    private static void AdaptiveTests()
    {
        var a = new RelayAdaptiveBitrateController();
        Check("blk03-adaptive-initial-100/15", a.CurrentBitrateKbps == 100 && a.CurrentFps == 15 && a.CurrentScalePercent == 100, $"{a.CurrentBitrateKbps}kbps/{a.CurrentFps}fps/{a.CurrentScalePercent}%");
        DateTimeOffset t = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        AdaptiveSample Cong(DateTimeOffset ts) => new(ts, 1.0, 40, 0.12, 600, 400, 800, 20, 20, 10);
        AdaptiveSample Healthy(DateTimeOffset ts) => new(ts, 1.0, 60, 0.002, 80, 20, 60, 1, 64, 10);
        var steps = new List<string>();
        var d1 = a.Evaluate(Cong(t)); steps.Add($"{d1.BitrateKbps}/{d1.Fps}/{d1.ScalePercent}");
        var d2 = a.Evaluate(Cong(t.AddSeconds(2))); steps.Add($"{d2.BitrateKbps}/{d2.Fps}/{d2.ScalePercent}");
        var d3 = a.Evaluate(Cong(t.AddSeconds(4))); steps.Add($"{d3.BitrateKbps}/{d3.Fps}/{d3.ScalePercent}");
        var d4 = a.Evaluate(Cong(t.AddSeconds(6))); steps.Add($"{d4.BitrateKbps}/{d4.Fps}/{d4.ScalePercent}");
        var d5 = a.Evaluate(Cong(t.AddSeconds(8))); steps.Add($"{d5.BitrateKbps}/{d5.Fps}/{d5.ScalePercent}");
        var d6 = a.Evaluate(Cong(t.AddSeconds(10))); steps.Add($"{d6.BitrateKbps}/{d6.Fps}/{d6.ScalePercent}");
        var d7 = a.Evaluate(Cong(t.AddSeconds(12))); steps.Add($"{d7.BitrateKbps}/{d7.Fps}/{d7.ScalePercent}");
        var d8 = a.Evaluate(Cong(t.AddSeconds(14))); steps.Add($"{d8.BitrateKbps}/{d8.Fps}/{d8.ScalePercent}");
        bool ladder = d1.BitrateKbps == 70 && d2.BitrateKbps == 64 && d3.Fps == 10 && d4.Fps == 5 && d5.ScalePercent == 75 && d6.ScalePercent == 50 && d7.ScalePercent == 25 && !d8.Changed &&
                      d1.Changed && d2.Changed && d3.Changed && d4.Changed && d5.Changed && d6.Changed && d7.Changed;
        Check("blk03-adaptive-degrade-100-70-64-then-fps10-5-then-scale-75-50-25", ladder, string.Join(" -> ", steps));

        // 60→30→15→10→5 帧率阶梯
        var b = new RelayAdaptiveBitrateController(64, 60);
        var fpsSeq = new List<int>();
        for (int i = 0; i < 5; i++)
        {
            var d = b.Evaluate(Cong(t.AddSeconds(2 * i)));
            fpsSeq.Add(d.Fps);
        }
        Check("blk03-fps-ladder-60-30-15-10-5", string.Join(",", fpsSeq) == "30,15,10,5,5", string.Join(",", fpsSeq));

        // 健康上探 +50 至 800
        var c = new RelayAdaptiveBitrateController();
        DateTimeOffset th = t.AddSeconds(2);
        int changes = 0;
        for (int i = 0; i < 120; i++)
        {
            var dh = c.Evaluate(Healthy(th.AddSeconds(i)));
            if (dh.Changed) changes++;
        }
        Check("blk03-adaptive-healthy-probe-up-50-to-800", c.CurrentBitrateKbps == 800 && changes >= 10, $"final={c.CurrentBitrateKbps}kbps changes={changes}");
    }

    private static void FirstFrameTests()
    {
        var opt = FirstFrameWaitOptions.Default;
        Check("blk03-firstframe-options-8s-slow-30s-timeout", opt.SlowThreshold == TimeSpan.FromSeconds(8) && opt.TimeoutThreshold == TimeSpan.FromSeconds(30),
            $"slow={opt.SlowThreshold.TotalSeconds}s timeout={opt.TimeoutThreshold.TotalSeconds}s");

        var sm = new FirstFrameWaitStateMachine();
        sm.Start(TimeSpan.Zero);
        sm.TransportConnected(ConnectionPath.Relay, true, "e2e", TimeSpan.FromSeconds(1));
        sm.Tick(TimeSpan.FromSeconds(9));
        bool slowAt9 = sm.IsSlow && sm.State == FirstFrameWaitState.WaitingFirstFrame;
        sm.Tick(TimeSpan.FromSeconds(16.3));
        bool notTimeoutAt163 = sm.State == FirstFrameWaitState.WaitingFirstFrame && sm.Elapsed.TotalSeconds >= 16.2;
        sm.FirstFrameRetryRequested(2, TimeSpan.FromSeconds(18));
        bool retryDetail = sm.Snapshot.Detail.Contains("已重试请求关键帧 x2") && sm.State == FirstFrameWaitState.WaitingFirstFrame;
        sm.Tick(TimeSpan.FromSeconds(29.9));
        bool stillWaiting299 = sm.State == FirstFrameWaitState.WaitingFirstFrame;
        sm.Tick(TimeSpan.FromSeconds(30));
        bool timedOut30 = sm.State == FirstFrameWaitState.TimedOut;
        sm.ContinueWaiting();
        bool continued = sm.State == FirstFrameWaitState.WaitingFirstFrame && sm.TimeoutAcknowledged;
        sm.FirstFramePresented(TimeSpan.FromSeconds(32));
        bool fading = sm.State == FirstFrameWaitState.Fading;
        sm.FadeCompleted();
        bool streaming = sm.State == FirstFrameWaitState.Streaming;
        Check("blk03-firstframe-16.3s-ok-30s-timeout-retry-continue",
            slowAt9 && notTimeoutAt163 && retryDetail && stillWaiting299 && timedOut30 && continued && fading && streaming,
            $"slowAt9={slowAt9} notTimeoutAt163={notTimeoutAt163} retryDetail={retryDetail} stillWaiting299={stillWaiting299} timedOut30={timedOut30} continued={continued} fading={fading} streaming={streaming}");
    }

    private static void AuditChainTests()
    {
        string root = Path.Combine(Path.GetTempPath(), "indep-r4-audit-" + Guid.NewGuid().ToString("N"));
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
            File.WriteAllText(f1, File.ReadAllText(f1).Replace("\"exec_requested\"", "\"exec_requestedX\""));
            Check("audit-content-tamper-fail", !AuditChain.VerifyDirectory(d1, "agent-host-*.jsonl", "host").Ok, "tamper content");

            string d2 = Path.Combine(root, "trunc"); CopyDir(d0, d2);
            File.WriteAllLines(Directory.EnumerateFiles(d2, "agent-host-*.jsonl").First(), lines.Take(lines.Length - 1));
            Check("audit-tail-truncate-fail", !AuditChain.VerifyDirectory(d2, "agent-host-*.jsonl", "host").Ok, "tail truncate");

            string d3 = Path.Combine(root, "empty"); CopyDir(d0, d3);
            foreach (string f in Directory.EnumerateFiles(d3, "agent-host-*.jsonl").ToList()) File.Delete(f);
            var r3 = AuditChain.VerifyDirectory(d3, "agent-host-*.jsonl", "host");
            Check("audit-delete-all-fail", !r3.Ok && r3.Error == "NO_ENTRIES_BUT_CHECKPOINT", $"err={r3.Error}");

            string d4 = Path.Combine(root, "nockpt"); CopyDir(d0, d4);
            File.WriteAllLines(Directory.EnumerateFiles(d4, "agent-host-*.jsonl").First(), lines.Take(lines.Length - 1));
            foreach (string cf in Directory.EnumerateFiles(d4, "*checkpoint*").ToList()) File.Delete(cf);
            var r4 = AuditChain.VerifyDirectory(d4, "agent-host-*.jsonl", "host");
            Check("audit-delete-checkpoint-truncate-fail", !r4.Ok, $"err={r4.Error}");

            string d5 = Path.Combine(root, "prefix"); CopyDir(d0, d5);
            File.WriteAllLines(Directory.EnumerateFiles(d5, "agent-host-*.jsonl").First(), lines.Skip(1));
            var r5 = AuditChain.VerifyDirectory(d5, "agent-host-*.jsonl", "host");
            Check("audit-prefix-delete-fail", !r5.Ok, $"err={r5.Error}");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
    }
}
