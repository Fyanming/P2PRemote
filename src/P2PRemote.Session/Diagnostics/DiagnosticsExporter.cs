using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using P2PRemote.Session.Host;
using P2PRemote.Session.Lan;

namespace P2PRemote.Session.Diagnostics;

public sealed class DiagnosticsExportOptions
{
    /// <summary>输出 zip 路径（.zip 结尾）或目录；为空时输出到当前用户桌面。</summary>
    public string? OutputPath { get; init; }

    /// <summary>数据目录，默认 %LocalAppData%\P2PRemote。</summary>
    public string? DataDirectory { get; init; }

    /// <summary>host 配置文件路径，默认 &lt;DataDirectory&gt;\host.json。</summary>
    public string? ConfigPath { get; init; }

    /// <summary>结构化日志目录，默认 &lt;DataDirectory&gt;\logs。</summary>
    public string? LogDirectory { get; init; }

    /// <summary>客户端版本标识（例如 0.2.4 或 0.2.4-diag）。</summary>
    public string? AppVersion { get; init; }

    public ServerEndpoints? Endpoints { get; init; }

    public Action<string>? OnProgress { get; init; }
}

public sealed record DiagnosticsExportedFile(string RelativePath, long Bytes);

public sealed class DiagnosticsExportResult
{
    public string ZipPath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public IReadOnlyList<DiagnosticsExportedFile> Files { get; init; } = Array.Empty<DiagnosticsExportedFile>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public bool HasAdminPrivileges { get; init; }
    public DateTimeOffset GeneratedAt { get; init; }

    public string ToDisplayText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"zip={ZipPath}");
        sb.AppendLine($"size_bytes={SizeBytes}");
        sb.AppendLine($"files={Files.Count}");
        sb.AppendLine($"admin={HasAdminPrivileges}");
        foreach (string warning in Warnings)
        {
            sb.AppendLine($"warning={warning}");
        }
        foreach (DiagnosticsExportedFile file in Files)
        {
            sb.AppendLine($"  {file.RelativePath} ({file.Bytes} bytes)");
        }
        return sb.ToString();
    }
}

/// <summary>
/// 诊断信息导出（供设置页按钮与 CLI --export-diagnostics 共用）：
/// 采集 App/Host 版本与进程、脱敏配置、脱敏日志（≤50MB）、网络配置、UDP 47820 监听与防火墙规则、
/// 到 Punch/Relay/Auth 的连通性；不含屏幕、剪贴板、文件内容与 lan_identity 私钥种子。打包 zip 并生成 manifest。
/// </summary>
public static class DiagnosticsExporter
{
    public const long MaxLogBytes = 50L * 1024 * 1024;
    private const int CommandTimeoutMs = 8000;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task<DiagnosticsExportResult> ExportAsync(DiagnosticsExportOptions? options = null, CancellationToken ct = default)
    {
        options ??= new DiagnosticsExportOptions();
        var collector = new Collector(options, ct);
        return await collector.RunAsync().ConfigureAwait(false);
    }

    private sealed class Collector
    {
        private readonly DiagnosticsExportOptions _options;
        private readonly CancellationToken _ct;
        private readonly List<string> _warnings = new();
        private readonly List<string> _summary = new();
        private readonly string _dataDir;
        private readonly string _configPath;
        private readonly string _configDir;
        private readonly string _logDir;
        private readonly ServerEndpoints _endpoints;
        private readonly string _stageDir;
        private readonly bool _isWindows;
        private readonly bool _isAdmin;
        private readonly string _appVersion;
        private readonly StringBuilder _networkSummary = new();
        private readonly StringBuilder _portsSummary = new();
        private int _logFilesCollected;

        public Collector(DiagnosticsExportOptions options, CancellationToken ct)
        {
            _options = options;
            _ct = ct;
            _isWindows = OperatingSystem.IsWindows();
            _isAdmin = CheckAdmin(_isWindows);
            _dataDir = Path.GetFullPath(options.DataDirectory ?? DefaultDataDirectory());
            _configPath = Path.GetFullPath(string.IsNullOrWhiteSpace(options.ConfigPath) ? Path.Combine(_dataDir, "host.json") : options.ConfigPath);
            _configDir = Path.GetDirectoryName(_configPath) ?? _dataDir;
            _logDir = Path.GetFullPath(string.IsNullOrWhiteSpace(options.LogDirectory) ? Path.Combine(_dataDir, "logs") : options.LogDirectory);
            _endpoints = ResolveEndpoints(options.Endpoints, _configPath);
            _appVersion = string.IsNullOrWhiteSpace(options.AppVersion)
                ? typeof(DiagnosticsExporter).Assembly.GetName().Version?.ToString(3) ?? "unknown"
                : options.AppVersion!;
            _stageDir = Path.Combine(Path.GetTempPath(), "P2PRemote-diag-" + Guid.NewGuid().ToString("N")[..10]);
        }

        private void Progress(string message) => _options.OnProgress?.Invoke(message);

