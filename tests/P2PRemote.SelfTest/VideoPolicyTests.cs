using P2PRemote.Session;

namespace P2PRemote.SelfTest;

internal static class VideoPolicyTests
{
    private static void Assert(bool cond, string message)
    {
        if (!cond)
        {
            throw new Exception(message);
        }
    }

    public static void TestPolicyAndAdaptive()
    {
        // BLK-03：中继 4K 请求 → 低带宽初始档 ≤1280×720@15 / 100 kbps（上限仍为 2560×1600@60）
        VideoStreamPolicy relay4K = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Assert(relay4K.IsRelay && relay4K.Adaptive, "relay 策略应启用中继与自适应");
        Assert(relay4K.MaxWidth == 2560 && relay4K.MaxHeight == 1600 && relay4K.MaxFps == 60, "中继绝对上限应保持 2560×1600@60");
        Assert(relay4K.TargetWidth == 1280 && relay4K.TargetHeight == 720 && relay4K.TargetFps == 15, $"中继低带宽初始档应为 1280x720@15，实际 {relay4K.TargetWidth}x{relay4K.TargetHeight}@{relay4K.TargetFps}");
        Assert(relay4K.Degraded && !string.IsNullOrEmpty(relay4K.Notice) && relay4K.Notice!.Contains("低带宽", StringComparison.Ordinal) && relay4K.Notice.Contains("降级", StringComparison.Ordinal) && relay4K.Notice.Contains("2560", StringComparison.Ordinal), "中继低带宽降级必须给出明确提示");
        Assert(relay4K.InitialBitrateKbps == 100 && relay4K.MinBitrateKbps == 64 && relay4K.MaxBitrateKbps == 800, $"中继初始/范围码率错误: {relay4K.InitialBitrateKbps}/{relay4K.MinBitrateKbps}-{relay4K.MaxBitrateKbps}");
        Assert(relay4K.Notice!.Contains("100 kbps", StringComparison.Ordinal) && relay4K.Notice.Contains("64-800", StringComparison.Ordinal), "中继提示应包含低带宽码率档");

        // 中继 2560×1600@60 请求 → 仍按低带宽初始档输出并显式提示（上限字段保留）
        VideoStreamPolicy relay2K = VideoStreamPolicy.Resolve("relay", 2560, 1600, 60, 2560, 1600, 60);
        (int exp2KW, int exp2KH) = VideoStreamPolicy.FitWithin(2560, 1600, 1280, 720);
        Assert(relay2K.Degraded && relay2K.TargetWidth == exp2KW && relay2K.TargetHeight == exp2KH && relay2K.TargetFps == 15, $"中继 2K 源应按低带宽初始档等比适配 {exp2KW}x{exp2KH}@15: {relay2K.TargetWidth}x{relay2K.TargetHeight}@{relay2K.TargetFps}");
        Assert(!string.IsNullOrEmpty(relay2K.Notice) && relay2K.Notice!.Contains("低带宽", StringComparison.Ordinal) && relay2K.Notice.Contains("2560×1600@60", StringComparison.Ordinal), "中继策略提示缺失");

        // 中继 120fps 请求 → 初始帧率显式降级到 15，说明中保留上限 60
        VideoStreamPolicy relay120 = VideoStreamPolicy.Resolve("relay", 1920, 1080, 120, 1920, 1080, 120);
        Assert(relay120.TargetFps == 15 && relay120.Degraded && relay120.Notice!.Contains("15fps", StringComparison.Ordinal), $"中继 120fps 应按低带宽档限制到 15fps: {relay120.TargetFps} degraded={relay120.Degraded}");

        // 直连 4K60 保持 4K60，默认码率使用 Host 配置（20 Mbps），不降级
        VideoStreamPolicy direct4K = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Assert(!direct4K.IsRelay && !direct4K.Degraded && direct4K.TargetWidth == 3840 && direct4K.TargetHeight == 2160 && direct4K.TargetFps == 60, $"直连 4K60 被错误降级: {direct4K.TargetWidth}x{direct4K.TargetHeight}@{direct4K.TargetFps}");
        Assert(direct4K.InitialBitrateKbps == 20_000 && !direct4K.Adaptive, "直连应使用配置码率而非中继自适应");
        Assert(string.IsNullOrEmpty(direct4K.Notice), "直连 4K60 不应有降级提示");

        // 直连小分辨率 120fps 保持
        VideoStreamPolicy direct120 = VideoStreamPolicy.Resolve("direct", 1920, 1080, 120, 1920, 1080, 120);
        Assert(direct120.TargetFps == 120 && !direct120.Degraded, $"直连 1080p120 不应降级: {direct120.TargetFps} degraded={direct120.Degraded}");

        // 显示模式请求：中继 4K 显式降级到 2560×1440@60（显示模式上限不变）；直连 4K 允许
        DisplayModeResolution relayMode = VideoStreamPolicy.ResolveDisplayMode("relay", 3840, 2160, 60, 60);
        Assert(relayMode.Width <= 2560 && relayMode.Height <= 1600 && relayMode.Width == 2560 && relayMode.Height == 1440 && relayMode.RefreshHz == 60, $"中继 SetMode 4K 未降级: {relayMode.Width}x{relayMode.Height}@{relayMode.RefreshHz}");
        Assert(relayMode.Degraded && !string.IsNullOrEmpty(relayMode.Notice) && relayMode.Notice!.Contains("降级", StringComparison.Ordinal), "中继 SetMode 降级缺少显式提示");
        DisplayModeResolution directMode = VideoStreamPolicy.ResolveDisplayMode("direct", 3840, 2160, 60, 60);
        Assert(!directMode.Degraded && directMode.Width == 3840 && directMode.Height == 2160 && directMode.RefreshHz == 60, "直连 4K60 SetMode 不应降级");
        DisplayModeResolution relayHz = VideoStreamPolicy.ResolveDisplayMode("relay", 2560, 1600, 120, 60);
        Assert(relayHz.RefreshHz == 60 && relayHz.Degraded && relayHz.Notice!.Contains("60fps", StringComparison.Ordinal), "中继 SetMode 120fps 应显式降级到 60");

        // P1-08：请求分辨率必须生效（直连 4K 源请求 1080p → 1920×1080；中继按请求盒与低带宽档取小）
        VideoStreamPolicy directReq = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        Assert(!directReq.IsRelay && directReq.TargetWidth == 1920 && directReq.TargetHeight == 1080 && directReq.TargetFps == 60, $"直连请求 1080p 未生效: {directReq.TargetWidth}x{directReq.TargetHeight}@{directReq.TargetFps}");
        Assert(!directReq.Degraded && !string.IsNullOrEmpty(directReq.Notice) && directReq.Notice!.Contains("1920×1080", StringComparison.Ordinal), "直连按请求输出应有提示且不算降级");
        VideoStreamPolicy relayReq = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 1920, 1080, 60, 20_000);
        Assert(relayReq.TargetWidth == 1280 && relayReq.TargetHeight == 720 && relayReq.TargetFps == 15 && relayReq.IsRelay && relayReq.Adaptive, $"中继请求 1080p 应落低带宽初始档 1280×720@15: {relayReq.TargetWidth}x{relayReq.TargetHeight}@{relayReq.TargetFps}");
        VideoStreamPolicy relayReqSmall = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 640, 360, 10, 20_000);
        Assert(relayReqSmall.TargetWidth == 640 && relayReqSmall.TargetHeight == 360 && relayReqSmall.TargetFps == 10, $"中继更小请求应生效: {relayReqSmall.TargetWidth}x{relayReqSmall.TargetHeight}@{relayReqSmall.TargetFps}");

        // P1-08：unknown 路径 fail-closed，按中继低带宽策略（4K 源也不得按直连 4K/20Mbps 输出）
        VideoStreamPolicy unknown4K = VideoStreamPolicy.Resolve("unknown", 3840, 2160, 60);
        Assert(unknown4K.IsRelay && unknown4K.Adaptive && unknown4K.Path == "relay", "unknown 路径必须按中继策略 fail-closed");
        Assert(unknown4K.TargetWidth == 1280 && unknown4K.TargetHeight == 720 && unknown4K.TargetFps == 15 && unknown4K.InitialBitrateKbps == 100 && unknown4K.MaxWidth == 2560 && unknown4K.MaxHeight == 1600, $"unknown 4K 未按中继低带宽档: {unknown4K.TargetWidth}x{unknown4K.TargetHeight}@{unknown4K.TargetFps} bitrate={unknown4K.InitialBitrateKbps}");
        Assert(unknown4K.Degraded && unknown4K.Notice!.Contains("fail-closed", StringComparison.Ordinal) && unknown4K.DegradeReason!.Contains("fail-closed", StringComparison.Ordinal), "unknown 路径必须显式降级/提示 fail-closed");
        VideoStreamPolicy unknownSmall = VideoStreamPolicy.Resolve("unknown", 1920, 1080, 60);
        Assert(unknownSmall.IsRelay && unknownSmall.InitialBitrateKbps == 100 && unknownSmall.TargetWidth == 1280 && unknownSmall.TargetHeight == 720 && unknownSmall.Degraded && unknownSmall.Notice!.Contains("fail-closed", StringComparison.Ordinal), "unknown 小分辨率也必须按中继低带宽档 fail-closed 降级");
        DisplayModeResolution unknownMode = VideoStreamPolicy.ResolveDisplayMode("unknown", 3840, 2160, 60, 60);
        Assert(unknownMode.Width == 2560 && unknownMode.Height == 1440 && unknownMode.Degraded && unknownMode.Notice!.Contains("fail-closed", StringComparison.Ordinal), $"unknown SetMode 未按中继 fail-closed 降级: {unknownMode.Width}x{unknownMode.Height} degraded={unknownMode.Degraded}");

        // 路径精确匹配：含 lan 子串的未知路径不得误判为直连
        Assert(VideoStreamPolicy.NormalizePath("wlan") == "unknown" && VideoStreamPolicy.NormalizePath("plan") == "unknown", "含 lan 子串的未知路径不得按 lan/direct");
        Assert(VideoStreamPolicy.NormalizePath("da_remote direct") == "direct" && VideoStreamPolicy.NormalizePath("lan direct") == "lan", "路径精确/后缀匹配错误");

        // P2-04：WithSource 合并降级标记与原因（不因新源未超限而丢降级）
        VideoStreamPolicy retargeted = relay4K.WithSource(1920, 1080, 60, 20_000);
        Assert(retargeted.Degraded && !string.IsNullOrEmpty(retargeted.DegradeReason) && retargeted.TargetFps == 15 && retargeted.CurrentBitrateKbps == relay4K.CurrentBitrateKbps, $"WithSource 丢降级标记或自适应状态: degraded={retargeted.Degraded} reason={retargeted.DegradeReason} fps={retargeted.TargetFps}");

        // 自适应码率控制器：完整档位 100→70→64 → fps 60→30→15→10→5 → scale 100→75→50→25
        var adaptive = new RelayAdaptiveBitrateController(100, 60);
        Assert(adaptive.CurrentBitrateKbps == 100 && adaptive.CurrentFps == 60, "自适应初始值应为 100kbps/60fps（显式传入）");
        DateTimeOffset t0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        AdaptiveSample Congested(DateTimeOffset ts, double rtt = 600, double loss = 0.12, double bp = 400) =>
            new(ts, 1.0, 95, loss, rtt, bp, bp * 2, 20, 20, 50);
        AdaptiveSample Healthy(DateTimeOffset ts) => new(ts, 1.0, 90, 0.002, 80, 20, 60, 1, 64, 60);

        AdaptiveDecision d1 = adaptive.Evaluate(Congested(t0));
        Assert(d1.Changed && d1.BitrateChanged && d1.BitrateKbps == 70 && d1.Fps == 60 && d1.ForceKeyFrame && d1.Reason.Contains("congestion", StringComparison.Ordinal), $"拥塞应先降码率 100->70: {d1}");
        AdaptiveDecision dCooldown = adaptive.Evaluate(Congested(t0.AddMilliseconds(800)));
        Assert(!dCooldown.Changed, "1.5s 冷却期内不应重复降档");
        AdaptiveDecision d2 = adaptive.Evaluate(Congested(t0.AddSeconds(2)));
        Assert(d2.Changed && d2.BitrateKbps == 64, $"二次拥塞应为 70->64（最低 64）: {d2}");
        AdaptiveDecision d3 = adaptive.Evaluate(Congested(t0.AddSeconds(4)));
        Assert(d3.Changed && d3.Fps == 30 && !d3.BitrateChanged && d3.BitrateKbps == 64 && d3.FpsChanged, $"码率到底仍拥塞应降帧率到 30: {d3}");
        AdaptiveDecision d4 = adaptive.Evaluate(Congested(t0.AddSeconds(6)));
        Assert(d4.Changed && d4.Fps == 15 && d4.BitrateKbps == 64, $"再次拥塞应降帧率到 15: {d4}");
        AdaptiveDecision d5 = adaptive.Evaluate(Congested(t0.AddSeconds(8)));
        Assert(d5.Changed && d5.Fps == 10 && d5.BitrateKbps == 64, $"再次拥塞应降帧率到 10: {d5}");
        AdaptiveDecision d6 = adaptive.Evaluate(Congested(t0.AddSeconds(10)));
        Assert(d6.Changed && d6.Fps == 5 && d6.BitrateKbps == 64, $"再次拥塞应降帧率到最低 5fps: {d6}");
        AdaptiveDecision d7 = adaptive.Evaluate(Congested(t0.AddSeconds(12)));
        Assert(d7.Changed && d7.ResolutionChanged && d7.ScalePercent == 75 && d7.BitrateKbps == 64 && d7.Fps == 5, $"码率与帧率到底仍拥塞应降分辨率缩放 100->75: {d7}");
        AdaptiveDecision d8 = adaptive.Evaluate(Congested(t0.AddSeconds(14)));
        Assert(d8.Changed && d8.ResolutionChanged && d8.ScalePercent == 50, $"再次拥塞应降缩放 75->50: {d8}");
        AdaptiveDecision d9 = adaptive.Evaluate(Congested(t0.AddSeconds(16)));
        Assert(d9.Changed && d9.ResolutionChanged && d9.ScalePercent == 25, $"再次拥塞应降缩放 50->25: {d9}");
        AdaptiveDecision d10 = adaptive.Evaluate(Congested(t0.AddSeconds(18)));
        Assert(!d10.Changed && d10.ScalePercent == 25 && adaptive.CurrentBitrateKbps == 64 && adaptive.CurrentFps == 5, "所有恢复手段到底后不应继续变化");
        // 连续 5s 健康后每 5s 上探 +50 kbps（分辨率缩放/帧率保持保守，不自动回退）
        DateTimeOffset t1 = t0.AddSeconds(20);
        for (int i = 0; i < 4; i++)
        {
            AdaptiveDecision stable = adaptive.Evaluate(Healthy(t1.AddSeconds(i)));
            Assert(!stable.Changed, $"健康不足 5s 不应升级: i={i} stable={adaptive.StableSeconds}");
        }
        AdaptiveDecision up = adaptive.Evaluate(Healthy(t1.AddSeconds(4)));
        Assert(up.Changed && up.BitrateChanged && up.BitrateKbps == 114 && up.Fps == 5 && up.ScalePercent == 25 && up.Reason.Contains("stable", StringComparison.Ordinal), $"连续 5s 健康应升级 64->114: {up}");
        // 中继不健康但未到阈值 → 重置稳定计数且不变
        AdaptiveDecision unstable = adaptive.Evaluate(new AdaptiveSample(t1.AddSeconds(6), 1.0, 90, 0.02, 250, 50, 100, 1, 64, 60));
        Assert(!unstable.Changed && adaptive.StableSeconds == 0, "不稳定样本应重置稳定计数且不改码率");

        // WithAdaptive 更新策略提示（低带宽基准 1280×720，缩放 25% → 320×180；记录降级原因）
        VideoStreamPolicy updated = relay4K.WithAdaptive(64, 5, "low bandwidth test", 25);
        Assert(updated.CurrentBitrateKbps == 64 && updated.TargetFps == 5 && updated.TargetWidth == 320 && updated.TargetHeight == 180 && updated.Degraded, $"WithAdaptive 目标尺寸/帧率错误: {updated.TargetWidth}x{updated.TargetHeight}@{updated.TargetFps} bitrate={updated.CurrentBitrateKbps}");
        Assert(updated.Notice!.Contains("低带宽", StringComparison.Ordinal) && updated.Notice.Contains("64 kbps", StringComparison.Ordinal) && updated.Notice.Contains("缩放 25%", StringComparison.Ordinal) && updated.Notice.Contains("降级", StringComparison.Ordinal), $"WithAdaptive 提示错误: {updated.Notice}");
    }

    /// <summary>BLK-03 专项回归：~~100 kbps 实测中继低带宽档（100/64–800、低分辨率/帧率档、首帧等待阈值/重试）。</summary>
    public static void TestRelayLowBandwidthProfile()
    {
        Assert(RelayAdaptiveBitrateController.RelayInitialBitrateKbps == 100, "中继初始码率应下调到 100 kbps");
        Assert(RelayAdaptiveBitrateController.RelayMinBitrateKbps == 64, "中继最低码率应下调到 64 kbps");
        Assert(RelayAdaptiveBitrateController.RelayMinFps == 5, "中继最低帧率档应降至 5fps");
        Assert(RelayAdaptiveBitrateController.RelayMinScalePercent == 25, "中继最低分辨率缩放档应降至 25%");
        Assert(RelayAdaptiveBitrateController.NextLowerFps(60) == 30 && RelayAdaptiveBitrateController.NextLowerFps(30) == 15 &&
               RelayAdaptiveBitrateController.NextLowerFps(15) == 10 && RelayAdaptiveBitrateController.NextLowerFps(10) == 5, "帧率档位阶梯应为 60→30→15→10→5");

        // 默认控制器（从 Resolve 的低带宽初始档 100kbps/15fps 起步）在持续拥塞下逐级降档到 64kbps/5fps/25%
        var controller = new RelayAdaptiveBitrateController();
        Assert(controller.CurrentBitrateKbps == 100 && controller.CurrentFps == 15, $"默认自适应初值应为 100kbps/15fps: {controller.CurrentBitrateKbps}/{controller.CurrentFps}");
        DateTimeOffset t = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        AdaptiveSample CongestedAt(DateTimeOffset ts) => new(ts, 1.0, 95, 0.12, 600, 400, 800, 20, 20, 5);
        VideoStreamPolicy policy = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 3840, 2160, 60);
        for (int i = 0; i < 7; i++)
        {
            AdaptiveDecision d = controller.Evaluate(CongestedAt(t.AddSeconds(i * 2)));
            Assert(d.Changed, $"持续拥塞第 {i} 步应继续降档: {d.Reason}");
            policy = policy.WithAdaptive(d.BitrateKbps, d.Fps, d.Reason, d.ScalePercent);
        }
        Assert(controller.CurrentBitrateKbps == 64 && controller.CurrentFps == 5 && controller.CurrentScalePercent == 25, $"低带宽档最终档位错误: {controller.CurrentBitrateKbps}kbps/{controller.CurrentFps}fps/{controller.CurrentScalePercent}%");
        Assert(policy.TargetWidth == 320 && policy.TargetHeight == 180 && policy.TargetFps == 5 && policy.CurrentBitrateKbps == 64, $"低带宽档最终输出应为 320x180@5/64kbps: {policy.TargetWidth}x{policy.TargetHeight}@{policy.TargetFps}/{policy.CurrentBitrateKbps}");
        Assert(policy.Degraded && policy.Notice!.Contains("低带宽", StringComparison.Ordinal) && policy.Notice.Contains("缩放 25%", StringComparison.Ordinal) && policy.Notice.Contains("降级", StringComparison.Ordinal), $"低带宽档降级提示缺失: {policy.Notice}");

        // 首帧等待：~100kbps 下 200KB 关键帧约 16.3s，默认 30s 超时应覆盖且慢网 8s 提前提示/自动重试
        FirstFrameWaitOptions opts = FirstFrameWaitOptions.Default;
        double frame200KBSeconds = 200_000 * 8.0 / 100_000.0;
        Assert(opts.SlowThreshold == TimeSpan.FromSeconds(8), $"慢网阈值应为 8s: {opts.SlowThreshold}");
        Assert(opts.TimeoutThreshold >= TimeSpan.FromSeconds(25) && opts.TimeoutThreshold.TotalSeconds > frame200KBSeconds, $"首帧超时阈值应覆盖 ~100kbps 的 200KB 首帧（{frame200KBSeconds:F1}s），实际 {opts.TimeoutThreshold.TotalSeconds}s");

        var machine = new FirstFrameWaitStateMachine(opts);
        var t0 = TimeSpan.FromSeconds(10);
        machine.Start(t0, "正在准备连接…");
        machine.TransportConnected(ConnectionPath.Relay, true, "same_owner", t0 + TimeSpan.FromSeconds(1));
        machine.Tick(t0 + TimeSpan.FromSeconds(9));
        Assert(machine.IsSlow && machine.State == FirstFrameWaitState.WaitingFirstFrame, "9s 应慢网提示但未超时");
        machine.FirstFrameRetryRequested(1, t0 + TimeSpan.FromSeconds(15));
        Assert(machine.State == FirstFrameWaitState.WaitingFirstFrame && machine.Snapshot.Detail.Contains("重试请求关键帧 x1", StringComparison.Ordinal) && machine.Snapshot.Detail.Contains("中继低带宽", StringComparison.Ordinal), $"首帧重试详情错误: {machine.Snapshot.Detail}");
        machine.Tick(t0 + TimeSpan.FromSeconds(16.3));
        Assert(machine.State == FirstFrameWaitState.WaitingFirstFrame, "16.3s 低带宽首帧不应已超时");
        machine.FirstFramePresented(t0 + TimeSpan.FromSeconds(16.3));
        Assert(machine.State == FirstFrameWaitState.Fading && machine.IsSlow, "低带宽慢首帧到达应正常进入 Fading 并保留慢网标记");
        machine.FadeCompleted();
        Assert(machine.State == FirstFrameWaitState.Streaming, "淡出后应进入 Streaming");

        // 超过 30s 仍未到达才进入 TimedOut（底层保持，可继续等待/重试）
        var machine2 = new FirstFrameWaitStateMachine(opts);
        machine2.Start(t0);
        machine2.TransportConnected(ConnectionPath.Relay, true, "same_owner", t0 + TimeSpan.FromSeconds(1));
        machine2.Tick(t0 + TimeSpan.FromSeconds(29.9));
        Assert(machine2.State == FirstFrameWaitState.WaitingFirstFrame, "29.9s 不应超时");
        machine2.Tick(t0 + TimeSpan.FromSeconds(30));
        Assert(machine2.State == FirstFrameWaitState.TimedOut, "30s 应进入 TimedOut");
        machine2.ContinueWaiting();
        Assert(machine2.State == FirstFrameWaitState.WaitingFirstFrame, "继续等待应回到 WaitingFirstFrame");
    }
}
