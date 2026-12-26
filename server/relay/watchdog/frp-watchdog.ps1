# P2P relay host watchdog: local auth/relay services + FRP tunnel + public 10163 (HTTP + HTTPS)
# Runs as SYSTEM via scheduled task P2P-FrpWatchdog (every 2 minutes).
# Read-only checks; restarts only the unhealthy component. Logs to C:\p2p-relay\logs\frp-watchdog.log
param([switch]$CheckOnly)

$ErrorActionPreference = 'SilentlyContinue'
$LogDir = 'C:\p2p-relay\logs'
$LogFile = Join-Path $LogDir 'frp-watchdog.log'
$StateFile = Join-Path $LogDir 'frp-watchdog.state'
$FrpSvc = 'frpmgr_6e73acdbedc1054aaf63e94897ec04ac'
$FrpHost = '8.163.29.60'
$FrpPort = 1210
$PublicAuth = 'http://8.163.29.60:10163/'
$PublicAuthHttps = 'https://8.163.29.60:10163/'

if (!(Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }

function Write-Log([string]$msg) {
    $line = ('{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg)
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    if ((Get-Item $LogFile).Length -gt 5MB) {
        Move-Item -Path $LogFile -Destination ($LogFile + '.old') -Force
    }
}

function Test-Http([string]$url, [int]$timeoutSec = 4) {
    try {
        # Local/public health check only tests liveness; skip self-signed cert validation (clients pin TLS fingerprint)
        if ($url -like 'https://*') {
            [System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
            [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
        }
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Timeout = $timeoutSec * 1000
        $req.ReadWriteTimeout = $timeoutSec * 1000
        $req.AllowAutoRedirect = $false
        $resp = $req.GetResponse()
        $code = [int]$resp.StatusCode
        $resp.Close()
        return ($code -ge 200 -and $code -lt 500)
    } catch [System.Net.WebException] {
        if ($_.Exception.Response) {
            $code = [int]$_.Exception.Response.StatusCode
            $_.Exception.Response.Close()
            return ($code -ge 200 -and $code -lt 500)
        }
        return $false
    } catch {
        return $false
    }
}

function Test-RelayUdp([int]$timeoutMs = 2000) {
    $udp = New-Object System.Net.Sockets.UdpClient
    try {
        $udp.Client.ReceiveTimeout = $timeoutMs
        $session = 'wd-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
        $payload = [System.Text.Encoding]::UTF8.GetBytes('{"session":"' + $session + '","device":"watchdog"}')
        $packet = New-Object byte[] ($payload.Length + 1)
        $packet[0] = 0x01
        [Array]::Copy($payload, 0, $packet, 1, $payload.Length)
        [void]$udp.Send($packet, $packet.Length, '127.0.0.1', 3479)
        $ep = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $recv = $udp.Receive([ref]$ep)
        return ($recv.Length -gt 0 -and $recv[0] -eq 0x03)
    } catch {
        return $false
    } finally {
        $udp.Close()
    }
}

function Get-FrpcConnection {
    $procs = @(Get-Process -Name frpmgr -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    if ($procs.Count -eq 0) { return $false }
    $conns = Get-NetTCPConnection -State Established -RemoteAddress $FrpHost -RemotePort $FrpPort -ErrorAction SilentlyContinue
    foreach ($c in $conns) {
        if ($procs -contains $c.OwningProcess) { return $true }
    }
    return $false
}

function Restart-NodeTask([string]$scriptName, [string]$taskName) {
    $procs = Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine -like ('*' + $scriptName + '*') }
    foreach ($p in @($procs)) {
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Seconds 2
    Start-ScheduledTask -TaskName $taskName
    Write-Log ("ACTION restarted task " + $taskName + " (script " + $scriptName + ")")
}

# ---- checks ----
$svcOk = ((Get-Service -Name $FrpSvc -ErrorAction SilentlyContinue).Status -eq 'Running')
$connOk = Get-FrpcConnection
$authLocalOk = Test-Http 'http://127.0.0.1:8080/' 4
$authHttpsLocalOk = Test-Http 'https://127.0.0.1:8080/' 4
$relayLocalOk = Test-RelayUdp 2000
$publicOk = Test-Http $PublicAuth 5
$publicHttpsOk = Test-Http $PublicAuthHttps 5

$tunnelOk = ($svcOk -and $connOk -and $publicOk)

# load consecutive tunnel failure count
$failCount = 0
$lastRestart = [datetime]::MinValue
if (Test-Path $StateFile) {
    $st = Get-Content $StateFile -Raw | ConvertFrom-Json
    if ($st.failCount) { $failCount = [int]$st.failCount }
    if ($st.lastRestart) { $lastRestart = [datetime]$st.lastRestart }
}

$status = 'svc={0} frpConn={1} auth8080={2} relay3479={3} public10163={4} tunnel={5} failCount={6} authHttps={7} publicHttps={8}' -f $svcOk, $connOk, $authLocalOk, $relayLocalOk, $publicOk, $tunnelOk, $failCount, $authHttpsLocalOk, $publicHttpsOk
Write-Log ("CHECK " + $status)

if ($CheckOnly) { exit 0 }

# ---- remediation ----
if (-not $authLocalOk) {
    Write-Log "UNHEALTHY local auth 8080 -> restarting P2P-AuthServer"
    Restart-NodeTask 'auth-server.js' 'P2P-AuthServer'
    Start-Sleep -Seconds 3
}

if (-not $relayLocalOk) {
    Write-Log "UNHEALTHY local relay 3479 -> restarting P2P-RelayServer"
    Restart-NodeTask 'relay-server.js' 'P2P-RelayServer'
    Start-Sleep -Seconds 3
}

if ($tunnelOk) {
    $failCount = 0
} else {
    $failCount++
    $canRestart = ((Get-Date) - $lastRestart).TotalMinutes -ge 5
    if ($failCount -ge 2 -and $canRestart) {
        Write-Log ("UNHEALTHY tunnel (" + $status + ") -> restarting service " + $FrpSvc)
        try {
            Restart-Service -Name $FrpSvc -Force -ErrorAction Stop
            $lastRestart = Get-Date
            $failCount = 0
            Write-Log ("ACTION restarted service " + $FrpSvc)
        } catch {
            Write-Log ("ERROR restart service failed: " + $_.Exception.Message)
        }
    }
}

@{ failCount = $failCount; lastRestart = $lastRestart.ToString('o') } | ConvertTo-Json | Set-Content -Path $StateFile -Encoding UTF8