        public async Task<DiagnosticsExportResult> RunAsync()
        {
            Directory.CreateDirectory(_stageDir);
            try
            {
                Progress("收集系统与版本信息…");
                CollectSystemAndVersion();
                Progress("收集进程信息…");
                await CollectProcessesAsync().ConfigureAwait(false);
                Progress("收集脱敏配置…");
                CollectConfigs();
                Progress("收集脱敏日志…");
                CollectLogs();
                Progress("收集网络配置…");
                await CollectNetworkAsync().ConfigureAwait(false);
                Progress("收集端口与防火墙信息…");
                await CollectPortsAndFirewallAsync().ConfigureAwait(false);
                Progress("测试服务端连通性…");
                await CollectConnectivityAsync().ConfigureAwait(false);
                Progress("生成摘要与清单…");
                WriteSummary();
                List<DiagnosticsExportedFile> files = BuildManifest();
                ctThrowIfCancelled();

                Progress("打包 zip…");
                string zipPath = ResolveOutputZipPath();
                string? zipDir = Path.GetDirectoryName(zipPath);
                if (!string.IsNullOrEmpty(zipDir))
                {
                    Directory.CreateDirectory(zipDir);
                }
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
                ZipFile.CreateFromDirectory(_stageDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
                long size = new FileInfo(zipPath).Length;
                Progress("导出完成：" + zipPath);
                return new DiagnosticsExportResult
                {
                    ZipPath = zipPath,
                    SizeBytes = size,
                    Files = files,
                    Warnings = _warnings.ToArray(),
                    HasAdminPrivileges = _isAdmin,
                    GeneratedAt = DateTimeOffset.Now,
                };
            }
            finally
            {
                try
                {
                    Directory.Delete(_stageDir, recursive: true);
                }
                catch
                {
                }
            }
        }

        private void ctThrowIfCancelled()
        {
            if (_ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(_ct);
            }
        }

        private static bool CheckAdmin(bool isWindows)
        {
            if (!isWindows || !OperatingSystem.IsWindows())
            {
                return false;
            }
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static string DefaultDataDirectory()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            return Path.Combine(root, "P2PRemote");
        }

        private static ServerEndpoints ResolveEndpoints(ServerEndpoints? explicitEndpoints, string configPath)
        {
            if (explicitEndpoints is not null)
            {
                return explicitEndpoints;
            }
            try
            {
                return new HostConfigStore(configPath).Load().BuildEndpoints();
            }
            catch
            {
                return ServerEndpoints.Default;
            }
        }

        private string Stage(string relativePath)
        {
            string path = Path.Combine(_stageDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return path;
        }

        private void WriteStageText(string relativePath, string content) =>
            File.WriteAllText(Stage(relativePath), content, Utf8NoBom);

        // ===== 系统 / 版本 =====

        private void CollectSystemAndVersion()
        {
            DateTimeOffset now = DateTimeOffset.Now;
            string versionText = new StringBuilder()
                .AppendLine($"app_version={_appVersion}")
                .AppendLine($"exporter_assembly={typeof(DiagnosticsExporter).Assembly.GetName().Name} {typeof(DiagnosticsExporter).Assembly.GetName().Version}")
                .AppendLine($"os={RuntimeInformation.OSDescription}")
                .AppendLine($"os_architecture={RuntimeInformation.OSArchitecture}")
                .AppendLine($"process_architecture={RuntimeInformation.ProcessArchitecture}")
                .AppendLine($"framework={RuntimeInformation.FrameworkDescription}")
                .AppendLine($"machine={Environment.MachineName}")
                .AppendLine($"user={DiagnosticMask.Account(Environment.UserName)}")
                .AppendLine($"admin={_isAdmin}")
                .AppendLine($"local_time={now:yyyy-MM-ddTHH:mm:ss.fffzzz}")
                .AppendLine($"utc_time={now.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}")
                .AppendLine($"timezone_offset={now:zzz}")
                .AppendLine($"culture={CultureInfo.CurrentCulture.Name}")
                .AppendLine($"data_dir={DiagnosticMask.PathText(_dataDir)}")
                .AppendLine($"config_path={DiagnosticMask.PathText(_configPath)}")
                .AppendLine($"log_dir={DiagnosticMask.PathText(_logDir)}")
                .AppendLine($"structured_log_dir={DiagnosticMask.PathText(DiagnosticLog.Directory)}")
                .AppendLine($"process_path={DiagnosticMask.PathText(SafePath(Environment.ProcessPath))}")
                .AppendLine($"base_dir={DiagnosticMask.PathText(SafePath(AppContext.BaseDirectory))}")
                .AppendLine($"uptime_seconds={Math.Round(Environment.TickCount64 / 1000.0, 1)}")
                .ToString();
            WriteStageText("app/version.txt", versionText);
            _summary.Add("== 应用/系统 ==");
            _summary.Add($"app_version={_appVersion} machine={Environment.MachineName} user={DiagnosticMask.Account(Environment.UserName)}");
            _summary.Add($"os={RuntimeInformation.OSDescription} framework={RuntimeInformation.FrameworkDescription}");
            _summary.Add($"process_session={SafeSessionId()} admin={_isAdmin}");
            _summary.Add($"local_time={now:yyyy-MM-ddTHH:mm:ss.fffzzz} utc={now.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}");
            _summary.Add($"data_dir={DiagnosticMask.PathText(_dataDir)} config={DiagnosticMask.PathText(_configPath)} log_dir={DiagnosticMask.PathText(_logDir)}");
        }

        private static string SafePath(string? path) => string.IsNullOrEmpty(path) ? "-" : path;

        private static string SafeSessionId()
        {
            try
            {
                return Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                return "?";
            }
        }

        // ===== 进程 =====

        private async Task CollectProcessesAsync()
        {
            var entries = new List<ProcessEntry>();
            Dictionary<int, string> commandLines = await TryGetCommandLinesAsync().ConfigureAwait(false);
            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch (Exception ex)
            {
                _warnings.Add("枚举进程失败: " + ex.Message);
                processes = Array.Empty<Process>();
            }
            foreach (Process process in processes)
            {
                try
                {
                    string name = process.ProcessName;
                    if (!name.StartsWith("P2PRemote", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string? path = null;
                    string? fileVersion = null;
                    string? productVersion = null;
                    try
                    {
                        path = process.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path))
                        {
                            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                            fileVersion = info.FileVersion;
                            productVersion = info.ProductVersion;
                        }
                    }
                    catch
                    {
                    }
                    DateTime? started = null;
                    try
                    {
                        started = process.StartTime;
                    }
                    catch
                    {
                    }
                    int sessionId = -1;
                    try
                    {
                        sessionId = process.SessionId;
                    }
                    catch
                    {
                    }
                    long workingSet = 0;
                    try
                    {
                        workingSet = process.WorkingSet64;
                    }
                    catch
                    {
                    }
                    commandLines.TryGetValue(process.Id, out string? cmd);
                    entries.Add(new ProcessEntry
                    {
                        Name = name,
                        Pid = process.Id,
                        StartTime = started,
                        SessionId = sessionId,
                        Path = path,
                        FileVersion = fileVersion,
                        ProductVersion = productVersion,
                        WorkingSetBytes = workingSet,
                        CommandLine = cmd,
                        Role = InferRole(name, cmd),
                    });
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            entries.Sort((a, b) => a.Pid.CompareTo(b.Pid));
            var sb = new StringBuilder();
            sb.AppendLine("# P2PRemote 进程（角色由命令行推断；仅自身与同名进程，不采集其它进程）");
            foreach (ProcessEntry e in entries)
            {
                sb.AppendLine($"name={e.Name} pid={e.Pid} role={e.Role} session={e.SessionId} start={e.StartTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "?"} working_set_mb={Math.Round(e.WorkingSetBytes / 1048576.0, 1)}");
                sb.AppendLine($"  path={DiagnosticMask.PathText(e.Path ?? "?")}");
                sb.AppendLine($"  file_version={e.FileVersion ?? "?"} product_version={e.ProductVersion ?? "?"}");
                sb.AppendLine($"  command_line={DiagnosticMask.SanitizeLogLine(e.CommandLine ?? "?")}");
            }
            WriteStageText("app/processes.txt", sb.ToString());
            WriteStageText("app/processes.json", JsonSerializer.Serialize(entries.Select(e => new
            {
                e.Name,
                e.Pid,
                e.Role,
                e.SessionId,
                StartTime = e.StartTime?.ToString("o", CultureInfo.InvariantCulture),
                Path = e.Path is null ? null : DiagnosticMask.PathText(e.Path),
                e.FileVersion,
                e.ProductVersion,
                e.WorkingSetBytes,
                CommandLine = e.CommandLine is null ? null : DiagnosticMask.SanitizeLogLine(e.CommandLine),
            }), new JsonSerializerOptions { WriteIndented = true }));
            _summary.Add("== 进程 ==");
            if (entries.Count == 0)
            {
                _summary.Add("未发现运行中的 P2PRemote 进程");
            }
            foreach (ProcessEntry e in entries)
            {
                _summary.Add($"pid={e.Pid} role={e.Role} session={e.SessionId} start={e.StartTime:yyyy-MM-dd HH:mm:ss} version={e.ProductVersion ?? e.FileVersion ?? "?"} path={DiagnosticMask.PathText(e.Path ?? "?")}");
            }
        }

        private async Task<Dictionary<int, string>> TryGetCommandLinesAsync()
        {
            var result = new Dictionary<int, string>();
            if (!_isWindows)
            {
                return result;
            }
            (bool ok, string stdout, _) = await RunPowershellAsync(
                "Get-CimInstance Win32_Process -Filter \"Name LIKE 'P2PRemote%'\" | Select-Object ProcessId,Name,CommandLine | ConvertTo-Json -Compress",
                CommandTimeoutMs).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(stdout))
            {
                return result;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(stdout);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        AddCommandLine(result, item);
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    AddCommandLine(result, doc.RootElement);
                }
            }
            catch
            {
            }
            return result;
        }

        private static void AddCommandLine(Dictionary<int, string> result, JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            if (item.TryGetProperty("ProcessId", out JsonElement pidEl) && pidEl.TryGetInt32(out int pid) &&
                item.TryGetProperty("CommandLine", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
            {
                result[pid] = cmdEl.GetString() ?? string.Empty;
            }
        }

        private static string InferRole(string name, string? commandLine)
        {
            string cmd = commandLine ?? string.Empty;
            if (cmd.Contains("--export-diagnostics", StringComparison.OrdinalIgnoreCase))
            {
                return "cli-export";
            }
            if (name.Contains("Client", StringComparison.OrdinalIgnoreCase))
            {
                return "cli";
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(cmd, @"(^|\s)(agent|agent-host|service)(\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                return "host-agent";
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(cmd, @"(^|\s)host(\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                cmd.Contains("--headless", StringComparison.OrdinalIgnoreCase))
            {
                return cmd.Contains("--headless", StringComparison.OrdinalIgnoreCase) ? "host-headless" : "host-gui";
            }
            return "unified-controller+host";
        }

        private sealed class ProcessEntry
        {
            public string Name { get; init; } = string.Empty;
            public int Pid { get; init; }
            public DateTime? StartTime { get; init; }
            public int SessionId { get; init; }
            public string? Path { get; init; }
            public string? FileVersion { get; init; }
            public string? ProductVersion { get; init; }
            public long WorkingSetBytes { get; init; }
            public string? CommandLine { get; init; }
            public string Role { get; init; } = "unknown";
        }

        // ===== 配置（脱敏） =====

        private void CollectConfigs()
        {
            var candidates = new List<string>();
            void AddCandidate(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }
                string full = Path.GetFullPath(path);
                if (File.Exists(full) && !candidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(full);
                }
            }
            AddCandidate(_configPath);
            AddCandidate(Path.Combine(_dataDir, "host.json"));
            AddCandidate(Path.Combine(_dataDir, "settings.json"));
            AddCandidate(Path.Combine(_dataDir, "session.json"));
            AddCandidate(Path.Combine(_dataDir, "lan_trust.json"));
            AddCandidate(Path.Combine(_configDir, "host.json"));
            AddCandidate(Path.Combine(_configDir, "lan_trust.json"));
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in candidates)
            {
                _ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                if (string.Equals(name, "lan_identity.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string outName = name + ".masked.json";
                if (!usedNames.Add(outName))
                {
                    outName = name + "-" + usedNames.Count + ".masked.json";
                    usedNames.Add(outName);
                }
                try
                {
                    string text = File.ReadAllText(file, Encoding.UTF8);
                    string sanitized = SanitizeConfigText(text);
                    WriteStageText("config/" + outName, sanitized);
                }
                catch (Exception ex)
                {
                    _warnings.Add($"读取配置 {name} 失败: {ex.Message}");
                }
            }
            WriteStageText("config/excluded.txt", string.Join(Environment.NewLine, new[]
            {
                "lan_identity.json: 不采集（包含 LAN Ed25519 种子/私钥）",
                "屏幕画面、剪贴板内容、文件传输内容: 不采集",
                "脱敏规则: token/password/secret/ticket 等字段 → <redacted>；设备码保留后 3 位；账号保留首尾；日志中长十六进制票据/令牌 → <redacted>",
            }) + Environment.NewLine);

            var summary = new StringBuilder();
            summary.AppendLine("# 配置摘要（已脱敏）");
            try
            {
                HostConfig cfg = new HostConfigStore(_configPath).Load();
                summary.AppendLine($"config_path={DiagnosticMask.PathText(_configPath)}");
                summary.AppendLine($"device_id={DiagnosticMask.DeviceId(cfg.DeviceId)}");
                summary.AppendLine($"username={DiagnosticMask.Account(cfg.Username)}");
                summary.AppendLine($"connection_password_set={!string.IsNullOrEmpty(cfg.ConnectionPassword)}");
                summary.AppendLine($"access_policy={cfg.AccessPolicy}");
                summary.AppendLine($"lan_mode={cfg.LanMode}");
                summary.AppendLine($"lan_admission_policy={cfg.LanAdmissionPolicy}");
                summary.AppendLine($"lan_bind_address={cfg.LanBindAddress}");
                summary.AppendLine($"lan_port={cfg.LanPort}");
                summary.AppendLine($"lan_extra_discovery={string.Join(",", cfg.LanExtraDiscovery)}");
                summary.AppendLine($"lan_include_loopback_interfaces={cfg.LanIncludeLoopbackInterfaces}");
                summary.AppendLine($"network_profile={LanNetworkProfile.Detect(true)}");
                LanEffectiveState lanEffective = LanNetworkProfile.Resolve(cfg.LanMode, LanAdmissionPolicyNames.Parse(cfg.LanAdmissionPolicy));
                summary.AppendLine($"lan_effective_status={lanEffective.StatusText}");
                summary.AppendLine($"lan_firewall_hint=公用网络需为 UDP 47820 添加 Public LocalSubnet 入站规则（可在设置页一键启用或运行 scripts/windows/install-lan-firewall.ps1）");
                summary.AppendLine($"auth={_endpoints.AuthHost}:{_endpoints.AuthPort}");
                summary.AppendLine($"punch={_endpoints.PunchHost}:{_endpoints.PunchPort}");
                summary.AppendLine($"relay={_endpoints.RelayHost}:{_endpoints.RelayPort}");
                summary.AppendLine($"fps={cfg.Fps} bitrate_bps={cfg.BitRate}");
                summary.AppendLine($"input_injection_enabled={cfg.InputInjectionEnabled}");
                summary.AppendLine($"clipboard_policy={cfg.ClipboardPolicy}");
                summary.AppendLine($"file_transfer_enabled={cfg.FileTransferEnabled}");
                summary.AppendLine($"start_minimized={cfg.StartMinimized}");
                _summary.Add("== 配置摘要（脱敏） ==");
                _summary.Add($"device_id={DiagnosticMask.DeviceId(cfg.DeviceId)} username={DiagnosticMask.Account(cfg.Username)} password_set={!string.IsNullOrEmpty(cfg.ConnectionPassword)}");
                _summary.Add($"access_policy={cfg.AccessPolicy} lan_mode={cfg.LanMode} lan_admission_policy={cfg.LanAdmissionPolicy} lan_bind={cfg.LanBindAddress}:{cfg.LanPort} network_profile={LanNetworkProfile.Detect()}");
                _summary.Add($"lan_extra_discovery=[{string.Join(",", cfg.LanExtraDiscovery)}] endpoints auth={_endpoints.AuthHost}:{_endpoints.AuthPort} punch={_endpoints.PunchHost}:{_endpoints.PunchPort} relay={_endpoints.RelayHost}:{_endpoints.RelayPort}");
            }
            catch (Exception ex)
            {
                summary.AppendLine($"读取 host.json 失败: {ex.Message}");
            }
            try
            {
                string settingsPath = Path.Combine(_dataDir, "settings.json");
                if (File.Exists(settingsPath))
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    JsonElement root = doc.RootElement;
                    string Get(string name) => root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "-" : "-";
                    summary.AppendLine($"app_lan_mode={Get("LanMode")} app_lan_admission_policy={Get("LanAdmissionPolicy")}");
                }
            }
            catch
            {
            }
            WriteStageText("config/config-summary.txt", summary.ToString());
        }

        private static string SanitizeConfigText(string text)
        {
            try
            {
                var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                JsonNode? node = JsonNode.Parse(text, documentOptions: docOptions);
                if (node is null)
                {
                    return DiagnosticMask.SanitizeLogLine(text);
                }
                JsonNode? sanitized = SanitizeNode(node, null);
                return sanitized?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
            }
            catch
            {
                return DiagnosticMask.SanitizeLogLine(text);
            }
        }

        private static JsonNode? SanitizeNode(JsonNode? node, string? keyName)
        {
            if (node is null)
            {
                return null;
            }
            if (keyName is not null)
            {
                string normalized = NormalizeKey(keyName);
                if (IsSecretKey(normalized))
                {
                    return JsonValue.Create(DiagnosticMask.Redacted);
                }
                if (IsDeviceIdKey(normalized) && node is JsonValue devValue && devValue.TryGetValue(out string? deviceId))
                {
                    return JsonValue.Create(DiagnosticMask.DeviceId(deviceId));
                }
                if (IsAccountKey(normalized) && node is JsonValue accValue && accValue.TryGetValue(out string? account))
                {
                    return JsonValue.Create(DiagnosticMask.Account(account));
                }
            }
            if (node is JsonObject obj)
            {
                var result = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> kv in obj)
                {
                    string newKey = MaskDeviceIdProperty(kv.Key);
                    result[newKey] = SanitizeNode(kv.Value, kv.Key);
                }
                return result;
            }
            if (node is JsonArray arr)
            {
                var result = new JsonArray();
                foreach (JsonNode? item in arr)
                {
                    result.Add(SanitizeNode(item, null));
                }
                return result;
            }
            return node.DeepClone();
        }

        private static string MaskDeviceIdProperty(string key)
        {
            if (key.Length >= 6 && key.All(char.IsDigit))
            {
                return DiagnosticMask.DeviceId(key);
            }
            return key;
        }

        private static string NormalizeKey(string key)
        {
            var sb = new StringBuilder(key.Length);
            foreach (char ch in key)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }
            return sb.ToString();
        }

        private static bool IsSecretKey(string normalized) =>
            normalized.Contains("secret", StringComparison.Ordinal) ||
            normalized.Contains("token", StringComparison.Ordinal) ||
            normalized.Contains("password", StringComparison.Ordinal) ||
            normalized.Contains("passwd", StringComparison.Ordinal) ||
            normalized.Contains("ticket", StringComparison.Ordinal) ||
            normalized.Contains("privatekey", StringComparison.Ordinal) ||
            normalized.Contains("signature", StringComparison.Ordinal) ||
            normalized.Contains("authorization", StringComparison.Ordinal) ||
            normalized.Contains("cookie", StringComparison.Ordinal) ||
            normalized.Contains("credential", StringComparison.Ordinal);

        private static bool IsDeviceIdKey(string normalized) =>
            normalized is "deviceid" or "targetdeviceid" or "controllerdeviceid" or "requesterdeviceid" or "devid" or "localdeviceid";

        private static bool IsAccountKey(string normalized) =>
            normalized is "username" or "user" or "account" or "owner";

        // ===== 日志（脱敏 + 上限 50MB） =====

        private void CollectLogs()
        {
            var sources = new List<string>();
            void AddLogDir(string? dir)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    return;
                }
                try
                {
                    foreach (string pattern in new[] { "*.log", "*.txt", "*.jsonl" })
                    {
                        foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                        {
                            if (!sources.Contains(file, StringComparer.OrdinalIgnoreCase))
                            {
                                sources.Add(file);
                            }
                        }
                    }
                }
                catch
                {
                }
            }
            AddLogDir(_logDir);
            AddLogDir(DiagnosticLog.Directory);
            AddLogDir(_dataDir);
            AddLogDir(_configDir);
            AddLogDir(Path.Combine(_dataDir, "logs"));
            var ordered = sources
                .Select(path => new FileInfo(path))
                .Where(info => info.Exists && info.Length > 0)
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToList();
            long remaining = MaxLogBytes;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var collectedSummary = new List<string>();
            foreach (FileInfo info in ordered)
            {
                _ct.ThrowIfCancellationRequested();
                if (remaining <= 0)
                {
                    break;
                }
                try
                {
                    string name = info.Name;
                    string outName = name;
                    int suffix = 1;
                    while (!usedNames.Add(outName))
                    {
                        outName = $"{Path.GetFileNameWithoutExtension(name)}-{suffix++}{info.Extension}";
                    }
                    using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long length = stream.Length;
                    long toRead = Math.Min(length, remaining);
                    bool truncated = toRead < length;
                    if (truncated)
                    {
                        stream.Seek(length - toRead, SeekOrigin.Begin);
                        // 跳过半行，保持日志行完整。
                        int b;
                        int scanned = 0;
                        while (scanned < 4096 && (b = stream.ReadByte()) >= 0)
                        {
                            scanned++;
                            if (b == '\n')
                            {
                                break;
                            }
                        }
                        toRead = length - stream.Position;
                    }
                    byte[] buffer = new byte[toRead];
                    int readTotal = 0;
                    while (readTotal < toRead)
                    {
                        int read = stream.Read(buffer, readTotal, (int)Math.Min(81920, toRead - readTotal));
                        if (read <= 0)
                        {
                            break;
                        }
                        readTotal += read;
                    }
                    string text = Encoding.UTF8.GetString(buffer, 0, readTotal);
                    var masked = new StringBuilder((int)Math.Min(int.MaxValue, readTotal + 128));
                    if (truncated)
                    {
                        masked.AppendLine($"# [P2PRemote diag] truncated: showing last {readTotal} of {length} bytes; source={DiagnosticMask.PathText(info.FullName)}");
                    }
                    using (var reader = new StringReader(text))
                    {
                        string? line;
                        while ((line = reader.ReadLine()) is not null)
                        {
                            masked.AppendLine(DiagnosticMask.SanitizeLogLine(line.TrimEnd('\r')));
                        }
                    }
                    byte[] outBytes = Utf8NoBom.GetBytes(masked.ToString());
                    WriteStageBytes("logs/" + outName, outBytes);
                    remaining -= outBytes.Length;
                    _logFilesCollected++;
                    collectedSummary.Add($"{outName}: source={DiagnosticMask.PathText(info.FullName)} bytes_in={length} bytes_out={outBytes.Length} truncated={truncated}");
                }
                catch (Exception ex)
                {
                    _warnings.Add($"读取日志 {info.Name} 失败: {ex.Message}");
                }
            }
            WriteStageText("logs/README.txt", string.Join(Environment.NewLine, new[]
            {
                $"采集日志总数={_logFilesCollected}，上限={MaxLogBytes} bytes",
                "每行已做脱敏：token/password/secret/ticket → <redacted>；设备码保留后 3 位；账号保留首尾；长十六进制票据/令牌 → <redacted>",
                "不采集屏幕、剪贴板、文件内容。",
                "来源:",
            }.Concat(collectedSummary)) + Environment.NewLine);
            _summary.Add("== 日志 ==");
            _summary.Add($"files={_logFilesCollected} log_dir={DiagnosticMask.PathText(_logDir)} structured_log_dir={DiagnosticMask.PathText(DiagnosticLog.Directory)}");
            foreach (string line in collectedSummary)
            {
                _summary.Add("  " + line);
            }
            if (_logFilesCollected == 0)
            {
                _summary.Add("未发现日志文件（v0.2.4 普通 GUI 模式可能未落盘日志，仅 headless 生成 host.log）");
            }
        }

        private void WriteStageBytes(string relativePath, byte[] bytes)
        {
            File.WriteAllBytes(Stage(relativePath), bytes);
        }

        // ===== 网络（IP/子网/网关/路由/网络位置） =====

        private async Task CollectNetworkAsync()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 网络接口（IPv4，来自系统网络接口枚举）");
            bool interfaceOk = false;
            bool interfaceError = false;
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    try
                    {
                        if (nic.OperationalStatus != OperationalStatus.Up)
                        {
                            continue;
                        }
                        IPInterfaceProperties props = nic.GetIPProperties();
                        var v4 = props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
                        if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        {
                            continue;
                        }
                        interfaceOk = true;
                        sb.AppendLine($"interface={nic.Name} description={nic.Description} type={nic.NetworkInterfaceType} status={nic.OperationalStatus}");
                        foreach (UnicastIPAddressInformation u in v4)
                        {
                            string mask = u.IPv4Mask?.ToString() ?? "-";
                            sb.AppendLine($"  ipv4={u.Address} mask={mask} prefix={MaskToPrefix(u.IPv4Mask)} broadcast={BroadcastOf(u.Address, u.IPv4Mask)}");
                        }
                        sb.AppendLine($"  gateways={string.Join(",", props.GatewayAddresses.Select(g => g.Address.ToString()))}");
                        sb.AppendLine($"  dns={string.Join(",", props.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()))}");
                        string dhcp = "?";
                        try
                        {
                            if (OperatingSystem.IsWindows())
                            {
                                dhcp = props.GetIPv4Properties()?.IsDhcpEnabled.ToString() ?? "?";
                            }
                        }
                        catch
                        {
                        }
                        sb.AppendLine($"  dhcp_enabled={dhcp}");
                        _networkSummary.AppendLine($"iface={nic.Name} ipv4={string.Join(",", v4.Select(u => $"{u.Address}/{MaskToPrefix(u.IPv4Mask)}"))} gw={string.Join(",", props.GatewayAddresses.Select(g => g.Address))}");
                    }
                    catch (Exception ex)
                    {
                        interfaceError = true;
                        sb.AppendLine($"# 跳过接口 {nic.Name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                interfaceError = true;
                sb.AppendLine("枚举网络接口失败: " + ex.Message);
                _warnings.Add("枚举网络接口失败（已回退命令输出）: " + ex.Message);
            }
            sb.AppendLine();
            sb.AppendLine($"lan_network_profile={LanNetworkProfile.Detect(forceRefresh: true)}");
            _networkSummary.AppendLine($"lan_network_profile={LanNetworkProfile.Detect()}");
            WriteStageText("network/interfaces.txt", sb.ToString());

            if (_isWindows)
            {
                if (!interfaceOk || interfaceError)
                {
                    // .NET NetworkInterface 在某些精简/异常注册表环境下会抛异常，回退 PowerShell/ipconfig 获取 IP/子网/网关。
                    var fallback = new StringBuilder();
                    fallback.AppendLine("# 回退：Get-NetIPConfiguration / Get-NetIPAddress / 默认网关 / ipconfig");
                    (bool ipcOk, string ipcOut, string ipcErr) = await RunPowershellAsync(
                        "Get-NetIPConfiguration -Detailed | Out-String -Width 240", CommandTimeoutMs).ConfigureAwait(false);
                    if (ipcOk && !string.IsNullOrWhiteSpace(ipcOut))
                    {
                        fallback.AppendLine("# --- Get-NetIPConfiguration -Detailed ---");
                        fallback.AppendLine(DiagnosticMask.SanitizeLogLine(ipcOut.TrimEnd()));
                    }
                    else
                    {
                        (bool cfgOk, string cfgOut, string cfgErr) = await RunProcessAsync("ipconfig", "/all", CommandTimeoutMs).ConfigureAwait(false);
                        fallback.AppendLine("# --- ipconfig /all ---");
                        fallback.AppendLine(DiagnosticMask.SanitizeLogLine(cfgOk ? cfgOut.TrimEnd() : cfgErr.Trim()));
                    }
                    (bool ipaOk, string ipaOut, string ipaErr) = await RunPowershellAsync(
                        "Get-NetIPAddress -AddressFamily IPv4 | Select-Object InterfaceAlias,IPAddress,PrefixLength,AddressState | Format-Table -AutoSize | Out-String -Width 200",
                        CommandTimeoutMs).ConfigureAwait(false);
                    fallback.AppendLine("# --- Get-NetIPAddress IPv4 ---");
                    fallback.AppendLine(DiagnosticMask.SanitizeLogLine(ipaOk ? ipaOut.TrimEnd() : ipaErr.Trim()));
                    (bool gwOk, string gwOut, string gwErr) = await RunPowershellAsync(
                        "Get-NetRoute -AddressFamily IPv4 | Where-Object { $_.DestinationPrefix -eq '0.0.0.0/0' } | Select-Object InterfaceAlias,NextHop,RouteMetric,InterfaceMetric | Format-Table -AutoSize | Out-String -Width 200",
                        CommandTimeoutMs).ConfigureAwait(false);
                    fallback.AppendLine("# --- 默认网关 ---");
                    fallback.AppendLine(DiagnosticMask.SanitizeLogLine(gwOk ? gwOut.TrimEnd() : gwErr.Trim()));
                    WriteStageText("network/ipconfig-fallback.txt", fallback.ToString());
                    _summary.Add("注意: .NET 网络接口枚举失败，已使用命令输出回退（见 network/ipconfig-fallback.txt）");
                    _networkSummary.AppendLine("network_fallback=ipconfig");
                }
                (bool profOk, string profOut, string profErr) = await RunPowershellAsync(
                    "Get-NetConnectionProfile | Select-Object Name,InterfaceAlias,NetworkCategory,IPv4Connectivity,IPv6Connectivity | Format-List | Out-String -Width 240",
                    CommandTimeoutMs).ConfigureAwait(false);
                WriteStageText("network/network-profile.txt", FormatCommandOutput("Get-NetConnectionProfile", profOk, profOut, profErr, requiresAdmin: false));

                (bool routeOk, string routeOut, string routeErr) = await RunPowershellAsync(
                    "Get-NetRoute -AddressFamily IPv4 | Sort-Object RouteMetric,InterfaceMetric | Select-Object DestinationPrefix,NextHop,InterfaceAlias,RouteMetric,InterfaceMetric | Format-Table -AutoSize | Out-String -Width 240",
                    CommandTimeoutMs).ConfigureAwait(false);
                if (!routeOk || string.IsNullOrWhiteSpace(routeOut))
                {
                    (routeOk, routeOut, routeErr) = await RunProcessAsync("route", "print -4", CommandTimeoutMs).ConfigureAwait(false);
                }
                WriteStageText("network/routes.txt", FormatCommandOutput("routes", routeOk, routeOut, routeErr, requiresAdmin: false));

                (bool proxyOk, string proxyOut, string proxyErr) = await RunProcessAsync("netsh", "winhttp show proxy", CommandTimeoutMs).ConfigureAwait(false);
                WriteStageText("network/proxy.txt", FormatCommandOutput("netsh winhttp show proxy", proxyOk, proxyOut, proxyErr, requiresAdmin: false));
            }
            else
            {
                (bool routeOk, string routeOut, string routeErr) = await RunProcessAsync("ip", "route show", CommandTimeoutMs).ConfigureAwait(false);
                WriteStageText("network/routes.txt", FormatCommandOutput("ip route show", routeOk, routeOut, routeErr, requiresAdmin: false));
            }
            _summary.Add("== 网络 ==");
            _summary.Add(_networkSummary.ToString().TrimEnd());
        }

        private static int MaskToPrefix(IPAddress? mask)
        {
            if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork)
            {
                return 0;
            }
            int prefix = 0;
            foreach (byte b in mask.GetAddressBytes())
            {
                for (int i = 7; i >= 0; i--)
                {
                    if ((b & (1 << i)) != 0)
                    {
                        prefix++;
                    }
                }
            }
            return prefix;
        }

        private static string BroadcastOf(IPAddress address, IPAddress? mask)
        {
            if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork || address.AddressFamily != AddressFamily.InterNetwork)
            {
                return "-";
            }
            byte[] ip = address.GetAddressBytes();
            byte[] m = mask.GetAddressBytes();
            var bc = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                bc[i] = (byte)(ip[i] | (byte)~m[i]);
            }
            return new IPAddress(bc).ToString();
        }

