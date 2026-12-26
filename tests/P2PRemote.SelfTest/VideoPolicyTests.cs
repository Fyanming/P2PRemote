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
        // 中继 4K 请求 → 显式降级到 ≤2560×1600@60，初始 500 kbps 自适应
        VideoStreamPolicy relay4K = VideoStreamPolicy.Resolve("relay", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Assert(relay4K.IsRelay && relay4K.Adaptive, "relay 策略应启用中继与自适应");
        Assert(relay4K.TargetWidth <= 2560 && relay4K.TargetHeight <= 1600 && relay4K.TargetFps <= 60, $"中继 4K 未限制到 2.5K60: {relay4K.TargetWidth}x{relay4K.TargetHeight}@{relay4K.TargetFps}");
        Assert(relay4K.TargetWidth == 2560 && relay4K.TargetHeight == 1440, $"4K 等比降级结果应为 2560x1440，实际 {relay4K.TargetWidth}x{relay4K.TargetHeight}");
        Assert(relay4K.Degraded && !string.IsNullOrEmpty(relay4K.Notice) && relay4K.Notice!.Contains("降级", StringComparison.Ordinal) && relay4K.Notice.Contains("2560", StringComparison.Ordinal), "4K 中继降级必须给出明确提示");
        Assert(relay4K.InitialBitrateKbps == 500 && relay4K.MinBitrateKbps == 200 && relay4K.MaxBitrateKbps == 800, "中继初始/范围码率错误");
        Assert(relay4K.Notice!.Contains("500 kbps", StringComparison.Ordinal), "中继提示应包含初始码率");

        // 中继 2560×1600@60 正好等于上限 → 不降级但仍提示中继策略
        VideoStreamPolicy relay2K = VideoStreamPolicy.Resolve("relay", 2560, 1600, 60, 2560, 1600, 60);
        Assert(!relay2K.Degraded && relay2K.TargetWidth == 2560 && relay2K.TargetHeight == 1600 && relay2K.TargetFps == 60, "中继 2560×1600@60 应原样允许");
        Assert(!string.IsNullOrEmpty(relay2K.Notice) && relay2K.Notice!.Contains("2560×1600@60", StringComparison.Ordinal), "中继策略提示缺失");

        // 中继 120fps 请求 → 帧率显式降级到 60
        VideoStreamPolicy relay120 = VideoStreamPolicy.Resolve("relay", 1920, 1080, 120, 1920, 1080, 120);
        Assert(relay120.TargetFps == 60 && relay120.Degraded && relay120.Notice!.Contains("60fps", StringComparison.Ordinal), $"中继 120fps 应降级到 60fps: {relay120.TargetFps} degraded={relay120.Degraded}");

        // 直连 4K60 保持 4K60，默认码率使用 Host 配置（20 Mbps），不降级
        VideoStreamPolicy direct4K = VideoStreamPolicy.Resolve("direct", 3840, 2160, 60, 3840, 2160, 60, 20_000);
        Assert(!direct4K.IsRelay && !direct4K.Degraded && direct4K.TargetWidth == 3840 && direct4K.TargetHeight == 2160 && direct4K.TargetFps == 60, $"直连 4K60 被错误降级: {direct4K.TargetWidth}x{direct4K.TargetHeight}@{direct4K.TargetFps}");
        Assert(direct4K.InitialBitrateKbps == 20_000 && !direct4K.Adaptive, "直连应使用配置码率而非中继自适应");
        Assert(string.IsNullOrEmpty(direct4K.Notice), "直连 4K60 不应有降级提示");

        // 直连小分辨率 120fps 保持
        VideoStreamPolicy direct120 = VideoStreamPolicy.Resolve("direct", 1920, 1080, 120, 1920, 1080, 120);
        Assert(direct120.TargetFps == 120 && !direct120.Degraded, $"直连 1080p120 不应降级: {direct120.TargetFps} degraded={direct120.Degraded}");

        // 显示模式请求：中继 4K 显式降级；直连 4K 允许
        DisplayModeResolution relayMode = VideoStreamPolicy.ResolveDisplayMode("relay", 3840, 2160, 60, 60);
        Assert(relayMode.Width <= 2560 && relayMode.Height <= 1600 && relayMode.Width == 2560 && relayMode.Height == 1440 && relayMode.RefreshHz == 60, $"中继 SetMode 4K 未降级: {relayMode.Width}x{relayMode.Height}@{relayMode.RefreshHz}");
        Assert(relayMode.Degraded && !string.IsNullOrEmpty(relayMode.Notice) && relayMode.Notice!.Contains("降级", StringComparison.Ordinal), "中继 SetMode 降级缺少显式提示");
        DisplayModeResolution directMode = VideoStreamPolicy.ResolveDisplayMode("direct", 3840, 2160, 60, 60);
        Assert(!directMode.Degraded && directMode.Width == 3840 && directMode.Height == 2160 && directMode.RefreshHz == 60, "直连 4K60 SetMode 不应降级");
        DisplayModeResolution relayHz = VideoStreamPolicy.ResolveDisplayMode("relay", 2560, 1600, 120, 60);
        Assert(relayHz.RefreshHz == 60 && relayHz.Degraded && relayHz.Notice!.Contains("60fps", StringComparison.Ordinal), "中继 SetMode 120fps 应显式降级到 60");

        // 自适应码率控制器
        var adaptive = new RelayAdaptiveBitrateController();
        Assert(adaptive.CurrentBitrateKbps == 500 && adaptive.CurrentFps == 60, "自适应初始值应为 500kbps/60fps");
        DateTimeOffset t0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        AdaptiveSample Congested(DateTimeOffset ts, double rtt = 600, double loss = 0.12, double bp = 400) =>
            new(ts, 1.0, 450, loss, rtt, bp, bp * 2, 20, 20, 50);
        AdaptiveSample Healthy(DateTimeOffset ts) => new(ts, 1.0, 220, 0.002, 80, 20, 60, 1, 64, 60);

        AdaptiveDecision d1 = adaptive.Evaluate(Congested(t0));
        Assert(d1.Changed && d1.BitrateChanged && d1.BitrateKbps == 350 && d1.Fps == 60 && d1.ForceKeyFrame && d1.Reason.Contains("congestion", StringComparison.Ordinal), $"拥塞应先降码率 500->350: {d1}");
        AdaptiveDecision dCooldown = adaptive.Evaluate(Congested(t0.AddMilliseconds(800)));
        Assert(!dCooldown.Changed, "1.5s 冷却期内不应重复降档");
        AdaptiveDecision d2 = adaptive.Evaluate(Congested(t0.AddSeconds(2)));
        Assert(d2.Changed && d2.BitrateKbps == 250, $"二次拥塞应为 350->250: {d2}");
        AdaptiveDecision d3 = adaptive.Evaluate(Congested(t0.AddSeconds(4)));
        Assert(d3.Changed && d3.BitrateKbps == 200, $"三次拥塞应到下限 200: {d3}");
        AdaptiveDecision d4 = adaptive.Evaluate(Congested(t0.AddSeconds(6)));
        Assert(d4.Changed && d4.Fps == 30 && !d4.BitrateChanged && d4.BitrateKbps == 200 && d4.FpsChanged, $"码率到底仍拥塞应降帧率到 30: {d4}");
        AdaptiveDecision d5 = adaptive.Evaluate(Congested(t0.AddSeconds(8)));
        Assert(d5.Changed && d5.Fps == 15 && d5.BitrateKbps == 200, $"再次拥塞应降帧率到 15: {d5}");
        AdaptiveDecision d6 = adaptive.Evaluate(Congested(t0.AddSeconds(10)));
        Assert(d6.Changed && d6.ResolutionChanged && d6.ScalePercent == 75 && d6.BitrateKbps == 200 && d6.Fps == 15, $"码率与帧率到底仍拥塞应降分辨率缩放 100->75: {d6}");
        AdaptiveDecision d7 = adaptive.Evaluate(Congested(t0.AddSeconds(12)));
        Assert(d7.Changed && d7.ResolutionChanged && d7.ScalePercent == 50, $"再次拥塞应降缩放 75->50: {d7}");
        AdaptiveDecision d8 = adaptive.Evaluate(Congested(t0.AddSeconds(14)));
        Assert(!d8.Changed && d8.ScalePercent == 50 && adaptive.CurrentBitrateKbps == 200 && adaptive.CurrentFps == 15, "所有恢复手段到底后不应继续变化");
        // 连续 5s 健康后每 5s 上探 +50 kbps（分辨率缩放保持保守，不自动回退）
        DateTimeOffset t1 = t0.AddSeconds(16);
        for (int i = 0; i < 4; i++)
        {
            AdaptiveDecision stable = adaptive.Evaluate(Healthy(t1.AddSeconds(i)));
            Assert(!stable.Changed, $"健康不足 5s 不应升级: i={i} stable={adaptive.StableSeconds}");
        }
        AdaptiveDecision up = adaptive.Evaluate(Healthy(t1.AddSeconds(4)));
        Assert(up.Changed && up.BitrateChanged && up.BitrateKbps == 250 && up.Fps == 15 && up.ScalePercent == 50 && up.Reason.Contains("stable", StringComparison.Ordinal), $"连续 5s 健康应升级 200->250: {up}");
        // 中继不健康但未到阈值 → 重置稳定计数且不变
        AdaptiveDecision unstable = adaptive.Evaluate(new AdaptiveSample(t1.AddSeconds(6), 1.0, 220, 0.02, 250, 50, 100, 1, 64, 60));
        Assert(!unstable.Changed && adaptive.StableSeconds == 0, "不稳定样本应重置稳定计数且不改码率");

        // WithAdaptive 更新策略提示（保留上限、记录降级原因，支持分辨率缩放）
        VideoStreamPolicy updated = relay4K.WithAdaptive(250, 30, "congestion test", 75);
        Assert(updated.CurrentBitrateKbps == 250 && updated.TargetFps == 30 && updated.TargetWidth == 1920 && updated.TargetHeight == 1080 && updated.Degraded && updated.Notice!.Contains("250 kbps", StringComparison.Ordinal) && updated.Notice.Contains("缩放 75%", StringComparison.Ordinal) && updated.Notice.Contains("降级", StringComparison.Ordinal), $"WithAdaptive 提示错误: {updated.Notice}");
    }
}
