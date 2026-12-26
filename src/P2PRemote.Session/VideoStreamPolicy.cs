namespace P2PRemote.Session;

public sealed record DisplayModeResolution(int Width, int Height, int RefreshHz, bool Degraded, string? Notice);

public sealed record AdaptiveSample(
    DateTimeOffset Timestamp,
    double IntervalSeconds,
    double MeasuredKbps,
    double RetransmitRatio,
    double RttMs,
    double AvgSendBackpressureMs,
    double MaxSendBackpressureMs,
    int InFlight,
    double Cwnd,
    int FramesSent);

public sealed record AdaptiveDecision(
    bool Changed,
    int BitrateKbps,
    int Fps,
    bool BitrateChanged,
    bool FpsChanged,
    bool ForceKeyFrame,
    string Reason,
    bool ResolutionChanged = false,
    int ScalePercent = 100);

/// <summary>
/// 中继自适应码率/画质控制器（Host 视频发送侧）：
/// 初始 500 kbps（frp 隧道有效约 0.5 Mbps），范围 200–800 kbps；拥塞时先降码率（*0.7，向下取 50k 步进，最低 200k），
/// 码率已到底仍拥塞时降帧率（60→30→15，优先保可用性与帧率而非高码率画质）；
/// 连续 5s 健康（RTT<200ms、重传率<1%、发送背压<100ms）后每 5s 上探 +50 kbps（最高 800 kbps）。
/// 每次判定输出可读日志原因；所有变更立即作用于 Host 编码器并下发 video.policy。
/// </summary>
public sealed class RelayAdaptiveBitrateController
{
    public const int RelayInitialBitrateKbps = 500;
    public const int RelayMinBitrateKbps = 200;
    public const int RelayMaxBitrateKbps = 800;
    public const int RelayMinFps = 15;
    public const int RelayMaxFpsCap = 60;
    public const double CongestionRetransmitRatio = 0.05;
    public const double CongestionRttMs = 400;
    public const double CongestionAvgBackpressureMs = 250;
    public const double CongestionMaxBackpressureMs = 800;
    public const double HealthyRttMs = 200;
    public const double HealthyRetransmitRatio = 0.01;
    public const double HealthyAvgBackpressureMs = 100;
    public const double UpgradeStableSeconds = 5.0;
    public const int UpgradeStepKbps = 50;
    public const double DownScaleFactor = 0.7;
    public const double MinChangeIntervalMs = 1500;
    public const int RelayMinScalePercent = 50;
    public const int ResolutionDownStepPercent = 25;

    private double _stableSeconds;
    private DateTimeOffset? _lastChange;

    public RelayAdaptiveBitrateController(int initialBitrateKbps = RelayInitialBitrateKbps, int initialFps = RelayMaxFpsCap)
    {
        CurrentBitrateKbps = Math.Clamp(initialBitrateKbps, RelayMinBitrateKbps, RelayMaxBitrateKbps);
        CurrentFps = Math.Clamp(initialFps, RelayMinFps, RelayMaxFpsCap);
    }

    public int CurrentBitrateKbps { get; private set; }
    public int CurrentFps { get; private set; }
    public double StableSeconds => _stableSeconds;
    public int CurrentScalePercent { get; private set; } = 100;

    public static bool IsCongested(AdaptiveSample s) =>
        s.RetransmitRatio > CongestionRetransmitRatio ||
        s.RttMs > CongestionRttMs ||
        s.AvgSendBackpressureMs > CongestionAvgBackpressureMs ||
        s.MaxSendBackpressureMs > CongestionMaxBackpressureMs ||
        (s.Cwnd > 0 && s.InFlight >= s.Cwnd * 0.9);

    public static bool IsHealthy(AdaptiveSample s) =>
        s.RttMs < HealthyRttMs &&
        s.RetransmitRatio < HealthyRetransmitRatio &&
        s.AvgSendBackpressureMs < HealthyAvgBackpressureMs &&
        s.MaxSendBackpressureMs < 300;

