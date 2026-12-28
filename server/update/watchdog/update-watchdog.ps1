# P2P update service watchdog: checks local HTTPS /api/update/health, cert expiry, public probe.
# Runs as SYSTEM via scheduled task P2P-UpdateWatchdog (every 2 minutes).
# Restarts only update-server.js; never touches Auth/Relay/Punch/frpmgr.
# Logs to C:\p2p-update\logs\update-watchdog.log
param([switch]$CheckOnly)

$ErrorActionPreference = 'SilentlyContinue'
$LogDir = 'C:\p2p-update\logs'
$LogFile = Join-Path $LogDir 'update-watchdog.log'
$CertFile = 'C:\p2p-update\keys\server-cert.pem'
$TaskName = 'P2P-UpdateServer'
$ScriptName = 'update-server.js'
$LocalHealth = 'https://127.0.0.1:10443/api/update/health'
$PublicHealth = 'https://8.163.29.60:10443/api/update/health'
$CurlExe = 'C:\Windows\System32\curl.exe'

if (!(Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }

function Write-Log([string]$msg) {
    $line = ('{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg)
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    if ((Test-Path $LogFile) -and ((Get-Item $LogFile).Length -gt 5MB)) {
        Move-Item -Path $LogFile -Destination ($LogFile + '.old') -Force
    }
    $consoleLog = Join-Path $LogDir 'console.log'
    if ((Test-Path $consoleLog) -and ((Get-Item $consoleLog).Length -gt 5MB)) {
        Move-Item -Path $consoleLog -Destination ($consoleLog + '.old') -Force
    }
}

function Test-Health([string]$url, [int]$timeoutSec = 4) {
    try {
        if (Test-Path $CurlExe) {
            $out = & $CurlExe -sk --max-time $timeoutSec $url 2>$null
            if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace(($out -join ''))) { return $false }
            $obj = ($out -join '') | ConvertFrom-Json
            return ($obj.ok -eq $true -and $obj.service -eq 'update' -and $obj.schema_version -eq 1)
        }
        [System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Timeout = $timeoutSec * 1000
        $req.ReadWriteTimeout = $timeoutSec * 1000
        $resp = $req.GetResponse()
        $reader = New-Object System.IO.StreamReader($resp.GetResponseStream())
        $body = $reader.ReadToEnd()
        $code = [int]$resp.StatusCode
        $reader.Close()
        $resp.Close()
        if ($code -ne 200) { return $false }
        $obj = $body | ConvertFrom-Json
        return ($obj.ok -eq $true -and $obj.service -eq 'update' -and $obj.schema_version -eq 1)
    } catch {
        return $false
    }
}

function Get-CertDays() {
    if (!(Test-Path $CertFile)) { return -9999 }
    try {
        $pem = Get-Content $CertFile -Raw
        $m = [regex]::Match($pem, '-----BEGIN CERTIFICATE-----(?<b64>[\s\S]+?)-----END CERTIFICATE-----')
        if (!$m.Success) { return -9999 }
        $b64 = ($m.Groups['b64'].Value -replace '\s', '')
        $bytes = [Convert]::FromBase64String($b64)
        $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,[byte[]]$bytes)
        return [int][math]::Floor(($cert.NotAfter - (Get-Date)).TotalDays)
    } catch {
        return -9999
    }
}

function Restart-UpdateServer() {
    $procs = Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine -like ('*' + $ScriptName + '*') }
    foreach ($p in @($procs)) {
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20; $i++) {
        $st = (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue).State
        if ($st -ne 'Running') { break }
        Start-Sleep -Milliseconds 500
    }
    Start-Sleep -Seconds 1
    Start-ScheduledTask -TaskName $TaskName
    Start-Sleep -Seconds 3
    Write-Log ("ACTION restarted task " + $TaskName + " (script " + $ScriptName + ")")
}

# ---- checks ----
$healthOk = Test-Health $LocalHealth 4
$publicOk = Test-Health $PublicHealth 5
$certDays = Get-CertDays
$certOk = ($certDays -gt 30)
$status = 'health={0} public10443={1} certDays={2} certOk={3}' -f $healthOk, $publicOk, $certDays, $certOk
Write-Log ("CHECK " + $status)
if ($certDays -ne -9999 -and $certDays -le 30) {
    Write-Log ("WARN update TLS certificate expires in " + $certDays + " days, regenerate pin and client trust anchor")
}

if ($CheckOnly) { exit 0 }

if (-not $healthOk) {
    Write-Log "UNHEALTHY local update health 10443 -> restarting P2P-UpdateServer"
    Restart-UpdateServer
    $recheck = Test-Health $LocalHealth 4
    Write-Log ("RECHECK health=" + $recheck)
}
