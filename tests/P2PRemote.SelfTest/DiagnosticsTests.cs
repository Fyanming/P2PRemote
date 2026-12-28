using System.IO.Compression;
using System.Text;
using P2PRemote.Session;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.SelfTest;

internal static class DiagnosticsTests
{
    public static Task TestMasking()
    {
        Assert(DiagnosticMask.DeviceId("123456789") == "******789", "9 位设备码应保留后 3 位");
        Assert(DiagnosticMask.DeviceId("abc") == "***", "短设备码应全部脱敏");
        Assert(DiagnosticMask.DeviceId("") == "-", "空设备码占位错误");
        Assert(DiagnosticMask.Account("laofei") == "l***i", "账号应保留首尾");
        Assert(DiagnosticMask.Account("ab") == "a*", "短账号脱敏错误");
        Assert(DiagnosticMask.Account("a") == "*", "单字符账号脱敏错误");
        Assert(DiagnosticMask.Secret("anything") == DiagnosticMask.Redacted, "密钥应完全隐藏");
        Assert(DiagnosticMask.Secret("") == "-", "空密钥占位错误");

        string ticket = new('a', 64);
        string line = $"[host] 开始监听 设备=123456789 账号=laofei password=Pass#12345 token={ticket} device=123456789";
        string masked = DiagnosticMask.SanitizeLogLine(line);
        Assert(!masked.Contains("123456789", StringComparison.Ordinal) && masked.Contains("******789", StringComparison.Ordinal), "日志设备码未脱敏: " + masked);
        Assert(!masked.Contains("laofei", StringComparison.Ordinal) && masked.Contains("l***i", StringComparison.Ordinal), "日志账号未脱敏: " + masked);
        Assert(!masked.Contains("Pass#12345", StringComparison.Ordinal), "日志密码未脱敏: " + masked);
        Assert(!masked.Contains(ticket, StringComparison.Ordinal) && masked.Contains("<redacted>", StringComparison.Ordinal), "日志票据未脱敏: " + masked);
        Assert(DiagnosticCodes.FromException(new TimeoutException("等待中继会话就绪超时")) == DiagnosticCodes.RelayReadyTimeout, "中继超时错误码映射错误");
        Assert(DiagnosticCodes.FromException(new TimeoutException("等待打洞服务 registered 响应超时")) == DiagnosticCodes.PunchRegisterTimeout, "打洞超时错误码映射错误");
        return Task.CompletedTask;
    }