    public AdaptiveDecision Evaluate(AdaptiveSample sample)
    {
        if (IsCongested(sample))
        {
            _stableSeconds = 0;
            if (_lastChange is { } last && (sample.Timestamp - last).TotalMilliseconds < MinChangeIntervalMs)
            {
                return NoChange($"congestion cooldown ({MinChangeIntervalMs:F0}ms)");
            }
            string detail = $"rtt={sample.RttMs:F0}ms loss={sample.RetransmitRatio * 100:F1}% sendBackpressure={sample.AvgSendBackpressureMs:F0}/{sample.MaxSendBackpressureMs:F0}ms inFlight={sample.InFlight}/{sample.Cwnd:F0}";
            if (CurrentBitrateKbps > RelayMinBitrateKbps)
            {
                int next = (int)Math.Round(CurrentBitrateKbps * DownScaleFactor / 50.0) * 50;
                next = Math.Clamp(next, RelayMinBitrateKbps, CurrentBitrateKbps - 50);
                if (next >= CurrentBitrateKbps)
                {
                    next = Math.Max(RelayMinBitrateKbps, CurrentBitrateKbps - 50);
                }
                int old = CurrentBitrateKbps;
                CurrentBitrateKbps = next;
                _lastChange = sample.Timestamp;
                return new AdaptiveDecision(true, CurrentBitrateKbps, CurrentFps, true, false, true,
                    $"relay congestion({detail}) -> bitrate {old}->{CurrentBitrateKbps}kbps (-30%)", ScalePercent: CurrentScalePercent);
            }
            if (CurrentFps > RelayMinFps)
            {
                int nextFps = CurrentFps > 30 ? 30 : RelayMinFps;
                nextFps = Math.Clamp(nextFps, RelayMinFps, CurrentFps - 1);
                int oldFps = CurrentFps;
                CurrentFps = nextFps;
                _lastChange = sample.Timestamp;
                return new AdaptiveDecision(true, CurrentBitrateKbps, CurrentFps, false, true, true,
                    $"relay congestion({detail}) at bitrate floor {CurrentBitrateKbps}kbps -> fps {oldFps}->{CurrentFps}", ScalePercent: CurrentScalePercent);
            }
            if (CurrentScalePercent > RelayMinScalePercent)
            {
                int oldScale = CurrentScalePercent;
                CurrentScalePercent = Math.Max(RelayMinScalePercent, CurrentScalePercent - ResolutionDownStepPercent);
                if (CurrentScalePercent >= oldScale)
                {
                    CurrentScalePercent = RelayMinScalePercent;
                }
                _lastChange = sample.Timestamp;
                return new AdaptiveDecision(true, CurrentBitrateKbps, CurrentFps, false, false, true,
                    $"relay congestion({detail}) at floor bitrate={CurrentBitrateKbps}kbps fps={CurrentFps} -> resolution scale {oldScale}%->{CurrentScalePercent}%",
                    ResolutionChanged: true, ScalePercent: CurrentScalePercent);
            }
            return NoChange($"relay congestion({detail}) at floor bitrate={CurrentBitrateKbps}kbps fps={CurrentFps} scale={CurrentScalePercent}%");
        }
        if (!IsHealthy(sample))
        {
            _stableSeconds = 0;
            return NoChange($"relay unstable rtt={sample.RttMs:F0}ms loss={sample.RetransmitRatio * 100:F1}% sendBackpressure={sample.AvgSendBackpressureMs:F0}ms");
        }
        _stableSeconds += Math.Max(0.1, sample.IntervalSeconds);
        if (_stableSeconds >= UpgradeStableSeconds && CurrentBitrateKbps < RelayMaxBitrateKbps)
        {
            if (_lastChange is { } last && (sample.Timestamp - last).TotalMilliseconds < MinChangeIntervalMs)
            {
                return NoChange("upgrade cooldown");
            }
            int old = CurrentBitrateKbps;
            CurrentBitrateKbps = Math.Min(RelayMaxBitrateKbps, CurrentBitrateKbps + UpgradeStepKbps);
            _stableSeconds = 0;
            _lastChange = sample.Timestamp;
            return new AdaptiveDecision(true, CurrentBitrateKbps, CurrentFps, true, false, false,
                $"relay stable {UpgradeStableSeconds:F0}s(rtt={sample.RttMs:F0}ms loss={sample.RetransmitRatio * 100:F1}%) -> bitrate {old}->{CurrentBitrateKbps}kbps (+{UpgradeStepKbps})", ScalePercent: CurrentScalePercent);
        }
        return NoChange($"relay healthy stable={_stableSeconds:F1}s bitrate={CurrentBitrateKbps}kbps fps={CurrentFps}");
    }

