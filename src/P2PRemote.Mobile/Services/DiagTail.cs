using System.Text.Json;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.Mobile.Services;

/// <summary>
/// 读取诊断日志尾部（JSONL，写入侧已脱敏）并提取人话摘要：
/// 网络绑定、本机 NAT 映射、目标地址、打洞探测结果、回退原因——
/// 一眼判断"手机走的是 Wi-Fi 还是蜂窝 / 探测是否命中 / host 是否到场"。
/// </summary>
public static class DiagTail
{
    public static string LoadTail(int maxLines = 80)
    {
        var lines = ReadLines(maxLines);
        return lines.Count == 0 ? "(暂无诊断日志)" : string.Join("\n", lines);
    }

    /// <summary>从诊断尾部提取关键事件，生成可读摘要（供失败面板置顶显示）。</summary>
    public static string Summarize(int maxLines = 120)
    {
        var lines = ReadLines(maxLines);
        if (lines.Count == 0)
        {
            return "(暂无诊断日志)";
        }

        string? bind = null, observed = null, peer = null, relay = null,
                probe = null, fallback = null, profile = null, legacyOverride = null;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string ev = GetStr(root, "event") ?? "";
                switch (ev)
                {
                    case "network_bind":
                        bool validated = GetBool(root, "validated");
                        bind = $"{GetStr(root, "network")}（UDP 实测可达{(!validated ? "，系统未标 Validated（强制门户类 Wi-Fi 属正常）" : "")}）";
                        break;
                    case "network_bind_skipped":
                        bind = $"未绑定 Wi-Fi（{GetStr(root, "reason")}），走系统默认网络";
                        break;
                    case "network_bind_error":
                        bind = $"绑定异常: {GetStr(root, "message")}";
                        break;
                    case "punch_registered":
                        observed = GetStr(root, "observed");
                        break;
                    case "punch_offer_apply":
                        peer = GetStr(root, "peer-endpoint") ?? GetStr(root, "peer_endpoint");
                        relay = GetStr(root, "relay-endpoint") ?? GetStr(root, "relay_endpoint");
                        break;
                    case "punch_probe_result":
                        bool punched = GetBool(root, "punched");
                        int targets = GetInt(root, "probe-targets") ?? GetInt(root, "probe_targets") ?? 0;
                        int ms = GetInt(root, "elapsed-ms") ?? GetInt(root, "elapsed_ms") ?? 0;
                        probe = $"{(punched ? "成功 ✓" : "未命中")}（目标 {targets} 个，{ms / 1000.0:F1}s）";
                        break;
                    case "punch_relay_legacy_overridden":
                        legacyOverride = "服务器曾下发停用的旧中继地址（已自动纠正）";
                        break;
                    case "fallback_to_relay":
                        fallback = GetStr(root, "reason");
                        break;
                    case "connect_start":
                        profile = GetStr(root, "network-profile") ?? GetStr(root, "network_profile");
                        break;
                }
            }
            catch
            {
                // 非法行跳过
            }
        }

        var s = new List<string>();
        s.Add($"网络绑定: {bind ?? "（未记录）"}");
        if (profile is not null)
        {
            s.Add($"网络类型: {profile}");
        }
        if (observed is not null)
        {
            s.Add($"本机 NAT 映射（服务器观测）: {observed}");
        }
        if (peer is not null)
        {
            s.Add($"对端地址(offer): {peer}");
        }
        if (relay is not null)
        {
            s.Add($"中继地址(offer): {relay}");
        }
        if (probe is not null)
        {
            s.Add($"打洞探测: {probe}");
        }
        if (legacyOverride is not null)
        {
            s.Add(legacyOverride);
        }
        if (fallback is not null)
        {
            s.Add($"回退原因: {fallback}");
        }
        return string.Join("\n", s);
    }

    private static List<string> ReadLines(int maxLines)
    {
        try
        {
            string dir = DiagnosticLog.Directory;
            if (!Directory.Exists(dir))
            {
                return new List<string>();
            }
            var file = Directory.EnumerateFiles(dir, "p2premote-*.log")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();
            if (file is null)
            {
                return new List<string>();
            }
            var tail = new Queue<string>(maxLines);
            foreach (string line in File.ReadLines(file.FullName))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (tail.Count == maxLines)
                    {
                        tail.Dequeue();
                    }
                    tail.Enqueue(line);
                }
            }
            return tail.ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string? GetStr(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int? GetInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;
}