        // ===== 端口 / 防火墙（需管理员项单独标注） =====

        private async Task CollectPortsAndFirewallAsync()
        {
            var udp = new StringBuilder();
            udp.AppendLine($"requires_admin=true elevated={_isAdmin}");
            udp.AppendLine("# UDP 47820（LAN 发现/直连）、3478（Punch）、63187（Relay）监听与 P2PRemote 进程占用");
            bool udpOk = false;
            if (_isWindows)
            {
                (udpOk, string outText, string errText) = await RunPowershellAsync(
                    "$items = @(); foreach ($p in 47820,3478,63187) { $items += Get-NetUDPEndpoint -LocalPort $p -ErrorAction SilentlyContinue }; " +
                    "$procs = Get-Process -Name 'P2PRemote*' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id; " +
                    "foreach ($pid in $procs) { $items += Get-NetUDPEndpoint -OwningProcess $pid -ErrorAction SilentlyContinue }; " +
                    "$items | Sort-Object LocalPort | Select-Object LocalAddress,LocalPort,OwningProcess | Format-Table -AutoSize | Out-String -Width 200; " +
                    "Write-Output '--- netstat udp 47820/3478/63187 ---'; " +
                    "netstat -ano -p UDP | Select-String ':47820|:3478|:63187' | ForEach-Object { $_.Line }",
                    CommandTimeoutMs).ConfigureAwait(false);
                udp.AppendLine(udpOk ? outText.TrimEnd() : $"# 查询失败（可能需管理员权限）: {errText.Trim()}");
                if (!udpOk)
                {
                    // 普通权限下 Get-NetUDPEndpoint 可能失败，退回 netstat（非管理员可用）。
                    (bool nsOk, string nsOut, string nsErr) = await RunProcessAsync("netstat", "-ano -p UDP", CommandTimeoutMs).ConfigureAwait(false);
                    udp.AppendLine("--- netstat -ano -p UDP (fallback) ---");
                    udp.AppendLine(nsOk
                        ? string.Join(Environment.NewLine, nsOut.Split('\n').Where(l => l.Contains(":47820", StringComparison.Ordinal) || l.Contains(":3478", StringComparison.Ordinal) || l.Contains(":63187", StringComparison.Ordinal)))
                        : "# netstat 失败: " + nsErr.Trim());
                    _warnings.Add("Get-NetUDPEndpoint 查询失败（通常需管理员，已用 netstat 兜底）：" + errText.Trim());
                }
                string filtered = string.Join(Environment.NewLine, outText.Split('\n').Where(l => l.Contains("47820", StringComparison.Ordinal)));
                _portsSummary.AppendLine($"udp_47820_listeners={(string.IsNullOrWhiteSpace(filtered) ? "none(see ports/udp-47820.txt)" : filtered.Trim())}");
            }
            else
            {
                (udpOk, string outText, string errText) = await RunProcessAsync("ss", "-lunp", CommandTimeoutMs).ConfigureAwait(false);
                udp.AppendLine(udpOk ? string.Join(Environment.NewLine, outText.Split('\n').Where(l => l.Contains("47820", StringComparison.Ordinal) || l.Contains("63187", StringComparison.Ordinal) || l.Contains("3478", StringComparison.Ordinal))) : errText);
            }
            WriteStageText("ports/udp-47820.txt", udp.ToString());

            var fw = new StringBuilder();
            fw.AppendLine($"requires_admin=true elevated={_isAdmin}");
            fw.AppendLine("# 相关防火墙规则（P2PRemote / UDP 47820）；非管理员可能无法读取");
            if (_isWindows)
            {
                string script =
                    "Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like '*P2PRemote*' -or $_.Description -like '*P2PRemote*' -or $_.DisplayName -like '*47820*' } | ForEach-Object { " +
                    "$pf = $_ | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue; $af = $_ | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue; " +
                    "[pscustomobject]@{ Name=$_.DisplayName; DisplayName=$_.DisplayName; Enabled=$_.Enabled; Direction=$_.Direction; Action=$_.Action; Profile=$_.Profile; Protocol=$pf.Protocol; LocalPort=$pf.LocalPort; Program=$af.Program } } | " +
                    "Format-List | Out-String -Width 240";
                (bool fwOk, string fwOut, string fwErr) = await RunPowershellAsync(script, 12000).ConfigureAwait(false);
                fw.AppendLine(fwOk ? fwOut.TrimEnd() : $"# 查询失败（可能需管理员权限）: {fwErr.Trim()}");
                if (!fwOk)
                {
                    _warnings.Add("查询防火墙规则失败（通常需管理员）：" + fwErr.Trim());
                }
                (bool nsOk, string nsOut, string nsErr) = await RunProcessAsync("netsh", "advfirewall show allprofiles state", CommandTimeoutMs).ConfigureAwait(false);
                fw.AppendLine();
                fw.AppendLine("--- netsh advfirewall show allprofiles state ---");
                fw.AppendLine(nsOk ? nsOut.TrimEnd() : nsErr.Trim());
                _portsSummary.AppendLine($"firewall_rules_ok={fwOk} firewall_query_requires_admin=true");
                if (!string.IsNullOrWhiteSpace(fwOut))
                {
                    foreach (string line in fwOut.Split('\n').Where(l => l.Contains("Name", StringComparison.OrdinalIgnoreCase) || l.Contains("Enabled", StringComparison.OrdinalIgnoreCase) || l.Contains("LocalPort", StringComparison.OrdinalIgnoreCase)).Take(20))
                    {
                        _portsSummary.AppendLine("  " + line.Trim());
                    }
                }
            }
            else
            {
                fw.AppendLine("non-windows: skip firewall rules");
            }
            WriteStageText("ports/firewall-rules.txt", fw.ToString());

            var fwp = new StringBuilder();
            fwp.AppendLine($"requires_admin=true elevated={_isAdmin}");
            if (_isWindows)
            {
                (bool ok, string outText, string errText) = await RunPowershellAsync(
                    "Get-NetFirewallProfile | Select-Object Name,Enabled,DefaultInboundAction,DefaultOutboundAction | Format-Table -AutoSize | Out-String -Width 200",
                    CommandTimeoutMs).ConfigureAwait(false);
                fwp.AppendLine(ok ? outText.TrimEnd() : $"# 查询失败（可能需管理员权限）: {errText.Trim()}");
                if (!ok)
                {
                    _warnings.Add("查询防火墙配置文件失败（通常需管理员）：" + errText.Trim());
                }
            }
            WriteStageText("ports/firewall-profiles.txt", fwp.ToString());
            _summary.Add("== 端口/防火墙（管理员项） ==");
            _summary.Add(_portsSummary.ToString().TrimEnd());
        }