    public static async Task TestExporter()
    {
        string root = Path.Combine(Path.GetTempPath(), "p2p-diag-test-" + Guid.NewGuid().ToString("N")[..8]);
        string dataDir = Path.Combine(root, "data");
        string logsDir = Path.Combine(dataDir, "logs");
        string zipPath = Path.Combine(root, "out", "diag.zip");
        Directory.CreateDirectory(logsDir);
        try
        {
            string token64 = new('b', 64);
            string deviceSecret = "SuperSecretDevice#2026";
            string connectionPassword = "ConnPass#2026";
            string accountToken = new('c', 64);
            File.WriteAllText(Path.Combine(dataDir, "host.json"), $$"""
                {
                  "device_id": "123456789",
                  "device_secret": "{{deviceSecret}}",
                  "username": "laofei",
                  "account_token": "{{accountToken}}",
                  "connection_password": "{{connectionPassword}}",
                  "access_policy": "ask",
                  "lan_mode": "auto",
                  "lan_admission_policy": "same_account_and_device_code",
                  "lan_port": 47820
                }
                """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dataDir, "session.json"), $$"""
                { "Token": "{{token64}}", "Username": "laofei", "DeviceId": "123456789", "DeviceSecret": "{{deviceSecret}}", "Remember": true }
                """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dataDir, "settings.json"), """{ "LanMode": "on", "LanAdmissionPolicy": "same_account_only" }""", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dataDir, "lan_identity.json"), """{ "devices": { "123456789": "SEED_PRIVATE_KEY_DO_NOT_COLLECT" } }""", Encoding.UTF8);
            File.WriteAllText(Path.Combine(dataDir, "lan_trust.json"), """{ "keys": { "987654321": { "public_key": "UFVCTElD", "first_seen": 1 } } }""", Encoding.UTF8);
            File.WriteAllText(Path.Combine(logsDir, "p2premote-20261228.log"),
                $"[host] 收到入站连接 控制端=987654321 账号=laofei password={connectionPassword} token={token64}\n" +
                $"[negotiate] 打洞注册成功 observed=1.2.3.4:5678 device=123456789\n", Encoding.UTF8);

            DiagnosticsExportResult result = await DiagnosticsExporter.ExportAsync(new DiagnosticsExportOptions
            {
                OutputPath = zipPath,
                DataDirectory = dataDir,
                ConfigPath = Path.Combine(dataDir, "host.json"),
                LogDirectory = logsDir,
                AppVersion = "0.2.4-diag",
                Endpoints = new ServerEndpoints
                {
                    AuthHost = "127.0.0.1",
                    AuthPort = 9,
                    PunchHost = "127.0.0.1",
                    PunchPort = 9,
                    RelayHost = "127.0.0.1",
                    RelayPort = 9,
                },
            }).ConfigureAwait(false);

            Assert(File.Exists(zipPath), "诊断 zip 未生成");
            Assert(string.Equals(result.ZipPath, zipPath, StringComparison.Ordinal), "zip 路径不一致");
            Assert(result.Files.Any(f => f.RelativePath == "manifest.txt"), "缺少 manifest.txt");
            Assert(result.Files.Any(f => f.RelativePath == "summary.txt"), "缺少 summary.txt");
            Assert(result.Files.Any(f => f.RelativePath == "app/version.txt"), "缺少 app/version.txt");
            Assert(result.Files.Any(f => f.RelativePath == "config/host.json.masked.json"), "缺少脱敏 host.json");
            Assert(result.Files.Any(f => f.RelativePath.StartsWith("logs/", StringComparison.Ordinal)), "缺少脱敏日志");
            Assert(result.Files.Any(f => f.RelativePath == "network/interfaces.txt"), "缺少网络信息");
            Assert(result.Files.Any(f => f.RelativePath == "ports/udp-47820.txt"), "缺少端口信息");
            Assert(result.Files.Any(f => f.RelativePath == "connectivity/summary.txt"), "缺少连通性摘要");
            Assert(!result.Files.Any(f => f.RelativePath.Contains("lan_identity", StringComparison.OrdinalIgnoreCase)), "不应采集 lan_identity.json");

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            var content = new StringBuilder();
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                content.AppendLine(reader.ReadToEnd());
            }
            string all = content.ToString();
            Assert(!all.Contains(deviceSecret, StringComparison.Ordinal), "zip 泄漏 device_secret");
            Assert(!all.Contains(connectionPassword, StringComparison.Ordinal), "zip 泄漏连接密码");
            Assert(!all.Contains(accountToken, StringComparison.Ordinal), "zip 泄漏 account_token");
            Assert(!all.Contains(token64, StringComparison.Ordinal), "zip 泄漏登录 token/票据");
            Assert(!all.Contains("123456789", StringComparison.Ordinal), "zip 泄漏完整设备码");
            Assert(!all.Contains("987654321", StringComparison.Ordinal), "zip 泄漏对端设备码");
            Assert(!all.Contains("laofei", StringComparison.Ordinal), "zip 泄漏账号");
            Assert(!all.Contains("SEED_PRIVATE_KEY_DO_NOT_COLLECT", StringComparison.Ordinal), "zip 泄漏 LAN 私钥种子");
            Assert(all.Contains("******789", StringComparison.Ordinal), "zip 缺少脱敏后的设备码");
            Assert(all.Contains("l***i", StringComparison.Ordinal), "zip 缺少脱敏后的账号");
            Assert(all.Contains("<redacted>", StringComparison.Ordinal), "zip 缺少 <redacted>");
            Assert(all.Contains("app_version=0.2.4-diag", StringComparison.Ordinal), "版本标识未写入");
            Assert(all.Contains("0.2.4-diag", StringComparison.Ordinal), "manifest 版本缺失");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
