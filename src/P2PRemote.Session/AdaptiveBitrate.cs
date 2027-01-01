using System.Diagnostics;
using P2PRemote.Video;

namespace P2PRemote.Session;

/// <summary>
/// 主机端拥塞自适应码率（发送等待时间驱动，无需协议改动）：
/// 视频与输入共用一条 ARQ 连接，固定高码率在低带宽跨网链路上会让视频分片垄断
/// 拥塞窗口，输入事件在视频队列后面排队——表现为"画面卡、操作延迟"。
/// 发送等待时间是链路拥塞最直接的信号：
/// - 连续多帧发送耗时超过帧预算的一半 → 判定拥塞 → 降一档码率（编码器热重配）；
/// - 持续轻负载 → 逐步回升一档，上限为会话初始码率所在档位；
/// - 调整经 IVideoSessionRenegotiation 热重配（本地模式支持），带防抖与最小间隔。
/// </summary>
internal sealed class AdaptiveBitrateController
{
    private static readonly int[] LadderKbps = { 20_000, 13_000, 8_500, 5_500, 3_500, 2_200, 1_500 };
    private const int CongestFramesToDrop = 8;      // 连续拥塞帧数阈值
    private const double CongestRatio = 0.55;       // 发送等待 > 帧预算 55% 记拥塞帧
    private const double IdleRatio = 0.15;          // 发送等待 < 帧预算 15% 记空闲帧
    private const int IdleMsToRaise = 12_000;       // 持续空闲时长后回升
    private const int MinChangeIntervalMs = 4_000;  // 两次调整最小间隔（防抖）

    private readonly Action<string>? _log;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly object _gate = new();
    private int _ladderIndex;          // 当前档位（0=最高）
    private int _congestStreak;
    private long _idleSinceMs = -1;
    private long _lastChangeMs = long.MinValue / 4;
    private bool _applying;

    public AdaptiveBitrateController(int initialKbps, Action<string>? log)
    {
        _log = log;
        _ladderIndex = 0;
        for (int i = 0; i < LadderKbps.Length; i++)
        {
            if (LadderKbps[i] <= initialKbps)
            {
                _ladderIndex = i;
                break;
            }
            if (i == LadderKbps.Length - 1)
            {
                _ladderIndex = initialKbps < LadderKbps[^1] ? LadderKbps.Length - 1 : 0;
            }
        }
    }

    /// <summary>每帧发送完成后调用。sendWaitMs 为该帧 SendAsync 的等待耗时。</summary>
    public void OnFrameSent(
        double sendWaitMs,
        double frameBudgetMs,
        IVideoSessionRenegotiation? renegotiable,
        CancellationToken ct)
    {
        if (renegotiable is null || frameBudgetMs <= 0)
        {
            return;
        }

        int targetKbps = 0;
        string reason = "";
        lock (_gate)
        {
            long nowMs = _sw.ElapsedMilliseconds;
            if (_applying || nowMs - _lastChangeMs < MinChangeIntervalMs)
            {
                // 调整进行中/防抖窗口内只累积统计
                Accumulate(sendWaitMs, frameBudgetMs, nowMs, ref targetKbps, ref reason);
                return;
            }
            Accumulate(sendWaitMs, frameBudgetMs, nowMs, ref targetKbps, ref reason);
        }
        if (targetKbps > 0)
        {
            _ = ApplyAsync(renegotiable, targetKbps, reason, ct);
        }
    }

    private void Accumulate(double sendWaitMs, double frameBudgetMs, long nowMs, ref int targetKbps, ref string reason)
    {
        if (sendWaitMs > frameBudgetMs * CongestRatio)
        {
            _congestStreak++;
            _idleSinceMs = -1;
            if (_congestStreak >= CongestFramesToDrop && _ladderIndex < LadderKbps.Length - 1)
            {
                _ladderIndex++;
                targetKbps = LadderKbps[_ladderIndex];
                reason = $"链路拥塞（发送等待 {sendWaitMs:F0}ms，帧预算 {frameBudgetMs:F0}ms），降码率";
                _congestStreak = 0;
                _lastChangeMs = nowMs;
                _applying = true;
                _idleSinceMs = -1;
            }
            return;
        }

        _congestStreak = 0;
        if (sendWaitMs < frameBudgetMs * IdleRatio)
        {
            if (_idleSinceMs < 0)
            {
                _idleSinceMs = nowMs;
            }
            else if (nowMs - _idleSinceMs >= IdleMsToRaise && _ladderIndex > 0)
            {
                _ladderIndex--;
                targetKbps = LadderKbps[_ladderIndex];
                reason = "链路持续轻负载，回升码率";
                _idleSinceMs = -1;
                _lastChangeMs = nowMs;
                _applying = true;
            }
        }
        else
        {
            _idleSinceMs = -1;
        }
    }

    private async Task ApplyAsync(IVideoSessionRenegotiation renegotiable, int kbps, string reason, CancellationToken ct)
    {
        try
        {
            VideoRenegotiateResult result = await renegotiable
                .RenegotiateAsync(new VideoRenegotiateRequest(null, kbps), CancellationToken.None)
                .ConfigureAwait(false);
            if (result.Ok)
            {
                _log?.Invoke($"[host] 自适应码率：{reason} → {kbps / 1000.0:F1} Mbps" +
                             (result.AppliedBitrateKbps is int ab && ab != kbps ? $"（实际生效 {ab / 1000.0:F1} Mbps）" : ""));
            }
            else
            {
                _log?.Invoke($"[host] 自适应码率调整失败（{result.Error}），保持原码率");
                lock (_gate)
                {
                    // 回退档位，避免下次重复请求失败档
                    _ladderIndex = Math.Max(0, _ladderIndex - 1);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] 自适应码率调整异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _applying = false;
            }
        }
    }
}