        // ===== 连通性测试 =====

        private async Task CollectConnectivityAsync()
        {
            var dns = new StringBuilder();
            dns.AppendLine("# 服务端域名解析与时间");
            IPAddress? authIp = await ResolveAndWriteAsync(dns, _endpoints.AuthHost, _ct).ConfigureAwait(false);
            IPAddress? punchIp = await ResolveAndWriteAsync(dns, _endpoints.PunchHost, _ct).ConfigureAwait(false);
            IPAddress? relayIp = await ResolveAndWriteAsync(dns, _endpoints.RelayHost, _ct).ConfigureAwait(false);
            dns.AppendLine($"local_time={DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz}");
            dns.AppendLine($"utc_time={DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}");
            WriteStageText("connectivity/dns.txt", dns.ToString());

            // Auth HTTP
            var authHttp = new StringBuilder();
            bool authHttpOk = false;
            long authHttpMs = 0;
            int authHttpStatus = 0;
            double? clockSkewSec = null;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var sw = Stopwatch.StartNew();
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{_endpoints.AuthHost}:{_endpoints.AuthPort}/api/meta");
                using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                sw.Stop();
                authHttpOk = true;
                authHttpMs = sw.ElapsedMilliseconds;
                authHttpStatus = (int)resp.StatusCode;
                DateTimeOffset? serverDate = resp.Headers.Date;
                if (serverDate is not null)
                {
                    clockSkewSec = Math.Round((serverDate.Value - DateTimeOffset.UtcNow).TotalSeconds, 1);
                }
                authHttp.AppendLine($"target=http://{_endpoints.AuthHost}:{_endpoints.AuthPort}/api/meta");
                authHttp.AppendLine($"reachable=true status={authHttpStatus} elapsed_ms={authHttpMs}");
                authHttp.AppendLine($"server_date={serverDate?.ToString("o") ?? "-"} clock_skew_seconds={clockSkewSec?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
                authHttp.AppendLine("note=任何 HTTP 响应都表示 Auth TCP 可达；/api/meta 仅用于取 Date/延迟，未携带任何凭据");
            }
            catch (Exception ex)
            {
                authHttpOk = false;
                authHttp.AppendLine($"target=http://{_endpoints.AuthHost}:{_endpoints.AuthPort}/api/meta");
                authHttp.AppendLine($"reachable=false elapsed_ms={authHttpMs} error_type={ex.GetType().Name} message={ex.Message}");
            }
            WriteStageText("connectivity/auth-http.txt", authHttp.ToString());

            // Auth TCP
            var authTcp = new StringBuilder();
            (bool authTcpOk, long authTcpMs, string authTcpError) = await ProbeTcpAsync(_endpoints.AuthHost, _endpoints.AuthPort, authIp, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            authTcp.AppendLine($"target={_endpoints.AuthHost}:{_endpoints.AuthPort} resolved={authIp?.ToString() ?? "-"}");
            authTcp.AppendLine($"tcp_connected={authTcpOk} elapsed_ms={authTcpMs} error={authTcpError}");
            WriteStageText("connectivity/auth-tcp.txt", authTcp.ToString());

            // Punch UDP (heartbeat probe with dummy device, no credentials)
            var punch = new StringBuilder();
            bool punchOk = false;
            string punchRespType = "none";
            long punchMs = 0;
            string punchError = string.Empty;
            try
            {
                IPAddress punchTarget = punchIp ?? await ResolveFirstAsync(_endpoints.PunchHost, _ct).ConfigureAwait(false) ?? IPAddress.None;
                if (punchTarget.Equals(IPAddress.None))
                {
                    punchError = "DNS 解析失败";
                }
                else
                {
                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                    byte[] probe = Encoding.UTF8.GetBytes("{\"type\":\"heartbeat\",\"device_id\":\"000000000\"}");
                    var sw = Stopwatch.StartNew();
                    await udp.SendAsync(probe, probe.Length, new IPEndPoint(punchTarget, _endpoints.PunchPort)).ConfigureAwait(false);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(2.5));
                    try
                    {
                        UdpReceiveResult result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                        sw.Stop();
                        punchMs = sw.ElapsedMilliseconds;
                        string text = Encoding.UTF8.GetString(result.Buffer);
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(text);
                            if (doc.RootElement.TryGetProperty("type", out JsonElement t))
                            {
                                punchRespType = t.GetString() ?? "?";
                            }
                        }
                        catch
                        {
                            punchRespType = "unparsed";
                        }
                        punchOk = punchRespType == "heartbeat_ack";
                    }
                    catch (OperationCanceledException)
                    {
                        punchMs = sw.ElapsedMilliseconds;
                        punchError = "timeout";
                    }
                }
            }
            catch (Exception ex)
            {
                punchError = $"{ex.GetType().Name}: {ex.Message}";
            }
            (bool punchIcmpOk, long punchIcmpMs, string punchIcmpError) = await PingAsync(_endpoints.PunchHost, punchIp).ConfigureAwait(false);
            punch.AppendLine($"target={_endpoints.PunchHost}:{_endpoints.PunchPort} resolved={punchIp?.ToString() ?? "-"}");
            punch.AppendLine($"udp_probe=heartbeat(dummy_device=000000000,no_credentials) response_type={punchRespType} ok={punchOk} elapsed_ms={punchMs} error={punchError}");
            punch.AppendLine($"icmp_ping ok={punchIcmpOk} elapsed_ms={punchIcmpMs} error={punchIcmpError}");
            punch.AppendLine("note=UDP 探测仅发送 heartbeat（无效设备码不会注册/不影响在线设备）；无响应不等同于 UDP 不可达（可能被中间网络丢弃）");
            WriteStageText("connectivity/punch-udp.txt", punch.ToString());

