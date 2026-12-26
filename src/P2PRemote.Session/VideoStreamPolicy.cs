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
/// 中继低带宽自适应码率/画质控制器（Host 视频发送侧，依据真实公网中继实测约 100 kbps 调整）：
/// 初始 100 kbps、最低 64 kbps、最高 800 kbps；拥塞时先降码率（*0.7，最低 64k），
/// 码率到底仍拥塞时降帧率（60→30→15→10→5），仍拥塞时降分辨率缩放（100%→75%→50%→25%）；
/// 连续 5s 健康（RTT<200ms、重传率<1%、发送背压<100ms）后每 5s 上探 +50 kbps（最高 800 kbps）。
/// 每次判定输出可读日志原因；所有变更立即作用于 Host 编码器并下发 video.policy。
/// </summary>
public sealed class RelayAdaptiveBitrateController
{
    public const int RelayInitialBitrateKbps = 100;
    public const int RelayMinBitrateKbps = 64;
    public const int RelayMaxBitrateKbps = 800;
    public const int RelayMinFps = 5;
    public const int RelayMaxFpsCap = 60;
    public const int RelayInitialFps = 15;
    private static readonly int[] FpsLadder = [5, 10, 15, 30, 60];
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
    public const int RelayMinScalePercent = 25;
    public const int ResolutionDownStepPercent = 25;

    private double _stableSeconds;
    private DateTimeOffset? _lastChange;

    public RelayAdaptiveBitrateController(int initialBitrateKbps = RelayInitialBitrateKbps, int initialFps = RelayInitialFps)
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
                int next = Math.Max(RelayMinBitrateKbps, (int)Math.Round(CurrentBitrateKbps * DownScaleFactor));
                if (next >= CurrentBitrateKbps)
                {
                    next = Math.Max(RelayMinBitrateKbps, CurrentBitrateKbps - 8);
                }
                int old = CurrentBitrateKbps;
                CurrentBitrateKbps = next;
                _lastChange = sample.Timestamp;
                return new AdaptiveDecision(true, CurrentBitrateKbps, CurrentFps, true, false, true,
                    $"relay congestion({detail}) -> bitrate {old}->{CurrentBitrateKbps}kbps (-30%)", ScalePercent: CurrentScalePercent);
            }
            if (CurrentFps > RelayMinFps)
            {
                int nextFps = NextLowerFps(CurrentFps);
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

    public static int NextLowerFps(int currentFps)
    {
        int next = RelayMinFps;
        foreach (int candidate in FpsLadder)
        {
            if (candidate < currentFps)
            {
                next = candidate;
            }
        }
        return next;
    }

    private AdaptiveDecision NoChange(string reason) => new(false, CurrentBitrateKbps, CurrentFps, false, false, false, reason, ScalePercent: CurrentScalePercent);
}

/// <summary>
/// 视频流路径策略（D 中继低带宽策略）：
/// - Relay：绝对上限 2560×1600@60；按真实公网中继约 100 kbps 实测采用低带宽初始档 1280×720@15、初始 100 kbps、
///   自适应 64–800 kbps（帧率 15→10→5，分辨率缩放 100%→75%→50%→25%），首帧小关键帧 + 显式降级提示；
/// - Direct/LAN：保持 4K60（上限 3840×2160@60；更小分辨率允许最高 120fps），使用 Host 配置码率；
/// - 请求超过上限/中继低带宽档时生成显式降级原因与提示（不静默），供 hello/video.policy 回执与 UI 展示。
/// </summary>
public sealed record VideoStreamPolicy
{
    public const int RelayMaxWidth = 2560;
    public const int RelayMaxHeight = 1600;
    public const int RelayMaxFps = 60;
    public const int RelayInitialWidth = 1280;
    public const int RelayInitialHeight = 720;
    public const int RelayInitialFps = RelayAdaptiveBitrateController.RelayInitialFps;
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

    public static bool IsRelayPath(string? path) => NormalizePath(path) == "relay";

