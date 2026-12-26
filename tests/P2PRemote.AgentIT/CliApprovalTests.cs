using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using P2PRemote.AgentCli;
using P2PRemote.ProtocolIT;
using P2PRemote.Session;
using P2PRemote.Session.Auth;

namespace P2PRemote.AgentIT;

/// <summary>
/// BLK-01 CLI 审批回归（Linux + Windows）：真实启动 P2PRemote.AgentCli controller 子进程，
/// 通过本机 HTTP 触发 HARNESS_APPROVAL_REQUIRED，验证 --harness-approval prompt/auto/deny 均能正常处理
/// （不会因审批处理器提前 Dispose 抛 ObjectDisposedException 而被吞掉导致永久 403）。
/// </summary>
internal static class CliApprovalTests
{
    private static string? ResolveCliCommand(out string? prefixArg)
    {
        string dll = typeof(CliHarnessApprovalHandler).Assembly.Location;
        string dir = Path.GetDirectoryName(dll) ?? string.Empty;
        string apphost = Path.Combine(dir, OperatingSystem.IsWindows() ? "P2PRemote.AgentCli.exe" : "P2PRemote.AgentCli");
        if (File.Exists(apphost))
        {
            prefixArg = null;
            return apphost;
        }
        prefixArg = dll;
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath) &&
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }
        if (File.Exists("/home/trae/dotnet/dotnet"))
        {
            return "/home/trae/dotnet/dotnet";
        }
        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (string cell in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(cell.Trim(), exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return exeName;
    }

    private sealed class CliProcess : IAsyncDisposable
    {
        public required Process Process { get; init; }
        public required StringBuilder Stdout { get; init; }
        public required StringBuilder Stderr { get; init; }
        public required object Gate { get; init; }
        public required string BaseUrl { get; init; }
        public required string Token { get; init; }

        public string OutText
        {
            get { lock (Gate) return Stdout.ToString(); }
        }

        public string ErrText
        {
            get { lock (Gate) return Stderr.ToString(); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            try
            {
                Process.Dispose();
            }
            catch
            {
            }
        }
    }

    private static async Task<(CliProcess? Cli, string? Error)> StartControllerAsync(
        string mode,
        string authHost,
        int authPort,
        string deviceId,
        string deviceSecret,
        string accountToken,
        string workDir)
    {
        string command = ResolveCliCommand(out string? prefixArg) ?? "dotnet";
        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (prefixArg is not null)
        {
            psi.ArgumentList.Add(prefixArg);
        }
        foreach (string arg in new[]
        {
            "controller",
            "--device", deviceId,
            "--secret", deviceSecret,
            "--allowed", "222222222",
            "--account-token", accountToken,
            "--port", "0",
            "--auth", $"{authHost}:{authPort}",
            "--dev-plaintext-auth",
            "--dev-plaintext-key",
            "--identity", Path.Combine(workDir, "identity.key"),
            "--token-file", Path.Combine(workDir, "api-token.dat"),
            "--audit-dir", Path.Combine(workDir, "audit"),
            "--harness-approval", mode,
        })
        {
            psi.ArgumentList.Add(arg);
        }
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        object gate = new();
        var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (gate) stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (gate) stderr.AppendLine(e.Data);
            }
        };
        try
        {
            if (!process.Start())
            {
                return (null, "无法启动 AgentCli 进程");
            }
        }
        catch (Exception ex)
        {
            return (null, $"启动 AgentCli 失败: {ex.Message}");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        string readyText;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            lock (gate) readyText = stdout.ToString();
            if (readyText.Contains("AGENT_API_READY", StringComparison.Ordinal))
            {
                break;
            }
            if (process.HasExited)
            {
                string err;
                lock (gate) err = stderr.ToString();
                try { process.Dispose(); } catch { }
                return (null, $"AgentCli 提前退出 exit={process.ExitCode}: {err.Trim()} | out={readyText.Trim()}");
            }
            if (sw.ElapsedMilliseconds > 20000)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.Dispose(); } catch { }
                return (null, $"等待 AGENT_API_READY 超时: out={readyText.Trim()} err={stderr}".Trim());
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        string url = string.Empty;
        string token = string.Empty;
        foreach (string line in readyText.Split('\n'))
        {
            if (!line.Contains("AGENT_API_READY", StringComparison.Ordinal))
            {
                continue;
            }
            int urlIdx = line.IndexOf("url=", StringComparison.Ordinal);
            int tokenIdx = line.IndexOf("token=", StringComparison.Ordinal);
            if (urlIdx >= 0)
            {
                string rest = line[(urlIdx + 4)..];
                url = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            }
            if (tokenIdx >= 0)
            {
                string rest = line[(tokenIdx + 6)..];
                token = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            }
        }
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { process.Dispose(); } catch { }
            return (null, $"AGENT_API_READY 解析失败: {readyText.Trim()}");
        }
        return (new CliProcess { Process = process, Stdout = stdout, Stderr = stderr, Gate = gate, BaseUrl = url, Token = token }, null);
    }

    private static async Task<bool> WaitForTextAsync(Func<string> getText, string needle, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (getText().Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return getText().Contains(needle, StringComparison.Ordinal);
    }

    private sealed class HttpResult
    {
        public int Status { get; init; }
        public string Body { get; init; } = string.Empty;
        public string? Code { get; init; }
    }

    private static async Task<HttpResult> GetHealthAsync(HttpClient http)
    {
        using HttpResponseMessage resp = await http.GetAsync("v1/health").ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        string? code = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("code", out var c))
            {
                code = c.GetString();
            }
        }
        catch
        {
        }
        return new HttpResult { Status = (int)resp.StatusCode, Body = body, Code = code };
    }

    public static async Task RunAsync(Action<string, bool, string?> check)
    {
        // auto / prompt(y) / deny 三档逐一启动真实 CLI 子进程；每次使用独立 Mock Auth 与临时目录
        foreach (string mode in new[] { "auto", "prompt", "deny" })
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "p2prm-cli-" + mode + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string checkName = $"blk01-cli-approval-{mode}";
            CliProcess? cli = null;
            try
            {
                var authState = new MockAuthState();
                await using var authServer = new MockAuthServer(authState, new MockAuthOptions { UseTls = false, FeatureE2e = true, E2eMinClientVersion = "0.3.0" });
                var endpoints = new ServerEndpoints
                {
                    AuthHost = "127.0.0.1",
                    AuthPort = authServer.Port,
                    AuthUseTls = false,
                    RequireE2E = false,
                };
                await using var authClient = new AuthClient(endpoints);
                string suffix = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
                string username = "cli_" + suffix;
                AuthResult reg = await authClient.RegisterAsync(username, "test123456", CancellationToken.None).ConfigureAwait(false);
                LoginResult login = await authClient.LoginAsync(username, "test123456", CancellationToken.None).ConfigureAwait(false);
                AuthResult created = await authClient.CreateDeviceAsync(login.Token!, CancellationToken.None).ConfigureAwait(false);
                if (!reg.Ok || !login.Ok || !created.Ok || string.IsNullOrEmpty(created.DeviceId) || string.IsNullOrEmpty(created.DeviceSecret))
                {
                    check(checkName, false, $"mock auth 准备失败: reg={reg.Error} login={login.Error} dev={created.Error}");
                    continue;
                }

                (CliProcess? started, string? startError) = await StartControllerAsync(
                    mode, "127.0.0.1", authServer.Port, created.DeviceId!, created.DeviceSecret!, login.Token!, tempDir).ConfigureAwait(false);
                cli = started;
                if (cli is null)
                {
                    check(checkName, false, startError ?? "CLI 启动失败");
                    continue;
                }
                using var http = new HttpClient { BaseAddress = new Uri(cli.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cli.Token);
                HttpResult first = await GetHealthAsync(http).ConfigureAwait(false);
                bool firstRejected = first.Status == 403 && first.Code == "HARNESS_APPROVAL_REQUIRED";
                bool promptShown = await WaitForTextAsync(() => cli.OutText, "HARNESS_APPROVAL_REQUIRED 进程=", 5000).ConfigureAwait(false);
                bool approved = false;
                bool resultTextOk;
                if (mode == "prompt")
                {
                    // prompt 文本以无换行方式写出（等待 y 输入），OutputDataReceived 按行回调不会立刻看到它；
                    // 在 HARNESS_APPROVAL_REQUIRED 行出现后等待处理线程进入 ReadLine，再写入 y。
                    await Task.Delay(150).ConfigureAwait(false);
                    await cli.Process.StandardInput.WriteLineAsync("y").ConfigureAwait(false);
                    await cli.Process.StandardInput.FlushAsync().ConfigureAwait(false);
                    resultTextOk = await WaitForTextAsync(() => cli.OutText, "已允许 Harness 接入", 5000).ConfigureAwait(false);
                    approved = resultTextOk;
                    if (approved)
                    {
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 5000)
                        {
                            HttpResult retry = await GetHealthAsync(http).ConfigureAwait(false);
                            if (retry.Status == 200)
                            {
                                approved = true;
                                break;
                            }
                            approved = false;
                            await Task.Delay(100).ConfigureAwait(false);
                        }
                    }
                }
                else if (mode == "auto")
                {
                    approved = await WaitForTextAsync(() => cli.OutText, "已允许 Harness 接入", 5000).ConfigureAwait(false);
                    if (approved)
                    {
                        var sw = Stopwatch.StartNew();
                        bool ok200 = false;
                        while (sw.ElapsedMilliseconds < 5000)
                        {
                            HttpResult retry = await GetHealthAsync(http).ConfigureAwait(false);
                            if (retry.Status == 200)
                            {
                                ok200 = true;
                                break;
                            }
                            await Task.Delay(100).ConfigureAwait(false);
                        }
                        approved = ok200;
                    }
                    resultTextOk = approved;
                }
                else
                {
                    resultTextOk = await WaitForTextAsync(() => cli.OutText, "已拒绝本次 Harness 接入", 5000).ConfigureAwait(false);
                    HttpResult afterDeny = await GetHealthAsync(http).ConfigureAwait(false);
                    approved = resultTextOk && afterDeny.Status == 403 && afterDeny.Code == "HARNESS_APPROVAL_REQUIRED";
                }
                string outText = cli.OutText;
                bool noDisposedError = !outText.Contains("ObjectDisposedException", StringComparison.Ordinal) &&
                                       !cli.ErrText.Contains("ObjectDisposedException", StringComparison.Ordinal);
                bool ok = firstRejected && promptShown && resultTextOk && approved && noDisposedError;
                string detail = $"first={first.Status}/{first.Code} promptShown={promptShown} resultText={resultTextOk} approved={approved} noOde={noDisposedError} err={cli.ErrText.Trim()}";
                check(checkName, ok, detail);
            }
            catch (Exception ex)
            {
                check(checkName, false, $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (cli is not null)
                {
                    await cli.DisposeAsync().ConfigureAwait(false);
                }
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }
}
