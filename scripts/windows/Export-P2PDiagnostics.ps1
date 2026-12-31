<#
.SYNOPSIS
  P2PRemote 一键诊断导出（Windows PowerShell 5.1 / Win10/11，普通权限可运行；标 requires_admin 的项需管理员）。
.DESCRIPTION
  采集 App/Host 版本与进程角色、启动时间、脱敏配置、脱敏日志（≤50MB）、网络配置（IP/子网/网关/路由/网络位置）、
  UDP 47820 监听与相关防火墙规则、到 Punch/Relay/Auth 的连通性，打包 zip 到桌面或指定目录并打印绝对路径与文件清单。
  脱敏：token/密码/票据/密钥 → <redacted>，设备码保留后 3 位，账号保留首尾；不采集屏幕、剪贴板、文件内容、lan_identity 私钥种子。
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File Export-P2PDiagnostics.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File Export-P2PDiagnostics.ps1 -OutputDirectory C:\tmp
  powershell -NoProfile -ExecutionPolicy Bypass -File Export-P2PDiagnostics.ps1 -OutputPath C:\tmp\diag.zip -NoPause
#>
[CmdletBinding()]
param(
    [string]$OutputPath = "",
    [string]$OutputDirectory = "",
    [string]$ConfigPath = "",
    [string]$LogDirectory = "",
    [string]$AuthHost = "8.163.29.60",
    [int]$AuthPort = 10163,
    [string]$PunchHost = "47.114.87.165",
    [int]$PunchPort = 3478,
    [string]$RelayHost = "47.114.87.165",
    [int]$RelayPort = 63187,
    [int]$MaxLogBytes = 52428800,
    [switch]$NoPause
)

$ErrorActionPreference = "Continue"
Add-Type -AssemblyName System.IO.Compression -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue

$script:Warnings = New-Object System.Collections.Generic.List[string]
$script:Summary = New-Object System.Collections.Generic.List[string]
$script:Utf8 = New-Object System.Text.UTF8Encoding($false)
$script:Stage = Join-Path ([System.IO.Path]::GetTempPath()) ("P2PRemote-diag-" + [Guid]::NewGuid().ToString("N").Substring(0, 10))
$script:IsAdmin = $false
try {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    $script:IsAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
} catch { $script:IsAdmin = $false }

# ===== 脱敏 =====
function Mask-Device([string]$value) {
    if ([string]::IsNullOrEmpty($value)) { return "-" }
    $trimmed = $value.Trim()
    if ($trimmed.Length -le 3) { return ("*" * $trimmed.Length) }
    return ("*" * ($trimmed.Length - 3)) + $trimmed.Substring($trimmed.Length - 3)
}
function Mask-Account([string]$value) {
    if ([string]::IsNullOrEmpty($value)) { return "-" }
    $trimmed = $value.Trim()
    if ($trimmed.Length -le 1) { return "*" }
    if ($trimmed.Length -eq 2) { return $trimmed.Substring(0, 1) + "*" }
    return $trimmed.Substring(0, 1) + "***" + $trimmed.Substring($trimmed.Length - 1, 1)
}
function Mask-Text([string]$text) {
    if ([string]::IsNullOrEmpty($text)) { return "" }
    $s = [regex]::Replace($text, '(?i)(?<![A-Za-z0-9_])(password|passwd|pwd|token|ticket|secret|device_secret|account_token|connection_password|authorization)"?\s*[=:]\s*("[^"]*"|''[^'']*''|[^\s,;]+)', { param($m) $m.Groups[1].Value + "=<redacted>" })
    $s = [regex]::Replace($s, '(账号|username|account|owner)\s*[=:]\s*([^\s,;，。）)=]+)', { param($m) $m.Groups[1].Value + "=" + (Mask-Account $m.Groups[2].Value.Trim('"', "'")) })
    $s = [regex]::Replace($s, '(?i)\b(device_id|device|target|requester|controller)\s*[=:]\s*([A-Za-z0-9_-]{4,})', { param($m) $m.Groups[1].Value + "=" + (Mask-Device $m.Groups[2].Value) })
    $s = [regex]::Replace($s, '(?i)([\\/](?:Users|home)[\\/])([^\\/\s"'']+)', { param($m) $m.Groups[1].Value + (Mask-Account $m.Groups[2].Value) })
    $s = [regex]::Replace($s, '(?<![\dA-Za-z])\d{9}(?![\dA-Za-z])', { param($m) Mask-Device $m.Value })
    $s = [regex]::Replace($s, '[A-Fa-f0-9]{32,}', '<redacted>')
    $s = [regex]::Replace($s, '[A-Za-z0-9+/_-]{48,}={0,2}', '<redacted>')
    return $s
}
function Test-SecretKey([string]$key) {
    $norm = ($key -replace '[^A-Za-z0-9]', '').ToLowerInvariant()
    return ($norm -match 'secret|token|password|passwd|ticket|privatekey|signature|authorization|cookie|credential')
}
function Test-DeviceIdKey([string]$key) {
    $norm = ($key -replace '[^A-Za-z0-9]', '').ToLowerInvariant()
    return ($norm -in @('deviceid','targetdeviceid','controllerdeviceid','requesterdeviceid','devid','localdeviceid'))
}
function Test-AccountKey([string]$key) {
    $norm = ($key -replace '[^A-Za-z0-9]', '').ToLowerInvariant()
    return ($norm -in @('username','user','account','owner'))
}
function Sanitize-Node($node, [string]$keyName) {
    if ($null -eq $node) { return $null }
    if ($keyName -ne "") {
        if (Test-SecretKey $keyName) { return "<redacted>" }
        if ((Test-DeviceIdKey $keyName) -and ($node -is [string])) { return (Mask-Device $node) }
        if ((Test-AccountKey $keyName) -and ($node -is [string])) { return (Mask-Account $node) }
    }
    if ($node -is [string] -or $node -is [ValueType]) { return $node }
    if (($node -is [System.Collections.IEnumerable]) -and ($node -isnot [string])) {
        $arr = @()
        foreach ($item in $node) { $arr += ,(Sanitize-Node $item "") }
        return ,$arr
    }
    $obj = [ordered]@{}
    foreach ($prop in $node.PSObject.Properties) {
        $newKey = $prop.Name
        if ($newKey -match '^\d{6,}$') { $newKey = Mask-Device $newKey }
        $obj[$newKey] = Sanitize-Node $prop.Value $prop.Name
    }
    return [pscustomobject]$obj
}
function Sanitize-JsonFile([string]$sourcePath) {
    try {
        $raw = [System.IO.File]::ReadAllText($sourcePath, [System.Text.Encoding]::UTF8)
        $parsed = $raw | ConvertFrom-Json -ErrorAction Stop
        $clean = Sanitize-Node $parsed ""
        return ($clean | ConvertTo-Json -Depth 20)
    } catch {
        try {
            $raw = [System.IO.File]::ReadAllText($sourcePath, [System.Text.Encoding]::UTF8)
            return (Mask-Text $raw)
        } catch {
            return "# 读取失败: " + $_.Exception.Message
        }
    }
}