    private AdaptiveDecision NoChange(string reason) => new(false, CurrentBitrateKbps, CurrentFps, false, false, false, reason, ScalePercent: CurrentScalePercent);
}

/// <summary>
/// 视频流路径策略（D 中继策略）：
/// - Relay：强制上限 2560×1600@60（等比适配且偶数尺寸），初始 500 kbps、自适应 200–800 kbps；
/// - Direct/LAN：保持 4K60（上限 3840×2160@60；更小分辨率允许最高 120fps），使用 Host 配置码率；
/// - 请求超过上限时生成显式降级原因与提示（不静默），供 hello/video.policy 回执与 UI 展示。
/// </summary>
public sealed record VideoStreamPolicy
{
    public const int RelayMaxWidth = 2560;
    public const int RelayMaxHeight = 1600;
    public const int RelayMaxFps = 60;
    public const int DirectMaxWidth = 3840;
    public const int DirectMaxHeight = 2160;
    public const int Direct4KMaxFps = 60;
    public const int DirectSmallMaxFps = 120;

    public string Path { get; init; } = "direct";
    public bool IsRelay { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int SourceFps { get; init; }
    public int RequestedWidth { get; init; }
    public int RequestedHeight { get; init; }
    public int RequestedFps { get; init; }
    public int MaxWidth { get; init; }
    public int MaxHeight { get; init; }
    public int MaxFps { get; init; }
    public int TargetWidth { get; init; }
    public int TargetHeight { get; init; }
    public int TargetFps { get; init; }
    public int InitialBitrateKbps { get; init; }
    public int CurrentBitrateKbps { get; init; }
    public int MinBitrateKbps { get; init; }
    public int MaxBitrateKbps { get; init; }
    public bool Adaptive { get; init; }
    public bool Degraded { get; init; }
    public string? DegradeReason { get; init; }
    public string? Notice { get; init; }

    public static bool IsRelayPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.Contains("relay", StringComparison.OrdinalIgnoreCase);

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "unknown";
        }
        if (path.Contains("relay", StringComparison.OrdinalIgnoreCase))
        {
            return "relay";
        }
        if (string.Equals(path, "lan", StringComparison.OrdinalIgnoreCase) || path.Contains("lan", StringComparison.OrdinalIgnoreCase))
        {
            return "lan";
        }
        if (string.Equals(path, "direct", StringComparison.OrdinalIgnoreCase) || path.Contains("direct", StringComparison.OrdinalIgnoreCase) || path.Contains("wan", StringComparison.OrdinalIgnoreCase))
        {
            return "direct";
        }
        return path;
    }

    public static (int Width, int Height) FitWithin(int width, int height, int maxWidth, int maxHeight)
    {
        int w = Math.Max(2, width);
        int h = Math.Max(2, height);
        if (w <= maxWidth && h <= maxHeight)
        {
            return (w & ~1, h & ~1);
        }
        double scale = Math.Min(maxWidth / (double)w, maxHeight / (double)h);
        int nw = Math.Max(2, (int)Math.Floor(w * scale)) & ~1;
        int nh = Math.Max(2, (int)Math.Floor(h * scale)) & ~1;
        nw = Math.Min(maxWidth & ~1, nw);
        nh = Math.Min(maxHeight & ~1, nh);
        return (nw, nh);
    }

    public static VideoStreamPolicy Resolve(
        string? path,
        int sourceWidth,
        int sourceHeight,
        int sourceFps,
        int? requestedWidth = null,
        int? requestedHeight = null,
        int? requestedFps = null,
        int hostConfiguredBitrateKbps = 20_000)
    {
        string normalized = NormalizePath(path);
        bool relay = normalized == "relay";
        int srcW = Math.Max(2, sourceWidth & ~1);
        int srcH = Math.Max(2, sourceHeight & ~1);
        int srcFps = Math.Max(1, sourceFps <= 0 ? 60 : sourceFps);
        int reqW = requestedWidth is > 0 ? requestedWidth.Value : srcW;
        int reqH = requestedHeight is > 0 ? requestedHeight.Value : srcH;
        int reqFps = requestedFps is > 0 ? requestedFps.Value : srcFps;

        int maxW = relay ? RelayMaxWidth : DirectMaxWidth;
        int maxH = relay ? RelayMaxHeight : DirectMaxHeight;
        bool is4KRequest = reqW > RelayMaxWidth || reqH > RelayMaxHeight || srcW > RelayMaxWidth || srcH > RelayMaxHeight;
        int maxFps = relay ? RelayMaxFps : (is4KRequest ? Direct4KMaxFps : DirectSmallMaxFps);

        // 以源显示尺寸为基准等比适配到路径上限；控制器请求仅用于标记超限/降级原因。
        (int targetW, int targetH) = FitWithin(srcW, srcH, maxW, maxH);
        int desiredFps = reqFps > 0 ? reqFps : srcFps;
        int targetFps = Math.Max(1, Math.Min(Math.Min(srcFps, desiredFps), maxFps));

        bool resDegraded = targetW != srcW || targetH != srcH || reqW > maxW || reqH > maxH;
        bool fpsDegraded = desiredFps > maxFps;
        bool degraded = resDegraded || fpsDegraded;
        string? reason = null;
        string? notice = null;
        if (degraded)
        {
            var parts = new List<string>();
            if (resDegraded)
            {
                parts.Add($"分辨率 {reqW}×{reqH}（源 {srcW}×{srcH}）超过上限 {maxW}×{maxH}，已降级为 {targetW}×{targetH}");
            }
            if (fpsDegraded)
            {
                parts.Add($"帧率 {desiredFps}fps 超过上限 {maxFps}fps，已降级为 {targetFps}fps");
            }
            reason = string.Join("；", parts);
            notice = relay
                ? $"中继链路强制上限 {RelayMaxWidth}×{RelayMaxHeight}@{RelayMaxFps}：{reason}（显式降级，非静默）；初始码率 {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps（自适应 {RelayAdaptiveBitrateController.RelayMinBitrateKbps}-{RelayAdaptiveBitrateController.RelayMaxBitrateKbps} kbps，优先保帧率与可用性）"
                : $"链路上限 {maxW}×{maxH}@{maxFps}：{reason}（显式降级，非静默）";
        }
        else if (relay)
        {
            notice = $"中继链路上限 {RelayMaxWidth}×{RelayMaxHeight}@{RelayMaxFps}：当前 {targetW}×{targetH}@{targetFps}；初始码率 {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps（自适应 {RelayAdaptiveBitrateController.RelayMinBitrateKbps}-{RelayAdaptiveBitrateController.RelayMaxBitrateKbps} kbps，优先保帧率与可用性）";
        }

        int initialBitrate = relay
            ? RelayAdaptiveBitrateController.RelayInitialBitrateKbps
            : Math.Max(1000, hostConfiguredBitrateKbps <= 0 ? 20_000 : hostConfiguredBitrateKbps);
        return new VideoStreamPolicy
        {
            Path = normalized,
            IsRelay = relay,
            SourceWidth = srcW,
            SourceHeight = srcH,
            SourceFps = srcFps,
            RequestedWidth = reqW,
            RequestedHeight = reqH,
            RequestedFps = reqFps,
            MaxWidth = maxW,
            MaxHeight = maxH,
            MaxFps = maxFps,
            TargetWidth = targetW,
            TargetHeight = targetH,
            TargetFps = targetFps,
            InitialBitrateKbps = initialBitrate,
            CurrentBitrateKbps = initialBitrate,
            MinBitrateKbps = relay ? RelayAdaptiveBitrateController.RelayMinBitrateKbps : initialBitrate,
            MaxBitrateKbps = relay ? RelayAdaptiveBitrateController.RelayMaxBitrateKbps : initialBitrate,
            Adaptive = relay,
            Degraded = degraded,
            DegradeReason = reason,
            Notice = notice,
        };
    }

    public VideoStreamPolicy WithAdaptive(int bitrateKbps, int fps, string? reason = null, int scalePercent = 100)
    {
        int clampedBitrate = Math.Clamp(bitrateKbps, MinBitrateKbps, MaxBitrateKbps);
        int clampedFps = Math.Clamp(fps, 1, MaxFps);
        int clampedScale = Math.Clamp(scalePercent, RelayAdaptiveBitrateController.RelayMinScalePercent, 100);
        bool fpsChanged = clampedFps != TargetFps;
        (int baseW, int baseH) = FitWithin(SourceWidth, SourceHeight, MaxWidth, MaxHeight);
        int scaledW = Math.Max(2, (int)Math.Round(baseW * clampedScale / 100.0)) & ~1;
        int scaledH = Math.Max(2, (int)Math.Round(baseH * clampedScale / 100.0)) & ~1;
        scaledW = Math.Min(MaxWidth & ~1, Math.Max(2, scaledW));
        scaledH = Math.Min(MaxHeight & ~1, Math.Max(2, scaledH));
        bool resChanged = scaledW != TargetWidth || scaledH != TargetHeight;
        return this with
        {
            TargetWidth = scaledW,
            TargetHeight = scaledH,
            CurrentBitrateKbps = clampedBitrate,
            TargetFps = clampedFps,
            Degraded = Degraded || fpsChanged || resChanged,
            DegradeReason = string.IsNullOrEmpty(reason) ? DegradeReason : (string.IsNullOrEmpty(DegradeReason) ? reason : DegradeReason + "；" + reason),
            Notice = $"中继链路上限 {RelayMaxWidth}×{RelayMaxHeight}@{RelayMaxFps}：实际 {scaledW}×{scaledH}@{clampedFps}（缩放 {clampedScale}%）；当前码率 {clampedBitrate} kbps（自适应 {MinBitrateKbps}-{MaxBitrateKbps} kbps）" +
                     ((Degraded || fpsChanged || resChanged) ? " · 已降级" : string.Empty) +
                     (string.IsNullOrEmpty(reason) ? string.Empty : $"，{reason}"),
        };
    }

    public VideoStreamPolicy WithSource(int sourceWidth, int sourceHeight, int sourceFps, int hostConfiguredBitrateKbps)
    {
        VideoStreamPolicy fresh = Resolve(Path, sourceWidth, sourceHeight, sourceFps, RequestedWidth, RequestedHeight, RequestedFps, hostConfiguredBitrateKbps);
        // 保留当前自适应码率与帧率（显示分辨率变化时按新源尺寸重新适配，但沿用已协商码率/上限）
        return fresh with
        {
            CurrentBitrateKbps = Math.Clamp(CurrentBitrateKbps, fresh.MinBitrateKbps, fresh.MaxBitrateKbps),
            TargetFps = Math.Min(fresh.TargetFps, TargetFps),
        };
    }

    public static DisplayModeResolution ResolveDisplayMode(string? path, int requestWidth, int requestHeight, int? requestHz, int currentHz = 60)
    {
        string normalized = NormalizePath(path);
        bool relay = normalized == "relay";
        int maxW = relay ? RelayMaxWidth : DirectMaxWidth;
        int maxH = relay ? RelayMaxHeight : DirectMaxHeight;
        bool is4K = requestWidth > RelayMaxWidth || requestHeight > RelayMaxHeight;
        int maxHz = relay ? RelayMaxFps : (is4K ? Direct4KMaxFps : DirectSmallMaxFps);
        int hz = requestHz is > 0 ? requestHz.Value : (currentHz > 0 ? currentHz : 60);
        bool degraded = false;
        var parts = new List<string>();
        int appliedW = requestWidth;
        int appliedH = requestHeight;
        if (appliedW > maxW || appliedH > maxH)
        {
            (appliedW, appliedH) = FitWithin(appliedW, appliedH, maxW, maxH);
            degraded = true;
            parts.Add($"分辨率 {requestWidth}×{requestHeight} 超过上限 {maxW}×{maxH}，已降级为 {appliedW}×{appliedH}");
        }
        else
        {
            appliedW &= ~1;
            appliedH &= ~1;
        }
        if (hz > maxHz)
        {
            hz = maxHz;
            degraded = true;
            parts.Add($"刷新率 {requestHz ?? currentHz}fps 超过上限 {maxHz}fps，已降级为 {hz}fps");
        }
        string? notice = degraded
            ? (relay
                ? $"中继链路强制上限 {RelayMaxWidth}×{RelayMaxHeight}@{RelayMaxFps}：{string.Join("；", parts)}（显式降级，非静默）"
                : $"链路上限 {maxW}×{maxH}@{maxHz}：{string.Join("；", parts)}（显式降级，非静默）")
            : null;
        return new DisplayModeResolution(appliedW, appliedH, hz, degraded, notice);
    }

    public static string FormatSummary(VideoStreamPolicy p) =>
        $"{p.Path} · {p.TargetWidth}×{p.TargetHeight}@{p.TargetFps} · {p.CurrentBitrateKbps} kbps{(p.Adaptive ? " 自适应" : "")}{(p.Degraded ? " · 已降级" : "")}";
}
