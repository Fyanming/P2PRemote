using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using P2PRemote.Agent;
using P2PRemote.Crypto;
using P2PRemote.Host;
using P2PRemote.Session;
using P2PRemote.Session.Auth;

namespace P2PRemote.AgentCli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }
        string command = args[0].ToLowerInvariant();
        var opts = CliOptions.Parse(args.Skip(1));
        try
        {
            return command switch
            {
                "host" => await RunHostAsync(opts).ConfigureAwait(false),
                "controller" => await RunControllerAsync(opts).ConfigureAwait(false),
                "run" => await RunHarnessAsync(opts).ConfigureAwait(false),
                "verify-audit" => VerifyAudit(opts),
                _ => Unknown(command),
            };
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[agent-cli] 已停止");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agent-cli] 错误: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知命令: {command}");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            P2PRemote Agent 操作生产 CLI（Host runner / 控制端启动编排 / 模拟 Harness）

            用法:
              P2PRemote.AgentCli host --device <9位设备码> --secret <device_secret> [选项]
                  生产被控端 Host runner：/api/meta + /api/device/identity 登记（退避/426）→ 等待真实 Punch 入连 →
                  PPE1 加密会话 → 信道 4 → 逐条本机确认（危险/管理员两步二次确认）→ 执行 → 审计。
                  选项:
                    --identity <path>          设备身份密钥文件（默认 %LocalAppData%\\P2PRemote\\keys\\device_identity.key，DPAPI 保护）
                    --audit-dir <dir>          Host 审计目录（默认 %ProgramData%\\P2PRemote\\audit）
                    --confirm-timeout-sec <n>  单条确认超时秒数（默认 60）
                    --admin-allowed            允许管理员模式请求（默认关；仍须逐条确认+会话级 admin_mode 本机确认）
                    --auth host:port           覆盖 Auth 地址（TLS 指纹/公钥仍用内置默认）
                    --punch host:port          覆盖 Punch 地址
                    --relay host:port          覆盖 Relay 地址
                    --dev-plaintext-key        仅非 Windows 跨平台测试：使用明文保护器代替 DPAPI

              P2PRemote.AgentCli controller --device <本机设备码> --secret <device_secret> --allowed <目标设备码,...>
                  [--account-token <token> | --user <账号> --password <密码>] [选项]
                  生产控制端启动编排：登记本机身份 → 启动 127.0.0.1 本机 API（Bearer token DPAPI 保护）→
                  Harness 通过 /v1/* 建立真实 Punch+PPE1+ARQ 会话并提交命令。
                  选项:
                    --port <n>                 本机 API 端口（默认 47821，仅 127.0.0.1）
                    --allowed a,b,c            允许 Agent 操作的设备码列表（必填，空=不允许）
                    --account-token <token>    Auth 账号 token（用于 GET /api/device 同账号校验）
                    --user/--password          未提供 --account-token 时通过 Auth /api/login 登录获取 token
                    --identity <path>          设备身份密钥文件（默认 DPAPI 保护）
                    --token-file <path>        API token 文件（默认 %LocalAppData%\\P2PRemote\\agent\\api-token.dat）
                    --audit-dir <dir>          控制端审计目录
                    --allow-admin-request      允许向被控端发起管理员模式请求（默认关）
                    --auth/--punch/--relay     覆盖服务地址（同上）
                    --dev-plaintext-key        仅非 Windows 跨平台测试：明文保护器

              P2PRemote.AgentCli run --url http://127.0.0.1:47821 --token <token> --device <目标设备码> --command "<命令>"
                  [--shell powershell|cmd] [--cwd <dir>] [--timeout-ms <n>] [--wait-timeout-ms <n>]
                  模拟 Harness：仅通过本机 HTTP API 驱动控制端（Bearer token），等待被控端本机确认并打印输出/结果。

              P2PRemote.AgentCli verify-audit --dir <auditDir> [--type host|controller|auto]
                  校验 Host/Controller JSONL 审计 HMAC-SHA256 哈希链与链头检查点（篡改/删除/截断检测），
                  通过输出 AUDIT_VERIFY PASS，失败输出 AUDIT_VERIFY FAIL 与原因并返回非 0。

            真实环境两实例示例（Windows，产物由 Linux 构建后拷贝，不在服务器上编译）：
              # 被控端（设备 B）
              P2PRemote.AgentCli host --device 222222222 --secret <secretB>
              # 控制端（设备 A，允许操作 B）
              P2PRemote.AgentCli controller --device 111111111 --secret <secretA> --allowed 222222222 --user <账号> --password <密码>
              # Harness（第三终端）
              P2PRemote.AgentCli run --url http://127.0.0.1:47821 --token <打印的 token> --device 222222222 --command "Write-Output hello"
            """);
    }

    private static ServerEndpoints BuildEndpoints(CliOptions opts)
    {
        ServerEndpoints source = ServerEndpoints.Default;
        return new ServerEndpoints
        {
            AuthHost = opts.GetOverrideEndPoint("auth", source.AuthHost, source.AuthPort, out int authPort) ?? source.AuthHost,
            AuthPort = opts.ApplyPort("auth", source.AuthPort),
            PunchHost = opts.GetOverrideEndPoint("punch", source.PunchHost, source.PunchPort, out _) ?? source.PunchHost,
            PunchPort = opts.ApplyPort("punch", source.PunchPort),
            RelayHost = opts.GetOverrideEndPoint("relay", source.RelayHost, source.RelayPort, out _) ?? source.RelayHost,
            RelayPort = opts.ApplyPort("relay", source.RelayPort),
            AuthUseTls = source.AuthUseTls,
            AuthCertSha256Pins = source.AuthCertSha256Pins,
            PunchSigningPublicKeys = source.PunchSigningPublicKeys,
            RequireE2E = source.RequireE2E,
            E2EHandshakeTimeoutMs = source.E2EHandshakeTimeoutMs,
            DirectHandshakeTimeoutMs = source.DirectHandshakeTimeoutMs,
        };
    }

    private static IKeyProtector? ResolveProtector(CliOptions opts)
    {
        if (opts.Has("dev-plaintext-key"))
        {
            Console.Error.WriteLine("[agent-cli] 警告：使用明文密钥保护器（仅限跨平台测试，生产请使用 Windows DPAPI）");
            return new PassThroughProtector();
        }
        return null;
    }

    private static Action<string> MakeLog(string prefix) => msg =>
    {
        Console.WriteLine($"[{prefix} {DateTimeOffset.Now:HH:mm:ss}] {msg}");
        Console.Out.Flush();
    };

    private static async Task<int> RunHostAsync(CliOptions opts)
    {
        string deviceId = opts.GetEnv("device", "P2P_DEVICE_ID");
        string deviceSecret = opts.GetEnv("secret", "P2P_DEVICE_SECRET");
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(deviceSecret))
        {
            throw new ArgumentException("host 需要 --device <id> --secret <secret>（或环境变量 P2P_DEVICE_ID/P2P_DEVICE_SECRET）");
        }
        var settings = new HostSettings
        {
            HostId = deviceId,
            AgentEnabled = true,
            AdminAllowed = opts.Has("admin-allowed"),
            ConfirmTimeoutMs = opts.GetInt("confirm-timeout-sec", 60) * 1000,
        };
        if (opts.TryGet("audit-dir", out string? auditDir) && !string.IsNullOrEmpty(auditDir))
        {
            settings.AuditDirectory = auditDir;
        }
        var options = new AgentHostRunnerOptions
        {
            HostSettings = settings,
            DeviceId = deviceId,
            DeviceSecret = deviceSecret,
            Endpoints = BuildEndpoints(opts),
            IdentityKeyPath = opts.TryGet("identity", out string? identityPath) ? identityPath : null,
            KeyProtector = ResolveProtector(opts),
            Log = MakeLog("host"),
        };
        await using var runner = new AgentHostRunner(options);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.WriteLine($"HOST_READY device={deviceId} identityFingerprint={DeviceIdentity.FingerprintOf(runner.Identity.PublicKeyBase64Url)[..16]}… audit={settings.AuditDirectory}");
        Console.Out.Flush();
        await runner.RunAsync(cts.Token).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunControllerAsync(CliOptions opts)
    {
        string deviceId = opts.GetEnv("device", "P2P_DEVICE_ID");
        string deviceSecret = opts.GetEnv("secret", "P2P_DEVICE_SECRET");
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(deviceSecret))
        {
            throw new ArgumentException("controller 需要 --device <本机设备码> --secret <本机 device_secret>");
        }
        string allowedText = opts.Get("allowed", string.Empty);
        string[] allowed = allowedText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (allowed.Length == 0)
        {
            throw new ArgumentException("controller 需要 --allowed <目标设备码,...>（空列表不允许任何设备）");
        }
        ServerEndpoints endpoints = BuildEndpoints(opts);
        string accountToken = opts.Get("account-token", string.Empty);
        string? tokenSource = "arg";
        if (string.IsNullOrEmpty(accountToken))
        {
            string user = opts.Get("user", string.Empty);
            string password = opts.Get("password", string.Empty);
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
            {
                throw new ArgumentException("controller 需要 --account-token 或 --user/--password（Auth 登录）");
            }
            await using var auth = new AuthClient(endpoints);
            LoginResult login = await auth.LoginAsync(user, password).ConfigureAwait(false);
            if (!login.Ok || string.IsNullOrEmpty(login.Token))
            {
                throw new InvalidOperationException($"Auth 登录失败: {login.Error}");
            }
            accountToken = login.Token;
            tokenSource = "login";
        }
        var settings = new AgentSettings
        {
            ListenHost = "127.0.0.1",
            ListenPort = opts.GetInt("port", 47821),
            AllowedDeviceIds = allowed.ToList(),
            CurrentDeviceId = deviceId,
            AllowAdminRequest = opts.Has("allow-admin-request"),
        };
        if (opts.TryGet("audit-dir", out string? auditDir) && !string.IsNullOrEmpty(auditDir))
        {
            settings.AuditDirectory = auditDir;
        }
        string? identityPath = opts.TryGet("identity", out string? ip) ? ip : null;
        IKeyProtector? protector = ResolveProtector(opts);
        DeviceIdentity identity = DeviceIdentityStore.LoadOrCreate(identityPath, protector);
        string harnessApprovalMode = opts.Get("harness-approval", "prompt").ToLowerInvariant();
        var runnerOptions = new AgentControllerRunnerOptions
        {
            Settings = settings,
            DeviceId = deviceId,
            DeviceSecret = deviceSecret,
            AccountToken = accountToken,
            Identity = identity,
            Endpoints = endpoints,
            TokenProtector = protector,
            TokenPath = opts.TryGet("token-file", out string? tf) ? tf : null,
            Log = MakeLog("controller"),
            RequireHarnessApproval = harnessApprovalMode != "off",
        };
        await using var runner = new AgentControllerRunner(runnerOptions);
        if (runner.HarnessGate is { } gate)
        {
            // P1-06：审批回调可能在多个连接线程并发触发，CLI 统一串行化读取，保证输入归属唯一
            using var approvalLock = new SemaphoreSlim(1, 1);
            gate.ApprovalRequired += request =>
            {
                approvalLock.Wait();
                try
                {
                    // 首次接入授权（UI §5.6）：生产由 WPF 弹窗确认；CLI 支持 prompt（默认控制台）/ auto（自动化测试）/ deny
                    Console.WriteLine($"[controller] HARNESS_APPROVAL_REQUIRED 进程={request.Process.ProcessName} pid={request.Process.Pid} path={request.Process.ExecutablePath} tokenFp={HarnessFingerprint.ShortTokenFingerprint(request.TokenFingerprint)}");
                    bool approve = false;
                    if (harnessApprovalMode == "auto")
                    {
                        approve = true;
                    }
                    else if (harnessApprovalMode == "prompt")
                    {
                        Console.Write($"允许该 Harness 接入？允许设备=[{string.Join(",", allowed)}] 输入 y 允许，其他拒绝: ");
                        Console.Out.Flush();
                        try
                        {
                            string? line = Console.ReadLine();
                            approve = string.Equals(line?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(line?.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
                        }
                        catch
                        {
                            approve = false;
                        }
                    }
                    if (approve)
                    {
                        HarnessAuthorization? auth = gate.Approve(request, allowed);
                        Console.WriteLine(auth is null ? "[controller] 授权请求已过期（Token 已轮换），未写入授权" : "[controller] 已允许 Harness 接入");
                    }
                    else
                    {
                        gate.Deny(request, "cli_rejected");
                        Console.WriteLine("[controller] 已拒绝本次 Harness 接入（冷却后可重新触发审批，Harness 持续收到 403 HARNESS_APPROVAL_REQUIRED）");
                    }
                }
                finally
                {
                    approvalLock.Release();
                }
            };
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.WriteLine($"[controller] 账号 token 来源={tokenSource}；log 中不输出账号 token/设备密钥");
        await runner.StartAsync(cts.Token).ConfigureAwait(false);
        Console.WriteLine($"AGENT_API_READY url=http://127.0.0.1:{runner.Port} token={runner.Token} controller={deviceId}");
        Console.Out.Flush();
        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }


    private static int VerifyAudit(CliOptions opts)
    {
        string dir = opts.Require("dir");
        string type = opts.Get("type", "auto").ToLowerInvariant();
        if (type == "auto")
        {
            bool hasHost = Directory.Exists(dir) && Directory.EnumerateFiles(dir, "agent-host-*.jsonl").Any();
            bool hasCtrl = Directory.Exists(dir) && Directory.EnumerateFiles(dir, "agent-controller-*.jsonl").Any();
            if (hasHost && !hasCtrl)
            {
                type = "host";
            }
            else if (hasCtrl && !hasHost)
            {
                type = "controller";
            }
            else if (hasHost && hasCtrl)
            {
                int hostRc = VerifyAuditType(dir, "host");
                int ctrlRc = VerifyAuditType(dir, "controller");
                return hostRc == 0 && ctrlRc == 0 ? 0 : 1;
            }
            else
            {
                Console.Error.WriteLine("AUDIT_VERIFY FAIL 未找到 agent-host-*.jsonl 或 agent-controller-*.jsonl");
                return 1;
            }
        }
        return VerifyAuditType(dir, type);
    }

    private static int VerifyAuditType(string dir, string type)
    {
        string ns;
        string pattern;
        if (type == "host")
        {
            ns = "host";
            pattern = "agent-host-*.jsonl";
        }
        else if (type == "controller" || type == "ctrl")
        {
            ns = "controller";
            pattern = "agent-controller-*.jsonl";
        }
        else
        {
            Console.Error.WriteLine($"AUDIT_VERIFY FAIL 未知类型 {type}（应为 host/controller/auto）");
            return 1;
        }
        P2PRemote.Session.Security.AuditVerificationResult result = P2PRemote.Session.Security.AuditChain.VerifyDirectory(dir, pattern, ns);
        if (result.Ok)
        {
            Console.WriteLine($"AUDIT_VERIFY PASS type={ns} entries={result.EntriesChecked} files={result.FilesChecked} firstSeq={result.FirstSeq} lastSeq={result.LastSeq} head={result.LastHash}");
            return 0;
        }
        Console.Error.WriteLine($"AUDIT_VERIFY FAIL type={ns} entries={result.EntriesChecked} files={result.FilesChecked} error={result.Error}");
        foreach (string err in result.Errors)
        {
            Console.Error.WriteLine("  - " + err);
        }
        return 1;
    }

    private static async Task<int> RunHarnessAsync(CliOptions opts)
    {
        string url = opts.Require("url");
        string token = opts.Require("token");
        string deviceId = opts.Require("device");
        string command = opts.Require("command");
        string shell = opts.Get("shell", "powershell");
        string? cwd = opts.TryGet("cwd", out string? cwdOpt) ? cwdOpt : null;
        int jobTimeoutMs = opts.GetInt("timeout-ms", 60_000);
        int waitTimeoutMs = opts.GetInt("wait-timeout-ms", 180_000);

        using var http = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        async Task<(int Status, JsonElement Body, string Raw)> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var req = new HttpRequestMessage(method, path.TrimStart('/'));
            if (body is not null)
            {
                string json = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            JsonElement root = default;
            try
            {
                using var doc = JsonDocument.Parse(text);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
            return ((int)resp.StatusCode, root, text);
        }

        var health = await SendAsync(HttpMethod.Get, "v1/health").ConfigureAwait(false);
        for (int retry = 0; retry < 60 && health.Status == 403 && health.Body.ValueKind == JsonValueKind.Object &&
            health.Body.TryGetProperty("code", out var gateCode) && gateCode.GetString() == "HARNESS_APPROVAL_REQUIRED"; retry++)
        {
            Console.WriteLine("health: HTTP 403 HARNESS_APPROVAL_REQUIRED（等待本机用户在被控端/控制端确认，重试中…）");
            await Task.Delay(500).ConfigureAwait(false);
            health = await SendAsync(HttpMethod.Get, "v1/health").ConfigureAwait(false);
        }
        Console.WriteLine($"health: HTTP {health.Status} {health.Raw}");
        if (health.Status != 200)
        {
            Console.Error.WriteLine("HARNESS_RESULT FAIL health");
            return 1;
        }
        var sub = await SendAsync(HttpMethod.Post, "v1/sessions", new { deviceId, waitMs = 30000 }).ConfigureAwait(false);
        Console.WriteLine($"session: HTTP {sub.Status} {sub.Raw}");
        if (sub.Status is not (200 or 201) || !sub.Body.TryGetProperty("sessionId", out var sidEl))
        {
            Console.Error.WriteLine("HARNESS_RESULT FAIL session");
            return 1;
        }
        string sessionId = sidEl.GetString() ?? string.Empty;
        var exec = await SendAsync(HttpMethod.Post, $"v1/sessions/{sessionId}/exec", new
        {
            command,
            shell,
            cwd,
            timeoutMs = jobTimeoutMs,
            idempotencyKey = "agentcli-" + Guid.NewGuid().ToString("N"),
            reason = "P2PRemote.AgentCli 模拟 Harness 调用",
        }).ConfigureAwait(false);
        Console.WriteLine($"exec: HTTP {exec.Status} {exec.Raw}");
        if (exec.Status != 202 || !exec.Body.TryGetProperty("jobId", out var jidEl))
        {
            await SendAsync(HttpMethod.Delete, $"v1/sessions/{sessionId}").ConfigureAwait(false);
            Console.Error.WriteLine("HARNESS_RESULT FAIL exec");
            return 1;
        }
        string jobId = jidEl.GetString() ?? string.Empty;

        var sw = Stopwatch.StartNew();
        long afterSeq = 0;
        string state = "unknown";
        int? exitCode = null;
        string? errorCode = null;
        string? lastState = null;
        while (sw.ElapsedMilliseconds < waitTimeoutMs)
        {
            var (outStatus, outBody, _) = await SendAsync(HttpMethod.Get, $"v1/jobs/{jobId}/output?afterSeq={afterSeq}").ConfigureAwait(false);
            if (outStatus == 200 && outBody.TryGetProperty("chunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in chunks.EnumerateArray())
                {
                    string stream = c.TryGetProperty("stream", out var st) ? st.GetString() ?? "stdout" : "stdout";
                    string encoding = c.TryGetProperty("encoding", out var en) ? en.GetString() ?? "utf-8" : "utf-8";
                    string data = c.TryGetProperty("data", out var da) ? da.GetString() ?? string.Empty : string.Empty;
                    string text = encoding == "base64" ? SafeBase64ToText(data) : data;
                    if (stream == "stderr")
                    {
                        Console.Error.Write(text);
                        Console.Error.Flush();
                    }
                    else
                    {
                        Console.Out.Write(text);
                        Console.Out.Flush();
                    }
                }
                if (outBody.TryGetProperty("nextSeq", out var next) && next.TryGetInt64(out long nextSeq))
                {
                    afterSeq = nextSeq;
                }
            }
            var (_, jobBody, _) = await SendAsync(HttpMethod.Get, $"v1/jobs/{jobId}").ConfigureAwait(false);
            if (jobBody.TryGetProperty("job", out var job))
            {
                string newState = job.TryGetProperty("state", out var se) ? se.GetString() ?? "unknown" : "unknown";
                if (newState != lastState)
                {
                    Console.WriteLine($"JOB state={newState}");
                    Console.Out.Flush();
                    lastState = newState;
                }
                if (newState is "exited" or "denied" or "cancelled" or "timeout" or "failed")
                {
                    state = newState;
                    if (job.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number)
                    {
                        exitCode = ec.GetInt32();
                    }
                    if (job.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object &&
                        err.TryGetProperty("code", out var codeEl))
                    {
                        errorCode = codeEl.GetString();
                    }
                    break;
                }
            }
            await Task.Delay(150).ConfigureAwait(false);
        }
        await SendAsync(HttpMethod.Delete, $"v1/sessions/{sessionId}").ConfigureAwait(false);
        bool ok = state == "exited" && exitCode == 0;
        Console.WriteLine();
        Console.WriteLine($"HARNESS_RESULT {(ok ? "PASS" : "FAIL")} state={state} exitCode={exitCode?.ToString() ?? "null"} job={jobId}" +
                          (errorCode is null ? string.Empty : $" error={errorCode}"));
        return ok ? 0 : 1;
    }

    private static string SafeBase64ToText(string base64)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }
}

internal sealed class CliOptions
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static CliOptions Parse(IEnumerable<string> args)
    {
        var options = new CliOptions();
        var list = args.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            string arg = list[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }
            string? value = null;
            if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = list[++i];
            }
            options._values[arg[2..]] = value;
        }
        return options;
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string Require(string name) => TryGet(name, out string? value) && !string.IsNullOrEmpty(value)
        ? value
        : throw new ArgumentException($"缺少参数 --{name}");

    public string Get(string name, string defaultValue) =>
        TryGet(name, out string? value) && !string.IsNullOrEmpty(value) ? value : defaultValue;

    public string GetEnv(string name, string envName) =>
        Get(name, Environment.GetEnvironmentVariable(envName) ?? string.Empty);

    public int GetInt(string name, int defaultValue) =>
        TryGet(name, out string? value) && int.TryParse(value, out int parsed) ? parsed : defaultValue;

    public bool TryGet(string name, out string? value) => _values.TryGetValue(name, out value);

    /// <summary>host:port → 返回 host，并通过 out 输出端口（未给端口则沿用默认端口）。</summary>
    public string? GetOverrideEndPoint(string name, string defaultHost, int defaultPort, out int port)
    {
        port = defaultPort;
        if (!TryGet(name, out string? value) || string.IsNullOrEmpty(value))
        {
            return null;
        }
        int idx = value.LastIndexOf(':');
        if (idx > 0 && int.TryParse(value[(idx + 1)..], out int parsed))
        {
            port = parsed;
            return value[..idx];
        }
        return value;
    }

    public int ApplyPort(string name, int defaultPort)
    {
        if (!TryGet(name, out string? value) || string.IsNullOrEmpty(value))
        {
            return defaultPort;
        }
        int idx = value.LastIndexOf(':');
        if (idx > 0 && int.TryParse(value[(idx + 1)..], out int parsed))
        {
            return parsed;
        }
        return defaultPort;
    }
}
