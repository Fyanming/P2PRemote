using System.Text;
using P2PRemote.Agent;
using P2PRemote.Host;
using P2PRemote.Session.Security;

namespace P2PRemote.AgentIT;

/// <summary>审计 HMAC-SHA256 哈希链：写入字段、验证工具、内容篡改/删除/尾部截断/检查点篡改/旧格式检测。</summary>
internal static class AuditChainTests
{
    private static string FreshDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2prm-chain-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string AuditFile(string dir, string pattern) =>
        Directory.EnumerateFiles(dir, pattern).Where(f => !AuditChain.IsExportFile(f)).OrderBy(f => f).Last();

    public static Task RunAsync(Action<string, bool, string?> check)
    {
        // 1) Host + Controller 正常链写入与校验
        string hostDir = FreshDir("host");
        string ctrlDir = FreshDir("ctrl");
        try
        {
            var host = new HostAuditLog(hostDir);
            var ctrl = new ControllerAuditSink(ctrlDir);
            for (int i = 1; i <= 5; i++)
            {
                host.Write("exec_requested", e =>
                {
                    e.JobId = "job_" + i;
                    e.SessionId = "ses_x";
                    e.Command = "echo hi " + i;
                    e.RiskLevel = "normal";
                });
                ctrl.Write("job_state", "ses_x", "job_" + i, "222222222", "ha_x", new Dictionary<string, object?> { ["state"] = "running", ["n"] = i });
            }
            HostAuditLogWriteExtra(host);
            AuditVerificationResult hostRes = AuditChain.VerifyDirectory(hostDir, "agent-host-*.jsonl", "host");
            AuditVerificationResult ctrlRes = AuditChain.VerifyDirectory(ctrlDir, "agent-controller-*.jsonl", "controller");
            string hostLines = string.Join("\n", File.ReadAllLines(AuditFile(hostDir, "agent-host-*.jsonl")).Where(l => l.Contains("echo hi 1") || l.Contains("echo hi 2")));
            string firstLine = File.ReadAllLines(AuditFile(hostDir, "agent-host-*.jsonl"))[0];
            string secondLine = File.ReadAllLines(AuditFile(hostDir, "agent-host-*.jsonl"))[1];
            string firstHash = System.Text.Json.JsonDocument.Parse(firstLine).RootElement.GetProperty("hash").GetString() ?? "";
            string secondPrev = System.Text.Json.JsonDocument.Parse(secondLine).RootElement.GetProperty("prevHash").GetString() ?? "";
            bool fieldsOk = firstLine.Contains("\"seq\":1") && firstLine.Contains(AuditChain.GenesisPrevHash) &&
                            firstLine.Contains("\"alg\":\"HMAC-SHA256\"") && firstHash.Length == 64 && secondPrev == firstHash &&
                            File.Exists(AuditChain.KeyPath(hostDir, "host")) && File.Exists(AuditChain.CheckpointPath(hostDir, "host"));
            check("audit-chain-write-and-verify", hostRes.Ok && ctrlRes.Ok && hostRes.EntriesChecked >= 6 && ctrlRes.EntriesChecked == 5 && fieldsOk,
                $"host={hostRes.Ok}/{hostRes.EntriesChecked} ctrl={ctrlRes.Ok}/{ctrlRes.EntriesChecked} fields={fieldsOk} err={hostRes.Error}");

            // 2) 内容篡改（修改 command）→ HMAC 校验失败
            string hostFile = AuditFile(hostDir, "agent-host-*.jsonl");
            string[] originalLines = File.ReadAllLines(hostFile);
            string[] lines = originalLines.ToArray();
            int tamperIdx = Array.FindIndex(lines, l => l.Contains("echo hi 3"));
            string originalTampered = lines[tamperIdx];
            lines[tamperIdx] = originalTampered.Replace("echo hi 3", "echo TAMPERED");
            File.WriteAllLines(hostFile, lines);
            AuditVerificationResult tamperRes = AuditChain.VerifyDirectory(hostDir, "agent-host-*.jsonl", "host");
            check("audit-chain-detects-content-tamper", !tamperRes.Ok && tamperRes.Errors.Any(e => e.Contains("HMAC", StringComparison.Ordinal)),
                $"ok={tamperRes.Ok} err={tamperRes.Error} details={string.Join("; ", tamperRes.Errors.Take(2))}");

            // 3) 删除中间行 → seq/prevHash 断裂
            lines = originalLines.ToArray();
            var withoutMiddle = lines.Where((_, idx) => idx != 2).ToArray();
            File.WriteAllLines(hostFile, withoutMiddle);
            AuditVerificationResult deleteMidRes = AuditChain.VerifyDirectory(hostDir, "agent-host-*.jsonl", "host");
            check("audit-chain-detects-deleted-middle", !deleteMidRes.Ok,
                $"ok={deleteMidRes.Ok} err={deleteMidRes.Error}");

            // 4) 尾部截断（删除最后一行但不更新检查点）→ 检查点不匹配
            File.WriteAllLines(hostFile, originalLines.Take(originalLines.Length - 1));
            AuditVerificationResult truncRes = AuditChain.VerifyDirectory(hostDir, "agent-host-*.jsonl", "host");
            check("audit-chain-detects-tail-truncation", !truncRes.Ok && truncRes.Errors.Any(e => e.Contains("检查点", StringComparison.Ordinal)),
                $"ok={truncRes.Ok} err={truncRes.Error} details={string.Join("; ", truncRes.Errors.Take(2))}");

            // 5) 检查点篡改（改 seq/hash 不改 HMAC）→ 检查点 HMAC 失败
            File.WriteAllLines(hostFile, originalLines);
            string cpPath = AuditChain.CheckpointPath(hostDir, "host");
            string cpJson = File.ReadAllText(cpPath);
            var cpNode = System.Text.Json.Nodes.JsonNode.Parse(cpJson)!.AsObject();
            cpNode["seq"] = 9;
            File.WriteAllText(cpPath, cpNode.ToJsonString());
            AuditVerificationResult cpRes = AuditChain.VerifyDirectory(hostDir, "agent-host-*.jsonl", "host");
            check("audit-chain-detects-checkpoint-tamper", !cpRes.Ok && cpRes.Errors.Any(e => e.Contains("检查点", StringComparison.Ordinal)),
                $"ok={cpRes.Ok} err={cpRes.Error}");
        }
        finally
        {
            try { Directory.Delete(hostDir, true); Directory.Delete(ctrlDir, true); } catch { }
        }

        // 6) 旧格式/无链字段 → 明确失败（不误报通过）
        string legacyDir = FreshDir("legacy");
        try
        {
            AuditChain.LoadOrCreateKey(legacyDir, "host");
            File.WriteAllText(Path.Combine(legacyDir, "agent-host-202612.jsonl"),
                "{\"ts\":\"2026-12-26T00:00:00.000Z\",\"event\":\"session_open\",\"hostAuditId\":\"ha_legacy\"}\n", Encoding.UTF8);
            AuditVerificationResult legacyRes = AuditChain.VerifyDirectory(legacyDir, "agent-host-*.jsonl", "host");
            check("audit-chain-rejects-legacy-format", !legacyRes.Ok && legacyRes.Error == "LEGACY_OR_MALFORMED",
                $"ok={legacyRes.Ok} err={legacyRes.Error} details={string.Join("; ", legacyRes.Errors.Take(2))}");
        }
        finally
        {
            try { Directory.Delete(legacyDir, true); } catch { }
        }

        // 7) 密钥不匹配/缺失 → KEY_MISSING_OR_INVALID
        string noKeyDir = FreshDir("nokey");
        try
        {
            new HostAuditLog(noKeyDir).Write("session_open", e => e.SessionId = "ses_nokey");
            File.Delete(AuditChain.KeyPath(noKeyDir, "host"));
            AuditVerificationResult noKeyRes = AuditChain.VerifyDirectory(noKeyDir, "agent-host-*.jsonl", "host");
            check("audit-chain-missing-key-fails", !noKeyRes.Ok && noKeyRes.Error == "KEY_MISSING_OR_INVALID",
                $"ok={noKeyRes.Ok} err={noKeyRes.Error}");
        }
        finally
        {
            try { Directory.Delete(noKeyDir, true); } catch { }
        }
        return Task.CompletedTask;
    }

    private static void HostAuditLogWriteExtra(HostAuditLog host)
    {
        host.Write("session_open", e =>
        {
            e.SessionId = "ses_x";
            e.Detail = new Dictionary<string, object?> { ["accepted"] = true, ["nested"] = new Dictionary<string, object?> { ["b"] = 2, ["a"] = 1 } };
        });
    }
}