function Write-StageText([string]$relativePath, [string]$content) {
    $full = Join-Path $script:Stage ($relativePath -replace '/', '\')
    $dir = Split-Path -Parent $full
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [System.IO.File]::WriteAllText($full, $content, $script:Utf8)
}
function Write-StageBytes([string]$relativePath, [byte[]]$bytes) {
    $full = Join-Path $script:Stage ($relativePath -replace '/', '\')
    $dir = Split-Path -Parent $full
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    [System.IO.File]::WriteAllBytes($full, $bytes)
}
function Invoke-TextCommand([string]$filePath, [string]$arguments, [int]$timeoutMs = 8000) {
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $filePath
        $psi.Arguments = $arguments
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
        $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
        $p = [System.Diagnostics.Process]::Start($psi)
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($timeoutMs)) {
            try { $p.Kill() } catch { }
            return @{ Ok = $false; Out = ""; Err = "timeout after ${timeoutMs}ms" }
        }
        $out = $outTask.Result
        $err = $errTask.Result
        return @{ Ok = ($p.ExitCode -eq 0); Out = $out; Err = $err }
    } catch {
        return @{ Ok = $false; Out = ""; Err = $_.Exception.Message }
    }
}
function Format-CommandOutput([string]$title, [hashtable]$result, [bool]$requiresAdmin) {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("# command=$title ok=$($result.Ok) requires_admin=$requiresAdmin elevated=$($script:IsAdmin)")
    if ($result.Out) { [void]$sb.AppendLine((Mask-Text $result.Out.TrimEnd())) }
    if ($result.Err) { [void]$sb.AppendLine("# stderr:"); [void]$sb.AppendLine((Mask-Text $result.Err.TrimEnd())) }
    if ((-not $result.Ok) -and (-not $result.Out)) { [void]$sb.AppendLine("# 无输出/失败（可能需管理员权限或命令不可用）") }
    return $sb.ToString()
}

