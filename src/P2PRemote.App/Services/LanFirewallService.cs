using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using P2PRemote.Session.Diagnostics;

namespace P2PRemote.App.Services;

public sealed record LanFirewallStatus(
    bool Supported,
    IReadOnlyList<string> ActiveProfiles,
    IReadOnlyList<string> InstalledRules,
    string Summary,
    string? Error);

public sealed record LanFirewallInstallResult(
    bool Ok,
    bool Cancelled,
    IReadOnlyList<string> InstalledRules,
    string Summary,
    string? Error);

/// <summary>
/// LAN 直连防火墙助手：检测当前网络 Profile 的 UDP 47820 规则，并在用户确认后以 UAC 提权添加
/// 当前 Profile 的入站规则（Private 放行；Public 仅限 LocalSubnet；可选程序规则）。
/// 与 scripts/windows/install-lan-firewall.ps1 使用同一规则命名。
/// </summary>
public static class LanFirewallService
{
    public const int Port = 47820;
    public const string PublicRuleName = "P2PRemote LAN Direct (UDP 47820, Public, LocalSubnet)";
    public const string PrivateRuleName = "P2PRemote LAN Direct (UDP 47820, Private)";
    public const string DomainRuleName = "P2PRemote LAN Direct (UDP 47820, Domain)";
    public const string ProgramRulePrefix = "P2PRemote App LAN Direct (UDP 47820";