    public static string NormalizePath(string? path)
    {
        string p = (path ?? string.Empty).Trim().ToLowerInvariant();
        if (p.Length == 0 || p == "unknown")
        {
            return "unknown";
        }
        if (p == "relay" || p.EndsWith("/relay", StringComparison.Ordinal) || p.Contains("relay", StringComparison.Ordinal))
        {
            return "relay";
        }
        if (p == "lan" || p == "landirect" || p.EndsWith(" direct", StringComparison.Ordinal) && p.StartsWith("lan", StringComparison.Ordinal))
        {
            return "lan";
        }
        if (p == "direct" || p == "wandirect" || p.Contains("direct", StringComparison.Ordinal))
        {
            return "direct";
        }
        // P1-08：未知路径不按直连处理（由 Resolve 保守按中继上限）
        return "unknown";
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
        // P1-08：unknown 路径 fail-closed，按中继保守上限（不按直连 4K/20Mbps）
        bool unknownPath = normalized == "unknown";
        bool relay = normalized == "relay" || unknownPath;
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

        // P1-08：请求分辨率参与目标尺寸计算（在路径上限内按请求盒等比适配源）
        // BLK-03：中继低带宽档进一步限制初始目标为 ≤1280×720@15，避免 ~100 kbps 下首个关键帧过大导致首帧等待超时
        int boxW = reqW > 0 ? reqW : maxW;
        int boxH = reqH > 0 ? reqH : maxH;
        int limitW = Math.Min(maxW, boxW);
        int limitH = Math.Min(maxH, boxH);
        if (relay)
        {
            limitW = Math.Min(limitW, RelayInitialWidth);
            limitH = Math.Min(limitH, RelayInitialHeight);
        }
        (int targetW, int targetH) = FitWithin(srcW, srcH, limitW, limitH);
        int desiredFps = reqFps > 0 ? reqFps : srcFps;
        int initialFpsCap = relay ? Math.Min(RelayInitialFps, maxFps) : maxFps;
        int targetFps = Math.Max(1, Math.Min(Math.Min(srcFps, desiredFps), initialFpsCap));

        bool requestExceedsCap = reqW > maxW || reqH > maxH || desiredFps > maxFps;
        bool degraded = relay || requestExceedsCap || unknownPath;
        string? reason = null;
        string? notice = null;
        if (relay)
        {
            var parts = new List<string>();
            if (unknownPath)
            {
                parts.Add("链路路径未知，按中继保守策略 fail-closed");
            }
            parts.Add($"中继低带宽档初始 {targetW}×{targetH}@{targetFps}（上限 {maxW}×{maxH}@{maxFps}，实测约 100 kbps）");
            if (reqW > maxW || reqH > maxH)
            {
                parts.Add($"分辨率请求 {reqW}×{reqH}（源 {srcW}×{srcH}）超过上限 {maxW}×{maxH}");
            }
            else if (reqW > RelayInitialWidth || reqH > RelayInitialHeight)
            {
                parts.Add($"分辨率请求 {reqW}×{reqH}（源 {srcW}×{srcH}）按低带宽档初始限制为 {targetW}×{targetH}");
            }
            if (desiredFps > maxFps)
            {
                parts.Add($"帧率请求 {desiredFps}fps 超过上限 {maxFps}fps（低带宽档初始限制为 {targetFps}fps）");
            }
            else if (desiredFps > RelayInitialFps)
            {
                parts.Add($"帧率请求 {desiredFps}fps 按低带宽档初始限制为 {targetFps}fps");
            }
            reason = string.Join("；", parts);
            notice = $"中继低带宽档：初始 {targetW}×{targetH}@{targetFps} / {RelayAdaptiveBitrateController.RelayInitialBitrateKbps} kbps（自适应 {RelayAdaptiveBitrateController.RelayMinBitrateKbps}-{RelayAdaptiveBitrateController.RelayMaxBitrateKbps} kbps，帧率最低 {RelayAdaptiveBitrateController.RelayMinFps}fps，缩放最低 {RelayAdaptiveBitrateController.RelayMinScalePercent}%）；上限 {maxW}×{maxH}@{maxFps}；{reason}（显式降级，非静默）";
        }
        else if (degraded)
        {
            var parts = new List<string>();
            if (reqW > maxW || reqH > maxH)
            {
                parts.Add($"分辨率 {reqW}×{reqH}（源 {srcW}×{srcH}）超过上限 {maxW}×{maxH}，已降级为 {targetW}×{targetH}");
            }
            if (desiredFps > maxFps)
            {
                parts.Add($"帧率 {desiredFps}fps 超过上限 {maxFps}fps，已降级为 {targetFps}fps");
            }
            if (parts.Count == 0)
            {
                parts.Add($"目标 {targetW}×{targetH}@{targetFps} 受路径策略约束");
            }
            reason = string.Join("；", parts);
            notice = $"链路上限 {maxW}×{maxH}@{maxFps}：{reason}（显式降级，非静默）";
        }
        else if (targetW != srcW || targetH != srcH || targetFps != srcFps)
        {
            notice = $"按请求分辨率输出 {targetW}×{targetH}@{targetFps}（源 {srcW}×{srcH}@{srcFps}）";
        }

        int initialBitrate = relay
            ? RelayAdaptiveBitrateController.RelayInitialBitrateKbps
            : Math.Max(1000, hostConfiguredBitrateKbps <= 0 ? 20_000 : hostConfiguredBitrateKbps);
        return new VideoStreamPolicy
        {
            Path = normalized == "unknown" ? "relay" : normalized,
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
        int baseMaxW = IsRelay ? Math.Min(MaxWidth, RelayInitialWidth) : MaxWidth;
        int baseMaxH = IsRelay ? Math.Min(MaxHeight, RelayInitialHeight) : MaxHeight;
        (int baseW, int baseH) = FitWithin(SourceWidth, SourceHeight, baseMaxW, baseMaxH);
        int scaledW = Math.Max(2, (int)Math.Round(baseW * clampedScale / 100.0)) & ~1;
        int scaledH = Math.Max(2, (int)Math.Round(baseH * clampedScale / 100.0)) & ~1;
        scaledW = Math.Min(baseMaxW & ~1, Math.Max(2, scaledW));
        scaledH = Math.Min(baseMaxH & ~1, Math.Max(2, scaledH));
        bool resChanged = scaledW != TargetWidth || scaledH != TargetHeight;
        return this with
        {
            TargetWidth = scaledW,
            TargetHeight = scaledH,
            CurrentBitrateKbps = clampedBitrate,
            TargetFps = clampedFps,
            Degraded = Degraded || fpsChanged || resChanged,
            DegradeReason = string.IsNullOrEmpty(reason) ? DegradeReason : (string.IsNullOrEmpty(DegradeReason) ? reason : DegradeReason + "；" + reason),
            Notice = (IsRelay ? "中继低带宽档" : "链路策略") +
                     $"（上限 {(IsRelay ? RelayMaxWidth : MaxWidth)}×{(IsRelay ? RelayMaxHeight : MaxHeight)}@{(IsRelay ? RelayMaxFps : MaxFps)}）：实际 {scaledW}×{scaledH}@{clampedFps}（初始基准 {baseW}×{baseH} 缩放 {clampedScale}%）；当前码率 {clampedBitrate} kbps（自适应 {MinBitrateKbps}-{MaxBitrateKbps} kbps，最低 {RelayAdaptiveBitrateController.RelayMinScalePercent}%/{RelayAdaptiveBitrateController.RelayMinFps}fps）" +
                     ((Degraded || fpsChanged || resChanged) ? " · 已降级" : string.Empty) +
                     (string.IsNullOrEmpty(reason) ? string.Empty : $"，{reason}"),
        };
    }

    public VideoStreamPolicy WithSource(int sourceWidth, int sourceHeight, int sourceFps, int hostConfiguredBitrateKbps)
    {
        VideoStreamPolicy fresh = Resolve(Path, sourceWidth, sourceHeight, sourceFps, RequestedWidth, RequestedHeight, RequestedFps, hostConfiguredBitrateKbps);
        // 保留当前自适应码率与帧率，并合并降级标记/原因（P2-04：不丢降级状态）
        return fresh with
        {
            CurrentBitrateKbps = Math.Clamp(CurrentBitrateKbps, fresh.MinBitrateKbps, fresh.MaxBitrateKbps),
            TargetFps = Math.Min(fresh.TargetFps, TargetFps),
            Degraded = fresh.Degraded || Degraded,
            DegradeReason = string.Join("；", new[] { DegradeReason, fresh.DegradeReason }.Where(x => !string.IsNullOrEmpty(x))),
        };
    }

    public static DisplayModeResolution ResolveDisplayMode(string? path, int requestWidth, int requestHeight, int? requestHz, int currentHz = 60)
    {
        string normalized = NormalizePath(path);
        bool unknownPath = normalized == "unknown";
        bool relay = normalized == "relay" || unknownPath;
        int maxW = relay ? RelayMaxWidth : DirectMaxWidth;
        int maxH = relay ? RelayMaxHeight : DirectMaxHeight;
        bool is4K = requestWidth > RelayMaxWidth || requestHeight > RelayMaxHeight;
        int maxHz = relay ? RelayMaxFps : (is4K ? Direct4KMaxFps : DirectSmallMaxFps);
        int hz = requestHz is > 0 ? requestHz.Value : (currentHz > 0 ? currentHz : 60);
        bool degraded = false;
        var parts = new List<string>();
        if (unknownPath)
        {
            degraded = true;
            parts.Add("链路路径未知，按中继保守策略 fail-closed");
        }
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