            // Relay UDP (0x01 register -> expect 0x03 status)
            var relay = new StringBuilder();
            bool relayOk = false;
            string relayFrame = "none";
            long relayMs = 0;
            string relayError = string.Empty;
            string relayStatus = string.Empty;
            try
            {
                IPAddress relayTarget = relayIp ?? await ResolveFirstAsync(_endpoints.RelayHost, _ct).ConfigureAwait(false) ?? IPAddress.None;
                if (relayTarget.Equals(IPAddress.None))
                {
                    relayError = "DNS 解析失败";
                }
                else
                {
                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                    string diagSession = "ppr-diag-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
                    {
                        ["session"] = diagSession,
                        ["device"] = "000000000",
                    });
                    byte[] packet = new byte[1 + json.Length];
                    packet[0] = 0x01;
                    json.CopyTo(packet, 1);
                    var sw = Stopwatch.StartNew();
                    await udp.SendAsync(packet, packet.Length, new IPEndPoint(relayTarget, _endpoints.RelayPort)).ConfigureAwait(false);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(2.5));
                    try
                    {
                        UdpReceiveResult result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                        sw.Stop();
                        relayMs = sw.ElapsedMilliseconds;
                        if (result.Buffer.Length >= 2 && result.Buffer[0] == 0x03)
                        {
                            relayFrame = "0x03";
                            relayStatus = Encoding.UTF8.GetString(result.Buffer, 1, result.Buffer.Length - 1);
                            relayOk = true;
                        }
                        else
                        {
                            relayFrame = result.Buffer.Length > 0 ? $"0x{result.Buffer[0]:X2}" : "empty";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        relayMs = sw.ElapsedMilliseconds;
                        relayError = "timeout";
                    }
                }
            }
            catch (Exception ex)
            {
                relayError = $"{ex.GetType().Name}: {ex.Message}";
            }
            (bool relayIcmpOk, long relayIcmpMs, string relayIcmpError) = await PingAsync(_endpoints.RelayHost, relayIp).ConfigureAwait(false);
            relay.AppendLine($"target={_endpoints.RelayHost}:{_endpoints.RelayPort} resolved={relayIp?.ToString() ?? "-"}");
            relay.AppendLine($"udp_probe=0x01_register(diag_session,device=000000000) response_frame={relayFrame} ok={relayOk} elapsed_ms={relayMs} status={relayStatus} error={relayError}");
            relay.AppendLine($"icmp_ping ok={relayIcmpOk} elapsed_ms={relayIcmpMs} error={relayIcmpError}");
            relay.AppendLine("note=使用临时 UDP 端口登记一次性诊断 session，服务端 120 秒空闲自动清理；不携带真实设备凭证，不影响真实会话");
            WriteStageText("connectivity/relay-udp.txt", relay.ToString());

            var summary = new StringBuilder();
            summary.AppendLine($"auth_http: reachable={authHttpOk} status={authHttpStatus} elapsed_ms={authHttpMs}");
            summary.AppendLine($"auth_tcp: connected={authTcpOk} elapsed_ms={authTcpMs} error={authTcpError}");
            summary.AppendLine($"punch_udp: ok={punchOk} response={punchRespType} elapsed_ms={punchMs} error={punchError} icmp={punchIcmpOk}");
            summary.AppendLine($"relay_udp: ok={relayOk} frame={relayFrame} elapsed_ms={relayMs} error={relayError} icmp={relayIcmpOk}");
            WriteStageText("connectivity/summary.txt", summary.ToString());
            _summary.Add("== 连通性 ==");
            _summary.Add(summary.ToString().TrimEnd());
        }

        private async Task<IPAddress?> ResolveAndWriteAsync(StringBuilder sb, string host, CancellationToken ct)
        {
            if (IPAddress.TryParse(host, out IPAddress? literal))
            {
                sb.AppendLine($"{host} -> {literal} (literal)");
                return literal;
            }
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
                sb.AppendLine($"{host} -> {string.Join(",", addresses.Select(a => a.ToString()))}");
                return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            }
            catch (Exception ex)
            {
                sb.AppendLine($"{host} -> DNS 解析失败: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        private static async Task<IPAddress?> ResolveFirstAsync(string host, CancellationToken ct)
        {
            if (IPAddress.TryParse(host, out IPAddress? literal))
            {
                return literal;
            }
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
                return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static async Task<(bool Ok, long ElapsedMs, string Error)> ProbeTcpAsync(string host, int port, IPAddress? resolved, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                using var client = new TcpClient();
                if (resolved is not null)
                {
                    await client.ConnectAsync(resolved, port, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                }
                sw.Stop();
                return (true, sw.ElapsedMilliseconds, string.Empty);
            }
            catch (OperationCanceledException)
            {
                return (false, sw.ElapsedMilliseconds, "timeout");
            }
            catch (Exception ex)
            {
                return (false, sw.ElapsedMilliseconds, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task<(bool Ok, long ElapsedMs, string Error)> PingAsync(string host, IPAddress? resolved)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var ping = new Ping();
                PingReply reply = resolved is not null
                    ? await ping.SendPingAsync(resolved, 1000).ConfigureAwait(false)
                    : await ping.SendPingAsync(host, 1000).ConfigureAwait(false);
                sw.Stop();
                return (reply.Status == IPStatus.Success, sw.ElapsedMilliseconds, reply.Status.ToString());
            }
            catch (Exception ex)
            {
                return (false, sw.ElapsedMilliseconds, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ===== 命令执行辅助 =====

        private async Task<(bool Ok, string StdOut, string StdErr)> RunPowershellAsync(string command, int timeoutMs)
        {
            string full = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $OutputEncoding=[System.Text.Encoding]::UTF8; " +
                          "$ErrorActionPreference='Continue'; try { " + command + " } catch { Write-Output ('ERROR: ' + $_.Exception.Message); exit 1 }";
            return await RunProcessAsync("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + full.Replace("\"", "\\\"") + "\"", timeoutMs).ConfigureAwait(false);
        }

        private async Task<(bool Ok, string StdOut, string StdErr)> RunProcessAsync(string fileName, string arguments, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using var process = Process.Start(psi);
                if (process is null)
                {
                    return (false, string.Empty, "无法启动进程 " + fileName);
                }
                Task<string> outTask = process.StandardOutput.ReadToEndAsync(_ct);
                Task<string> errTask = process.StandardError.ReadToEndAsync(_ct);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                cts.CancelAfter(timeoutMs);
                try
                {
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                    return (false, await SafeAwait(outTask).ConfigureAwait(false), "timeout after " + timeoutMs + "ms");
                }
                string stdout = await SafeAwait(outTask).ConfigureAwait(false);
                string stderr = await SafeAwait(errTask).ConfigureAwait(false);
                return (process.ExitCode == 0, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task<string> SafeAwait(Task<string> task)
        {
            try
            {
                return await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string FormatCommandOutput(string title, bool ok, string stdout, string stderr, bool requiresAdmin)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# command={title} ok={ok} requires_admin={requiresAdmin}");
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                sb.AppendLine(stdout.TrimEnd());
            }
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                sb.AppendLine("# stderr:");
                sb.AppendLine(stderr.TrimEnd());
            }
            if (!ok && string.IsNullOrWhiteSpace(stdout))
            {
                sb.AppendLine("# 无输出/失败（可能需管理员权限或命令不可用）");
            }
            return sb.ToString();
        }

        // ===== 摘要 / 清单 / 输出 =====

        private void WriteSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine("P2PRemote 诊断包摘要（脱敏）");
            sb.AppendLine($"generated_at={DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz}");
            sb.AppendLine("masking=token/password/secret/ticket → <redacted>; 设备码保留后 3 位; 账号保留首尾; 不采集屏幕/剪贴板/文件内容");
            sb.AppendLine();
            foreach (string line in _summary)
            {
                sb.AppendLine(line);
            }
            if (_warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("== 采集告警 ==");
                foreach (string warning in _warnings)
                {
                    sb.AppendLine("- " + DiagnosticMask.SanitizeLogLine(warning));
                }
            }
            WriteStageText("summary.txt", sb.ToString());
        }

        private List<DiagnosticsExportedFile> BuildManifest()
        {
            var list = new List<DiagnosticsExportedFile>();
            foreach (string file in Directory.EnumerateFiles(_stageDir, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                string rel = Path.GetRelativePath(_stageDir, file).Replace('\\', '/');
                list.Add(new DiagnosticsExportedFile(rel, new FileInfo(file).Length));
            }
            var sb = new StringBuilder();
            sb.AppendLine("P2PRemote Diagnostics Manifest");
            sb.AppendLine($"generated_at={DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz}");
            sb.AppendLine($"tool={_appVersion} admin={_isAdmin} os={RuntimeInformation.OSDescription}");
            sb.AppendLine("excluded=lan_identity.json(种子/私钥), 屏幕画面, 剪贴板内容, 文件传输内容");
            sb.AppendLine();
            sb.AppendLine("file\tsize\tsha256");
            foreach (DiagnosticsExportedFile item in list)
            {
                string full = Path.Combine(_stageDir, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string hash;
                try
                {
                    using FileStream fs = File.OpenRead(full);
                    hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                }
                catch
                {
                    hash = "?";
                }
                sb.AppendLine($"{item.RelativePath}\t{item.Bytes}\t{hash}");
            }
            WriteStageText("manifest.txt", sb.ToString());
            string manifestPath = Path.Combine(_stageDir, "manifest.txt");
            list.Add(new DiagnosticsExportedFile("manifest.txt", new FileInfo(manifestPath).Length));
            return list;
        }

        private string ResolveOutputZipPath()
        {
            string requested = (_options.OutputPath ?? string.Empty).Trim();
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
            {
                desktop = _dataDir;
            }
            string directory;
            string? explicitFile = null;
            if (string.IsNullOrEmpty(requested))
            {
                directory = desktop;
            }
            else if (requested.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                explicitFile = Path.GetFullPath(requested);
                directory = Path.GetDirectoryName(explicitFile) ?? desktop;
            }
            else
            {
                directory = Path.GetFullPath(requested);
            }
            Directory.CreateDirectory(directory);
            if (explicitFile is not null)
            {
                return explicitFile;
            }
            string safeMachine = new string(Environment.MachineName.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string candidate = Path.Combine(directory, $"P2PRemote-Diag-{safeMachine}-{stamp}.zip");
            int index = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(directory, $"P2PRemote-Diag-{safeMachine}-{stamp}-{index++}.zip");
            }
            return candidate;
        }
    }
}