    public static async Task<LanFirewallStatus> DetectAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LanFirewallStatus(false, Array.Empty<string>(), Array.Empty<string>(), "非 Windows 系统不适用", null);
        }
        const string script = """
            $ErrorActionPreference='SilentlyContinue'
            $profiles = @(Get-NetConnectionProfile | ForEach-Object { $_.NetworkCategory.ToString() } | Sort-Object -Unique)
            $rules = @(Get-NetFirewallRule | Where-Object { $_.DisplayName -like 'P2PRemote*LAN Direct*' -and $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' } | ForEach-Object {
                $pf = $_ | Get-NetFirewallPortFilter
                if ($pf.Protocol -eq 'UDP' -and [string]$pf.LocalPort -eq '47820') {
                    [pscustomobject]@{ Name=$_.DisplayName; Profile=[string]$_.Profile; Program=[string](($_ | Get-NetFirewallApplicationFilter).Program) }
                }
            })
            [pscustomobject]@{ Profiles=$profiles; Rules=$rules } | ConvertTo-Json -Depth 5 -Compress
            """;
        (bool ok, string stdout, string stderr) = await RunPowerShellAsync(script, elevated: false, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
        {
            return new LanFirewallStatus(true, Array.Empty<string>(), Array.Empty<string>(),
                "无法检测防火墙规则（可稍后重试）", string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim());
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(stdout.Trim());
            JsonElement root = doc.RootElement;
            var profiles = ReadStringArray(root, "Profiles");
            var rules = new List<string>();
            if (root.TryGetProperty("Rules", out JsonElement rulesEl))
            {
                if (rulesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in rulesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("Name", out JsonElement n) && n.ValueKind == JsonValueKind.String)
                        {
                            rules.Add(n.GetString() ?? string.Empty);
                        }
                    }
                }
                else if (rulesEl.ValueKind == JsonValueKind.Object && rulesEl.TryGetProperty("Name", out JsonElement n2) && n2.ValueKind == JsonValueKind.String)
                {
                    rules.Add(n2.GetString() ?? string.Empty);
                }
            }
            string profileText = profiles.Count == 0 ? "未知" : string.Join("/", profiles);
            string summary = rules.Count == 0
                ? $"当前网络：{profileText} · 防火墙规则：未检测到 UDP {Port} 入站规则"
                : $"当前网络：{profileText} · 防火墙规则：已配置（{string.Join("；", rules)}）";
            return new LanFirewallStatus(true, profiles, rules, summary, null);
        }
        catch (Exception ex)
        {
            return new LanFirewallStatus(true, Array.Empty<string>(), Array.Empty<string>(), "防火墙规则检测解析失败", ex.Message);
        }
    }

    /// <summary>在用户已确认后调用：UAC 提权为当前活动 Profile 添加 UDP 47820 入站规则（Public 仅 LocalSubnet）。</summary>
    public static async Task<LanFirewallInstallResult> InstallForCurrentProfileAsync(string? programPath, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new LanFirewallInstallResult(false, false, Array.Empty<string>(), "非 Windows 系统不适用", "unsupported");
        }
        string program = string.IsNullOrWhiteSpace(programPath) ? string.Empty : Path.GetFullPath(programPath);
        string escapedProgram = program.Replace("'", "''");
        string resultFile = Path.Combine(Path.GetTempPath(), "p2premote-fw-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        string escapedResultFile = resultFile.Replace("'", "''");
        string script = $$"""
            $ErrorActionPreference='Stop'
            $resultFile = '{{escapedResultFile}}'
            try {
            $program = '{{escapedProgram}}'
            $cats = @(Get-NetConnectionProfile | ForEach-Object { $_.NetworkCategory.ToString() } | Sort-Object -Unique)
            if ($cats.Count -eq 0) { throw '未检测到活动的网络连接（Get-NetConnectionProfile 为空）' }
            function New-LanRule([string]$name, [string]$profile, [string]$remote, [string]$prog) {
                Remove-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue
                $params = @{
                    DisplayName = $name
                    Description = "P2PRemote LAN Direct discovery/ARQ (UDP 47820, $profile$(if ($remote -eq 'LocalSubnet') { ', LocalSubnet only' } else { '' }))"
                    Direction = 'Inbound'
                    Action = 'Allow'
                    Protocol = 'UDP'
                    LocalPort = 47820
                    Profile = $profile
                    Enabled = 'True'
                }
                if ($remote -ne '') { $params.RemoteAddress = $remote }
                if ($prog -ne '') { $params.Program = $prog }
                New-NetFirewallRule @params | Out-Null
            }
            $created = @()
            foreach ($c in $cats) {
                if ($c -eq 'Public') {
                    $name = 'P2PRemote LAN Direct (UDP 47820, Public, LocalSubnet)'
                    New-LanRule $name 'Public' 'LocalSubnet' ''
                    $created += $name
                } elseif ($c -eq 'Private') {
                    $name = 'P2PRemote LAN Direct (UDP 47820, Private)'
                    New-LanRule $name 'Private' '' ''
                    $created += $name
                } elseif ($c -eq 'DomainAuthenticated') {
                    $name = 'P2PRemote LAN Direct (UDP 47820, Domain)'
                    New-LanRule $name 'Domain' 'LocalSubnet' ''
                    $created += $name
                }
                if ($program -ne '') {
                    if ($c -eq 'Public') {
                        $pname = 'P2PRemote App LAN Direct (UDP 47820, Public, LocalSubnet)'
                        New-LanRule $pname 'Public' 'LocalSubnet' $program
                        $created += $pname
                    } elseif ($c -eq 'Private') {
                        $pname = 'P2PRemote App LAN Direct (UDP 47820, Private)'
                        New-LanRule $pname 'Private' '' $program
                        $created += $pname
                    } elseif ($c -eq 'DomainAuthenticated') {
                        $pname = 'P2PRemote App LAN Direct (UDP 47820, Domain)'
                        New-LanRule $pname 'Domain' 'LocalSubnet' $program
                        $created += $pname
                    }
                }
            }
            $resultText = 'INSTALLED=' + ($created -join ';')
            } catch {
            $resultText = 'ERROR=' + $_.Exception.Message
            }
            Set-Content -LiteralPath $resultFile -Value $resultText -Encoding UTF8
            """;
        var sw = Stopwatch.StartNew();
        (bool ok, _, string stderr, bool cancelled) = await RunPowerShellElevatedAsync(script, TimeSpan.FromSeconds(40), ct).ConfigureAwait(false);
        string resultText = string.Empty;
        try
        {
            if (File.Exists(resultFile))
            {
                resultText = File.ReadAllText(resultFile).Trim();
            }
        }
        catch
        {
        }
        finally
        {
            try
            {
                if (File.Exists(resultFile))
                {
                    File.Delete(resultFile);
                }
            }
            catch
            {
            }
        }
        var rules = new List<string>();
        if (resultText.StartsWith("INSTALLED=", StringComparison.Ordinal))
        {
            rules.AddRange(resultText["INSTALLED=".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        if (cancelled)
        {
            DiagnosticLog.Write("controller", "firewall_install_result", null, "FIREWALL_UAC_CANCELLED",
                ("ok", false), ("cancelled", true), ("elapsed_ms", sw.ElapsedMilliseconds));
            return new LanFirewallInstallResult(false, true, Array.Empty<string>(), "已取消管理员授权，未修改防火墙规则", "uac_cancelled");
        }
        if (!ok || rules.Count == 0)
        {
            string error = resultText.StartsWith("ERROR=", StringComparison.Ordinal)
                ? resultText["ERROR=".Length..].Trim()
                : string.IsNullOrWhiteSpace(stderr) ? "安装防火墙规则失败（可能被系统策略拒绝）" : stderr.Trim();
            DiagnosticLog.Write("controller", "firewall_install_result", null, "FIREWALL_INSTALL_FAILED",
                ("ok", false), ("error", DiagnosticMask.SafeText(error)), ("elapsed_ms", sw.ElapsedMilliseconds));
            return new LanFirewallInstallResult(false, false, Array.Empty<string>(), "安装防火墙规则失败：" + error, error);
        }
        string summary = $"已添加防火墙规则：{string.Join("；", rules)}";
        DiagnosticLog.Write("controller", "firewall_install_result", null, null,
            ("ok", true), ("rules", string.Join(";", rules)), ("elapsed_ms", sw.ElapsedMilliseconds));
        return new LanFirewallInstallResult(true, false, rules, summary, null);
    }

    private static List<string> ReadStringArray(JsonElement root, string name)
    {
        var list = new List<string>();
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return list;
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(item.GetString() ?? string.Empty);
                }
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            list.Add(el.GetString() ?? string.Empty);
        }
        return list;
    }

    private static string EncodeCommand(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    private static async Task<(bool Ok, string StdOut, string StdErr)> RunPowerShellAsync(string script, bool elevated, TimeSpan timeout, CancellationToken ct)
    {
        (bool ok, string stdout, string stderr, _) = await RunPowerShellElevatedAsync(script, timeout, ct, forceElevated: elevated).ConfigureAwait(false);
        return (ok, stdout, stderr);
    }

    private static async Task<(bool Ok, string StdOut, string StdErr, bool Cancelled)> RunPowerShellElevatedAsync(
        string script, TimeSpan timeout, CancellationToken ct, bool forceElevated = true)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + EncodeCommand(script),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (forceElevated)
            {
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.RedirectStandardOutput = false;
                psi.RedirectStandardError = false;
            }
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (false, string.Empty, "无法启动 powershell.exe", false);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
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
                return (false, string.Empty, "timeout", false);
            }
            if (psi.RedirectStandardOutput)
            {
                string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                return (process.ExitCode == 0, stdout, stderr, false);
            }
            return (process.ExitCode == 0, string.Empty, process.ExitCode == 0 ? string.Empty : $"exit={process.ExitCode}", false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, string.Empty, "uac_cancelled", true);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"{ex.GetType().Name}: {ex.Message}", false);
        }
    }
}