try {
    New-Item -ItemType Directory -Path $script:Stage -Force | Out-Null
    $now = Get-Date
    $dataDir = Join-Path $env:LOCALAPPDATA "P2PRemote"
    if ([string]::IsNullOrWhiteSpace($ConfigPath)) { $ConfigPath = Join-Path $dataDir "host.json" }
    if ([string]::IsNullOrWhiteSpace($LogDirectory)) { $LogDirectory = Join-Path $dataDir "logs" }
    $ConfigPath = [System.IO.Path]::GetFullPath($ConfigPath)
    $LogDirectory = [System.IO.Path]::GetFullPath($LogDirectory)
    $configDir = Split-Path -Parent $ConfigPath
    if (-not $configDir) { $configDir = $dataDir }

    # 读取 host.json 中的端点覆盖（不修改配置）
    try {
        if (Test-Path -LiteralPath $ConfigPath) {
            $hostCfg = [System.IO.File]::ReadAllText($ConfigPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($hostCfg.auth_host) { $AuthHost = [string]$hostCfg.auth_host }
            if ($hostCfg.auth_port) { $AuthPort = [int]$hostCfg.auth_port }
            if ($hostCfg.punch_host) { $PunchHost = [string]$hostCfg.punch_host }
            if ($hostCfg.punch_port) { $PunchPort = [int]$hostCfg.punch_port }
            if ($hostCfg.relay_host) { $RelayHost = [string]$hostCfg.relay_host }
            if ($hostCfg.relay_port) { $RelayPort = [int]$hostCfg.relay_port }
        }
    } catch { $script:Warnings.Add("读取 host.json 端点失败: " + $_.Exception.Message) }

    # ===== 1. 版本与进程 =====
    $versionSb = New-Object System.Text.StringBuilder
    [void]$versionSb.AppendLine("script_version=diagnostics-1.0")
    [void]$versionSb.AppendLine("os=" + [System.Environment]::OSVersion.VersionString)
    [void]$versionSb.AppendLine("os_arch=" + $env:PROCESSOR_ARCHITECTURE)
    [void]$versionSb.AppendLine("ps_version=" + $PSVersionTable.PSVersion.ToString())
    [void]$versionSb.AppendLine("machine=" + $env:COMPUTERNAME)
    [void]$versionSb.AppendLine("user=" + (Mask-Account $env:USERNAME))
    [void]$versionSb.AppendLine("admin=" + $script:IsAdmin)
    [void]$versionSb.AppendLine("local_time=" + $now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"))
    [void]$versionSb.AppendLine("utc_time=" + $now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))
    [void]$versionSb.AppendLine("data_dir=" + (Mask-Text $dataDir))
    [void]$versionSb.AppendLine("config_path=" + (Mask-Text $ConfigPath))
    [void]$versionSb.AppendLine("log_dir=" + (Mask-Text $LogDirectory))

    $procSb = New-Object System.Text.StringBuilder
    [void]$procSb.AppendLine("# P2PRemote 进程（版本/启动时间/角色；角色由命令行推断）")
    $procList = @()
    try {
        $procs = Get-CimInstance Win32_Process -Filter "Name LIKE 'P2PRemote%'" -ErrorAction SilentlyContinue
        if ($procs) {
            foreach ($p in @($procs)) {
                $role = "unified-controller+host"
                $cmd = [string]$p.CommandLine
                if ($cmd -match '(?i)--export-diagnostics') { $role = "cli-export" }
                elseif ($p.Name -match '(?i)Client') { $role = "cli" }
                elseif ($cmd -match '(?i)(^|\s)(agent|agent-host|service)(\s|$)') { $role = "host-agent" }
                elseif ($cmd -match '(?i)(^|\s)host(\s|$)') { if ($cmd -match '(?i)--headless') { $role = "host-headless" } else { $role = "host-gui" } }
                elseif ($cmd -match '(?i)--headless') { $role = "host-headless" }
                $ver = ""
                $prod = ""
                if ($p.ExecutablePath) {
                    try {
                        $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($p.ExecutablePath)
                        $ver = $vi.FileVersion
                        $prod = $vi.ProductVersion
                    } catch { }
                }
                $startText = ""
                try { if ($p.CreationDate) { $startText = ([datetime]$p.CreationDate).ToString("yyyy-MM-dd HH:mm:ss") } } catch { }
                $safeCmd = Mask-Text $cmd
                $safePath = Mask-Text ([string]$p.ExecutablePath)
                [void]$procSb.AppendLine("name=$($p.Name) pid=$($p.ProcessId) role=$role session=$($p.SessionId) start=$startText working_set_mb=$([math]::Round($p.WorkingSetSize / 1MB, 1))")
                [void]$procSb.AppendLine("  path=$safePath")
                [void]$procSb.AppendLine("  file_version=$ver product_version=$prod")
                [void]$procSb.AppendLine("  command_line=$safeCmd")
                $procList += [pscustomobject]@{ Name = $p.Name; Pid = $p.ProcessId; Role = $role; SessionId = $p.SessionId; StartTime = $startText; Path = $safePath; FileVersion = $ver; ProductVersion = $prod; CommandLine = $safeCmd }
                if ($prod -and ($prod -match '^\d')) { [void]$versionSb.AppendLine("app_version_from_process=$prod") }
            }
        }
    } catch {
        $script:Warnings.Add("枚举 P2PRemote 进程失败: " + $_.Exception.Message)
    }
    if ($procList.Count -eq 0) { [void]$procSb.AppendLine("未发现运行中的 P2PRemote 进程") }
    foreach ($pr in $procList) { [void]$versionSb.AppendLine("process=$($pr.Name) pid=$($pr.Pid) role=$($pr.Role) version=$($pr.ProductVersion)") }
    Write-StageText "app/version.txt" $versionSb.ToString()
    Write-StageText "app/processes.txt" $procSb.ToString()
    Write-StageText "app/processes.json" ($procList | ConvertTo-Json -Depth 6)
    $script:Summary.Add("== 应用/进程 ==")
    $script:Summary.Add(($versionSb.ToString().TrimEnd()))
    $script:Summary.Add(($procSb.ToString().TrimEnd()))

    # ===== 2. 脱敏配置 =====
    $configSummary = New-Object System.Text.StringBuilder
    [void]$configSummary.AppendLine("# 配置摘要（已脱敏）")
    $configCandidates = @($ConfigPath, (Join-Path $dataDir "host.json"), (Join-Path $dataDir "settings.json"), (Join-Path $dataDir "session.json"), (Join-Path $dataDir "lan_trust.json"), (Join-Path $configDir "host.json"), (Join-Path $configDir "lan_trust.json"))
    $seenConfigs = @{}
    $usedNames = @{}
    foreach ($c in $configCandidates) {
        if ([string]::IsNullOrWhiteSpace($c)) { continue }
        $full = [System.IO.Path]::GetFullPath($c)
        if (-not (Test-Path -LiteralPath $full)) { continue }
        if ($seenConfigs.ContainsKey($full.ToLowerInvariant())) { continue }
        $seenConfigs[$full.ToLowerInvariant()] = $true
        $name = Split-Path -Leaf $full
        if ($name -ieq "lan_identity.json") { continue }
        $outName = $name + ".masked.json"
        if ($usedNames.ContainsKey($outName.ToLowerInvariant())) {
            $outName = [System.IO.Path]::GetFileNameWithoutExtension($name) + "-" + $usedNames.Count + ".masked.json"
        }
        $usedNames[$outName.ToLowerInvariant()] = $true
        Write-StageText ("config/" + $outName) (Sanitize-JsonFile $full)
        [void]$configSummary.AppendLine(("copied={0} from={1}" -f $outName, (Mask-Text $full)))
    }
    Write-StageText "config/excluded.txt" @"
lan_identity.json: 不采集（包含 LAN Ed25519 种子/私钥）
屏幕画面、剪贴板内容、文件传输内容: 不采集
脱敏规则: token/password/secret/ticket 等字段 → <redacted>；设备码保留后 3 位；账号保留首尾；日志中长十六进制票据/令牌 → <redacted>
"@
    # host.json 摘要
    try {
        if (Test-Path -LiteralPath $ConfigPath) {
            $hc = [System.IO.File]::ReadAllText($ConfigPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            [void]$configSummary.AppendLine("config_path=" + (Mask-Text $ConfigPath))
            [void]$configSummary.AppendLine("device_id=$(Mask-Device ([string]$hc.device_id))")
            [void]$configSummary.AppendLine("username=$(Mask-Account ([string]$hc.username))")
            [void]$configSummary.AppendLine("connection_password_set=$(-not [string]::IsNullOrEmpty([string]$hc.connection_password))")
            [void]$configSummary.AppendLine("access_policy=$($hc.access_policy)")
            [void]$configSummary.AppendLine("lan_mode=$($hc.lan_mode) lan_admission_policy=$($hc.lan_admission_policy)")
            [void]$configSummary.AppendLine("lan_bind_address=$($hc.lan_bind_address) lan_port=$($hc.lan_port) lan_extra_discovery=$(@($hc.lan_extra_discovery) -join ',')")
            [void]$configSummary.AppendLine("lan_include_loopback_interfaces=$($hc.lan_include_loopback_interfaces)")
            [void]$configSummary.AppendLine("auth=${AuthHost}:${AuthPort} punch=${PunchHost}:${PunchPort} relay=${RelayHost}:${RelayPort}")
            [void]$configSummary.AppendLine("fps=$($hc.fps) bitrate_bps=$($hc.bitrate_bps)")
            [void]$configSummary.AppendLine("input_injection_enabled=$($hc.input_injection_enabled) clipboard_policy=$($hc.clipboard_policy) file_transfer_enabled=$($hc.file_transfer_enabled)")
        }
    } catch { [void]$configSummary.AppendLine("# 解析 host.json 失败: " + $_.Exception.Message) }
    try {
        $sp = Join-Path $dataDir "settings.json"
        if (Test-Path -LiteralPath $sp) {
            $sc = [System.IO.File]::ReadAllText($sp, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            [void]$configSummary.AppendLine("app_lan_mode=$($sc.LanMode) app_lan_admission_policy=$($sc.LanAdmissionPolicy)")
        }
    } catch { }
    Write-StageText "config/config-summary.txt" $configSummary.ToString()
    $script:Summary.Add("== 配置摘要（脱敏） ==")
    $script:Summary.Add(($configSummary.ToString().TrimEnd()))

    # ===== 3. 脱敏日志（上限 50MB） =====
    $logSb = New-Object System.Text.StringBuilder
    $logSources = @()
    foreach ($dir in @($LogDirectory, (Join-Path $dataDir "logs"), $dataDir, $configDir)) {
        if ([string]::IsNullOrWhiteSpace($dir) -or -not (Test-Path -LiteralPath $dir)) { continue }
        try {
            $files = Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -in @('.log', '.txt', '.jsonl') }
            foreach ($f in $files) {
                if ($f.FullName -notin $logSources) { $logSources += $f.FullName }
            }
        } catch { }
    }
    $remaining = [int64]$MaxLogBytes
    $collectedCount = 0
    $usedLogNames = @{}
    $logDetails = New-Object System.Collections.Generic.List[string]
    foreach ($logPath in ($logSources | ForEach-Object { Get-Item -LiteralPath $_ -ErrorAction SilentlyContinue } | Where-Object { $_ -and $_.Length -gt 0 } | Sort-Object LastWriteTimeUtc -Descending)) {
        if ($remaining -le 0) { break }
        try {
            $name = $logPath.Name
            $outName = $name
            $idx = 1
            while ($usedLogNames.ContainsKey($outName.ToLowerInvariant())) {
                $outName = [System.IO.Path]::GetFileNameWithoutExtension($name) + "-" + $idx + $logPath.Extension
                $idx++
            }
            $usedLogNames[$outName.ToLowerInvariant()] = $true
            $fs = [System.IO.File]::Open($logPath.FullName, 'Open', 'Read', 'ReadWrite')
            try {
                $len = $fs.Length
                $toRead = [Math]::Min($len, $remaining)
                $truncated = $toRead -lt $len
                if ($truncated) {
                    $fs.Seek($len - $toRead, 'Begin') | Out-Null
                    $scanned = 0
                    while ($scanned -lt 4096) {
                        $b = $fs.ReadByte()
                        if ($b -lt 0) { break }
                        $scanned++
                        if ($b -eq 10) { break }
                    }
                    $toRead = $len - $fs.Position
                }
                $buf = New-Object byte[] $toRead
                $readTotal = 0
                while ($readTotal -lt $toRead) {
                    $read = $fs.Read($buf, $readTotal, [int][Math]::Min(81920, $toRead - $readTotal))
                    if ($read -le 0) { break }
                    $readTotal += $read
                }
                $text = [System.Text.Encoding]::UTF8.GetString($buf, 0, $readTotal)
                $maskedSb = New-Object System.Text.StringBuilder
                if ($truncated) { [void]$maskedSb.AppendLine("# [P2PRemote diag] truncated: showing last $readTotal of $len bytes; source=" + (Mask-Text $logPath.FullName)) }
                foreach ($line in ($text -split "`r?`n")) { [void]$maskedSb.AppendLine((Mask-Text $line)) }
                $outBytes = $script:Utf8.GetBytes($maskedSb.ToString())
                Write-StageBytes ("logs/" + $outName) $outBytes
                $remaining -= $outBytes.Length
                $collectedCount++
                $logDetails.Add("${outName}: source=" + (Mask-Text $logPath.FullName) + " bytes_in=$len bytes_out=$($outBytes.Length) truncated=$truncated")
            } finally { $fs.Close() }
        } catch {
            $script:Warnings.Add("读取日志 $($logPath.Name) 失败: " + $_.Exception.Message)
        }
    }
    $readmeLines = @(
        "采集日志总数=$collectedCount，上限=$MaxLogBytes bytes",
        "每行已脱敏：token/password/secret/ticket → <redacted>；设备码保留后 3 位；账号保留首尾；长十六进制票据/令牌 → <redacted>",
        "不采集屏幕、剪贴板、文件内容。",
        "来源:"
    )
    $readmeLines += $logDetails
    Write-StageText "logs/README.txt" ($readmeLines -join "`r`n")
    $script:Summary.Add("== 日志 ==")
    $script:Summary.Add("files=$collectedCount log_dir=" + (Mask-Text $LogDirectory))
    foreach ($line in $logDetails) { $script:Summary.Add("  $line") }
    if ($collectedCount -eq 0) { $script:Summary.Add("未发现日志文件（v0.2.4 普通 GUI 模式可能未落盘日志，仅 headless 生成 host.log）") }

    # ===== 4. 网络配置 =====
    $netOut = New-Object System.Text.StringBuilder
    [void]$netOut.AppendLine("# 网络配置（IP/子网/网关/路由/网络位置）")
    $netProfile = "Unknown"
    try {
        $prof = Get-NetConnectionProfile -ErrorAction Stop
        $profileText = ($prof | Select-Object Name, InterfaceAlias, NetworkCategory, IPv4Connectivity, IPv6Connectivity | Format-List | Out-String -Width 240)
        Write-StageText "network/network-profile.txt" (Mask-Text $profileText)
        foreach ($pf in @($prof)) {
            if ($pf.NetworkCategory -eq "Private") { $netProfile = "Private" }
            elseif ($pf.NetworkCategory -eq "Public") { $netProfile = "Public" }
        }
    } catch {
        $r = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetConnectionProfile | Select-Object Name,InterfaceAlias,NetworkCategory,IPv4Connectivity,IPv6Connectivity | Format-List | Out-String -Width 240"'
        Write-StageText "network/network-profile.txt" (Format-CommandOutput "Get-NetConnectionProfile" $r $false)
    }
    $ipCfg = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetIPConfiguration -Detailed | Out-String -Width 240"'
    $ipAddr = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetIPAddress -AddressFamily IPv4 | Select-Object InterfaceAlias,IPAddress,PrefixLength,AddressState | Format-Table -AutoSize | Out-String -Width 200"'
    $gateway = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetRoute -AddressFamily IPv4 | Where-Object { $_.DestinationPrefix -eq ''0.0.0.0/0'' } | Select-Object InterfaceAlias,NextHop,RouteMetric,InterfaceMetric | Format-Table -AutoSize | Out-String -Width 200"'
    $routes = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetRoute -AddressFamily IPv4 | Sort-Object RouteMetric,InterfaceMetric | Select-Object DestinationPrefix,NextHop,InterfaceAlias,RouteMetric,InterfaceMetric | Format-Table -AutoSize | Out-String -Width 240"'
    if (-not $routes.Ok -or -not $routes.Out) { $routes = Invoke-TextCommand "route" "print -4" }
    [void]$netOut.AppendLine("lan_network_profile=$netProfile")
    [void]$netOut.AppendLine(); [void]$netOut.AppendLine("# --- IP 配置 ---"); [void]$netOut.AppendLine((Mask-Text $ipCfg.Out))
    [void]$netOut.AppendLine("# --- IPv4 地址/子网 ---"); [void]$netOut.AppendLine((Mask-Text $ipAddr.Out))
    [void]$netOut.AppendLine("# --- 默认网关 ---"); [void]$netOut.AppendLine((Mask-Text $gateway.Out))
    Write-StageText "network/interfaces.txt" $netOut.ToString()
    Write-StageText "network/routes.txt" (Format-CommandOutput "routes" $routes $false)
    $proxy = Invoke-TextCommand "netsh" "winhttp show proxy"
    Write-StageText "network/proxy.txt" (Format-CommandOutput "netsh winhttp show proxy" $proxy $false)
    $script:Summary.Add("== 网络 ==")
    $script:Summary.Add("lan_network_profile=$netProfile")

    # ===== 5. 端口与防火墙（需管理员项单独标注） =====
    $udpSb = New-Object System.Text.StringBuilder
    [void]$udpSb.AppendLine("requires_admin=true elevated=$($script:IsAdmin)")
    [void]$udpSb.AppendLine("# UDP 47820（LAN 发现/直连）、3478（Punch）、63187（Relay）监听与 P2PRemote 进程占用")
    $udpCmd = 'try { $items = @(); foreach ($p in 47820,3478,63187) { $items += Get-NetUDPEndpoint -LocalPort $p -ErrorAction SilentlyContinue }; $procs = Get-Process -Name "P2PRemote*" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id; foreach ($procId in $procs) { $items += Get-NetUDPEndpoint -OwningProcess $procId -ErrorAction SilentlyContinue }; $items | Sort-Object LocalPort | Select-Object LocalAddress,LocalPort,OwningProcess | Format-Table -AutoSize | Out-String -Width 200; Write-Output "--- netstat udp ---"; netstat -ano -p UDP | Select-String ":47820|:3478|:63187" | ForEach-Object { $_.Line } } catch { Write-Output ("ERROR: " + $_.Exception.Message); exit 1 }'
    $udpRes = Invoke-TextCommand "powershell.exe" ('-NoProfile -NonInteractive -Command "' + $udpCmd.Replace('"', '\"') + '"')
    if ($udpRes.Ok) {
        [void]$udpSb.AppendLine((Mask-Text $udpRes.Out.TrimEnd()))
    } else {
        [void]$udpSb.AppendLine("# Get-NetUDPEndpoint 查询失败（可能需管理员权限）: " + (Mask-Text $udpRes.Err.Trim()))
        $ns = Invoke-TextCommand "netstat" "-ano -p UDP"
        if ($ns.Ok) { [void]$udpSb.AppendLine(($ns.Out -split "`r?`n" | Where-Object { $_ -match ':47820|:3478|:63187' }) -join "`r`n") }
        $script:Warnings.Add("Get-NetUDPEndpoint 查询失败（通常需管理员）: " + $udpRes.Err.Trim())
    }
    Write-StageText "ports/udp-47820.txt" $udpSb.ToString()

    $fwSb = New-Object System.Text.StringBuilder
    [void]$fwSb.AppendLine("requires_admin=true elevated=$($script:IsAdmin)")
    [void]$fwSb.AppendLine("# 相关防火墙规则（P2PRemote / UDP 47820）；非管理员可能无法读取")
    $fwCmd = 'Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like "*P2PRemote*" -or $_.Description -like "*P2PRemote*" -or $_.DisplayName -like "*47820*" } | ForEach-Object { $pf = $_ | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue; $af = $_ | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue; [pscustomobject]@{ Name=$_.DisplayName; DisplayName=$_.DisplayName; Enabled=$_.Enabled; Direction=$_.Direction; Action=$_.Action; Profile=$_.Profile; Protocol=$pf.Protocol; LocalPort=$pf.LocalPort; Program=$af.Program } } | Format-List | Out-String -Width 240'
    $fwRes = Invoke-TextCommand "powershell.exe" ('-NoProfile -NonInteractive -Command "' + $fwCmd.Replace('"', '\"') + '"') 12000
    if ($fwRes.Ok) { [void]$fwSb.AppendLine((Mask-Text $fwRes.Out.TrimEnd())) }
    else {
        [void]$fwSb.AppendLine("# 查询失败（可能需管理员权限）: " + (Mask-Text $fwRes.Err.Trim()))
        $script:Warnings.Add("查询防火墙规则失败（通常需管理员）: " + $fwRes.Err.Trim())
    }
    $nsFw = Invoke-TextCommand "netsh" "advfirewall show allprofiles state"
    [void]$fwSb.AppendLine(); [void]$fwSb.AppendLine("--- netsh advfirewall show allprofiles state ---")
    [void]$fwSb.AppendLine((Mask-Text $nsFw.Out.TrimEnd()))
    Write-StageText "ports/firewall-rules.txt" $fwSb.ToString()

    $fwProf = Invoke-TextCommand "powershell.exe" '-NoProfile -NonInteractive -Command "Get-NetFirewallProfile | Select-Object Name,Enabled,DefaultInboundAction,DefaultOutboundAction | Format-Table -AutoSize | Out-String -Width 200"'
    Write-StageText "ports/firewall-profiles.txt" (("requires_admin=true elevated=$($script:IsAdmin)`r`n") + (Format-CommandOutput "Get-NetFirewallProfile" $fwProf $true))
    $script:Summary.Add("== 端口/防火墙（管理员项） ==")
    $script:Summary.Add("udp_query_ok=$($udpRes.Ok) firewall_query_ok=$($fwRes.Ok) elevated=$($script:IsAdmin)")

    # ===== 6. 连通性测试 =====
    function Resolve-Target([string]$hostName) {
        $parsed = $null
        if ([System.Net.IPAddress]::TryParse($hostName, [ref]$parsed)) { return $parsed }
        try {
            $addrs = [System.Net.Dns]::GetHostAddresses($hostName) | Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork }
            if ($addrs) { return @($addrs)[0] }
            return @([System.Net.Dns]::GetHostAddresses($hostName))[0]
        } catch { return $null }
    }
    function Test-Tcp([string]$hostName, [int]$port, [int]$timeoutMs) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $target = Resolve-Target $hostName
        $tcp = New-Object System.Net.Sockets.TcpClient
        try {
            if ($null -eq $target) { return @{ Ok = $false; Ms = $sw.ElapsedMilliseconds; Err = "DNS 解析失败"; Target = $null } }
            $iar = $tcp.BeginConnect($target, $port, $null, $null)
            if ($iar.AsyncWaitHandle.WaitOne($timeoutMs)) {
                $tcp.EndConnect($iar)
                return @{ Ok = $true; Ms = $sw.ElapsedMilliseconds; Err = ""; Target = $target }
            }
            return @{ Ok = $false; Ms = $sw.ElapsedMilliseconds; Err = "timeout"; Target = $target }
        } catch {
            return @{ Ok = $false; Ms = $sw.ElapsedMilliseconds; Err = $_.Exception.Message; Target = $target }
        } finally { $tcp.Close() }
    }
    function Test-Ping([string]$hostName) {
        try {
            $reply = Test-Connection -ComputerName $hostName -Count 1 -Quiet -ErrorAction SilentlyContinue
            return [bool]$reply
        } catch { return $false }
    }

    $dnsSb = New-Object System.Text.StringBuilder
    [void]$dnsSb.AppendLine("auth_host=$AuthHost punch_host=$PunchHost relay_host=$RelayHost")
    $authIp = Resolve-Target $AuthHost
    $punchIp = Resolve-Target $PunchHost
    $relayIp = Resolve-Target $RelayHost
    [void]$dnsSb.AppendLine("auth_resolved=$authIp punch_resolved=$punchIp relay_resolved=$relayIp")
    [void]$dnsSb.AppendLine("local_time=" + (Get-Date).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"))
    Write-StageText "connectivity/dns.txt" $dnsSb.ToString()

    # Auth HTTP
    $authHttpSb = New-Object System.Text.StringBuilder
    $authHttpOk = $false
    $authHttpStatus = 0
    $authHttpMs = 0
    $clockSkew = ""
    try {
        $req = [System.Net.HttpWebRequest]::Create("http://${AuthHost}:${AuthPort}/api/meta")
        $req.Method = "GET"
        $req.Timeout = 5000
        $req.ReadWriteTimeout = 5000
        $req.Proxy = $null
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            $resp = $req.GetResponse()
            $sw.Stop()
            $authHttpOk = $true
            $authHttpMs = $sw.ElapsedMilliseconds
            $authHttpStatus = [int]$resp.StatusCode
            $dateHeader = $resp.Headers["Date"]
            if ($dateHeader) {
                try {
                    $serverDate = [DateTime]::Parse($dateHeader).ToUniversalTime()
                    $clockSkew = [math]::Round(($serverDate - (Get-Date).ToUniversalTime()).TotalSeconds, 1)
                } catch { }
            }
            $resp.Close()
        } catch [System.Net.WebException] {
            $sw.Stop()
            $authHttpMs = $sw.ElapsedMilliseconds
            if ($_.Exception.Response) {
                $authHttpOk = $true
                $authHttpStatus = [int]$_.Exception.Response.StatusCode
                $dateHeader = $_.Exception.Response.Headers["Date"]
                if ($dateHeader) {
                    try {
                        $serverDate = [DateTime]::Parse($dateHeader).ToUniversalTime()
                        $clockSkew = [math]::Round(($serverDate - (Get-Date).ToUniversalTime()).TotalSeconds, 1)
                    } catch { }
                }
                $_.Exception.Response.Close()
            } else { throw }
        }
        [void]$authHttpSb.AppendLine("target=http://${AuthHost}:${AuthPort}/api/meta")
        [void]$authHttpSb.AppendLine("reachable=$authHttpOk status=$authHttpStatus elapsed_ms=$authHttpMs clock_skew_seconds=$clockSkew")
        [void]$authHttpSb.AppendLine("note=任何 HTTP 响应都表示 Auth TCP 可达；/api/meta 仅用于取 Date/延迟，未携带任何凭据")
    } catch {
        [void]$authHttpSb.AppendLine("target=http://${AuthHost}:${AuthPort}/api/meta")
        [void]$authHttpSb.AppendLine("reachable=false status=$authHttpStatus elapsed_ms=$authHttpMs error=$($_.Exception.Message)")
    }
    Write-StageText "connectivity/auth-http.txt" $authHttpSb.ToString()

    $authTcp = Test-Tcp $AuthHost $AuthPort 4000
    Write-StageText "connectivity/auth-tcp.txt" ("target=${AuthHost}:${AuthPort}`r`nresolved=$($authTcp.Target)`r`ntcp_connected=$($authTcp.Ok) elapsed_ms=$($authTcp.Ms) error=$($authTcp.Err)`r`n")

    # Punch UDP: heartbeat probe with dummy device id (no credentials)
    $punchSb = New-Object System.Text.StringBuilder
    $punchOk = $false
    $punchRespType = "none"
    $punchMs = 0
    $punchErr = ""
    try {
        $punchTarget = Resolve-Target $PunchHost
        if ($null -eq $punchTarget) { $punchErr = "DNS 解析失败" }
        else {
            $udp = New-Object System.Net.Sockets.UdpClient([System.Net.Sockets.AddressFamily]::InterNetwork)
            try {
                $udp.Client.Bind((New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)))
                $udp.Client.ReceiveTimeout = 2500
                $payload = [System.Text.Encoding]::UTF8.GetBytes('{"type":"heartbeat","device_id":"000000000"}')
                $endpoint = New-Object System.Net.IPEndPoint($punchTarget, $PunchPort)
                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                [void]$udp.Send($payload, $payload.Length, $endpoint)
                $recvEp = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
                try {
                    $bytes = $udp.Receive([ref]$recvEp)
                    $sw.Stop()
                    $punchMs = $sw.ElapsedMilliseconds
                    try {
                        $json = [System.Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
                        if ($json.type) { $punchRespType = [string]$json.type }
                    } catch { $punchRespType = "unparsed" }
                    $punchOk = ($punchRespType -eq "heartbeat_ack")
                } catch {
                    $sw.Stop()
                    $punchMs = $sw.ElapsedMilliseconds
                    $punchErr = "timeout"
                }
            } finally { $udp.Close() }
        }
    } catch { $punchErr = $_.Exception.Message }
    $punchIcmp = Test-Ping $PunchHost
    [void]$punchSb.AppendLine("target=${PunchHost}:${PunchPort} resolved=$punchIp")
    [void]$punchSb.AppendLine("udp_probe=heartbeat(dummy_device=000000000,no_credentials) response_type=$punchRespType ok=$punchOk elapsed_ms=$punchMs error=$punchErr")
    [void]$punchSb.AppendLine("icmp_ping=$punchIcmp")
    [void]$punchSb.AppendLine("note=UDP 探测仅发送 heartbeat（无效设备码不会注册/不影响在线设备）；无响应不等同于 UDP 不可达（可能被中间网络丢弃）")
    Write-StageText "connectivity/punch-udp.txt" $punchSb.ToString()

    # Relay UDP: 0x01 register -> expect 0x03 status
    $relaySb = New-Object System.Text.StringBuilder
    $relayOk = $false
    $relayFrame = "none"
    $relayMs = 0
    $relayStatus = ""
    $relayErr = ""
    try {
        $relayTarget = Resolve-Target $RelayHost
        if ($null -eq $relayTarget) { $relayErr = "DNS 解析失败" }
        else {
            $udp = New-Object System.Net.Sockets.UdpClient([System.Net.Sockets.AddressFamily]::InterNetwork)
            try {
                $udp.Client.Bind((New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)))
                $udp.Client.ReceiveTimeout = 2500
                $diagSession = "ppr-diag-" + ([Guid]::NewGuid().ToString("N").Substring(0, 16))
                $jsonBytes = [System.Text.Encoding]::UTF8.GetBytes(('{"session":"' + $diagSession + '","device":"000000000"}'))
                $packet = New-Object byte[] (1 + $jsonBytes.Length)
                $packet[0] = 1
                [Array]::Copy($jsonBytes, 0, $packet, 1, $jsonBytes.Length)
                $endpoint = New-Object System.Net.IPEndPoint($relayTarget, $RelayPort)
                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                [void]$udp.Send($packet, $packet.Length, $endpoint)
                $recvEp = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
                try {
                    $bytes = $udp.Receive([ref]$recvEp)
                    $sw.Stop()
                    $relayMs = $sw.ElapsedMilliseconds
                    if ($bytes.Length -ge 2 -and $bytes[0] -eq 3) {
                        $relayFrame = "0x03"
                        $relayStatus = [System.Text.Encoding]::UTF8.GetString($bytes, 1, $bytes.Length - 1)
                        $relayOk = $true
                    } elseif ($bytes.Length -gt 0) {
                        $relayFrame = ("0x{0:X2}" -f $bytes[0])
                    }
                } catch {
                    $sw.Stop()
                    $relayMs = $sw.ElapsedMilliseconds
                    $relayErr = "timeout"
                }
            } finally { $udp.Close() }
        }
    } catch { $relayErr = $_.Exception.Message }
    $relayIcmp = Test-Ping $RelayHost
    [void]$relaySb.AppendLine("target=${RelayHost}:${RelayPort} resolved=$relayIp")
    [void]$relaySb.AppendLine("udp_probe=0x01_register(diag_session,device=000000000) response_frame=$relayFrame ok=$relayOk elapsed_ms=$relayMs status=$relayStatus error=$relayErr")
    [void]$relaySb.AppendLine("icmp_ping=$relayIcmp")
    [void]$relaySb.AppendLine("note=使用临时 UDP 端口登记一次性诊断 session，服务端 120 秒空闲自动清理；不携带真实设备凭证，不影响真实会话")
    Write-StageText "connectivity/relay-udp.txt" $relaySb.ToString()

    Write-StageText "connectivity/summary.txt" ("auth_http: reachable=$authHttpOk status=$authHttpStatus elapsed_ms=$authHttpMs`r`nauth_tcp: connected=$($authTcp.Ok) elapsed_ms=$($authTcp.Ms) error=$($authTcp.Err)`r`npunch_udp: ok=$punchOk response=$punchRespType elapsed_ms=$punchMs error=$punchErr icmp=$punchIcmp`r`nrelay_udp: ok=$relayOk frame=$relayFrame elapsed_ms=$relayMs error=$relayErr icmp=$relayIcmp`r`n")
    $script:Summary.Add("== 连通性 ==")
    $script:Summary.Add("auth_http: reachable=$authHttpOk status=$authHttpStatus elapsed_ms=$authHttpMs")
    $script:Summary.Add("auth_tcp: connected=$($authTcp.Ok) elapsed_ms=$($authTcp.Ms) error=$($authTcp.Err)")
    $script:Summary.Add("punch_udp: ok=$punchOk response=$punchRespType elapsed_ms=$punchMs error=$punchErr icmp=$punchIcmp")
    $script:Summary.Add("relay_udp: ok=$relayOk frame=$relayFrame elapsed_ms=$relayMs error=$relayErr icmp=$relayIcmp")

    # ===== 7. 摘要 + 清单 + zip =====
    $summarySb = New-Object System.Text.StringBuilder
    [void]$summarySb.AppendLine("P2PRemote 诊断包摘要（脱敏）")
    [void]$summarySb.AppendLine("generated_at=" + (Get-Date).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"))
    [void]$summarySb.AppendLine("masking=token/password/secret/ticket → <redacted>; 设备码保留后 3 位; 账号保留首尾; 不采集屏幕/剪贴板/文件内容")
    [void]$summarySb.AppendLine()
    foreach ($line in $script:Summary) { [void]$summarySb.AppendLine($line) }
    if ($script:Warnings.Count -gt 0) {
        [void]$summarySb.AppendLine(); [void]$summarySb.AppendLine("== 采集告警 ==")
        foreach ($w in $script:Warnings) { [void]$summarySb.AppendLine("- " + (Mask-Text $w)) }
    }
    Write-StageText "summary.txt" $summarySb.ToString()

    $manifestSb = New-Object System.Text.StringBuilder
    [void]$manifestSb.AppendLine("P2PRemote Diagnostics Manifest")
    [void]$manifestSb.AppendLine("generated_at=" + (Get-Date).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"))
    [void]$manifestSb.AppendLine("tool=script-1.0 admin=$($script:IsAdmin) os=$([System.Environment]::OSVersion.VersionString)")
    [void]$manifestSb.AppendLine("excluded=lan_identity.json(种子/私钥), 屏幕画面, 剪贴板内容, 文件传输内容")
    [void]$manifestSb.AppendLine()
    [void]$manifestSb.AppendLine("file`tsize`tsha256")
    $files = Get-ChildItem -LiteralPath $script:Stage -Recurse -File | Sort-Object FullName
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($script:Stage.Length).TrimStart('\').Replace('\', '/')
        $hash = ""
        try { $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant() } catch { $hash = "?" }
        [void]$manifestSb.AppendLine("$rel`t$($f.Length)`t$hash")
    }
    Write-StageText "manifest.txt" $manifestSb.ToString()

    # 输出 zip 路径：-OutputPath（.zip 文件或目录）优先，其次 -OutputDirectory，默认桌面
    $zipPath = ""
    $target = $OutputPath
    if ([string]::IsNullOrWhiteSpace($target)) { $target = $OutputDirectory }
    if ([string]::IsNullOrWhiteSpace($target)) {
        $desktop = [Environment]::GetFolderPath("Desktop")
        if ([string]::IsNullOrWhiteSpace($desktop)) { $desktop = $dataDir }
        $target = $desktop
    }
    $stamp = (Get-Date).ToString("yyyyMMdd-HHmmss")
    $safeMachine = ($env:COMPUTERNAME -replace '[^A-Za-z0-9_-]', '_')
    if ($target -match '(?i)\.zip$') {
        $zipPath = [System.IO.Path]::GetFullPath($target)
        $zipDir = Split-Path -Parent $zipPath
        if ($zipDir -and -not (Test-Path -LiteralPath $zipDir)) { New-Item -ItemType Directory -Path $zipDir -Force | Out-Null }
    } else {
        $zipDir = [System.IO.Path]::GetFullPath($target)
        if (-not (Test-Path -LiteralPath $zipDir)) { New-Item -ItemType Directory -Path $zipDir -Force | Out-Null }
        $zipPath = Join-Path $zipDir ("P2PRemote-Diag-{0}-{1}.zip" -f $safeMachine, $stamp)
        $idx = 1
        while (Test-Path -LiteralPath $zipPath) {
            $zipPath = Join-Path $zipDir ("P2PRemote-Diag-{0}-{1}-{2}.zip" -f $safeMachine, $stamp, $idx)
            $idx++
        }
    }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    $zipFiles = Get-ChildItem -LiteralPath $script:Stage -Recurse -File | Sort-Object FullName
    # 手工写入条目并使用 '/' 分隔，避免 .NET Framework ZipFile.CreateFromDirectory 在 Windows 写入反斜杠路径。
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($zf in $zipFiles) {
            $entryName = $zf.FullName.Substring($script:Stage.Length).TrimStart('\').Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $zf.FullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $archive.Dispose()
    }
    $zipSize = (Get-Item -LiteralPath $zipPath).Length
    Write-Output "============================================================"
    Write-Output "P2PRemote 诊断包已生成"
    Write-Output ("ZIP: " + $zipPath)
    Write-Output ("大小: " + $zipSize + " bytes")
    Write-Output "文件清单:"
    foreach ($f in $zipFiles) {
        $rel = $f.FullName.Substring($script:Stage.Length).TrimStart('\').Replace('\', '/')
        Write-Output ("  {0} ({1} bytes)" -f $rel, $f.Length)
    }
    if ($script:Warnings.Count -gt 0) {
        Write-Output "采集告警:"
        foreach ($w in $script:Warnings) { Write-Output ("  - " + $w) }
    }
    Write-Output "============================================================"
    $exitCode = 0
} catch {
    Write-Error ("导出诊断失败: " + $_.Exception.Message)
    $exitCode = 1
} finally {
    try { if (Test-Path -LiteralPath $script:Stage) { Remove-Item -LiteralPath $script:Stage -Recurse -Force } } catch { }
}
exit $exitCode
