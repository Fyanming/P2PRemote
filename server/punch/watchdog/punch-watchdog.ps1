# P2P punch host watchdog: UDP 3478 punch server
# Runs as SYSTEM via scheduled task P2P-PunchWatchdog (every 2 minutes).
# Logs to C:\p2p-punch\logs\watchdog.log
param([switch]$CheckOnly)

$ErrorActionPreference = 'SilentlyContinue'
$LogDir = 'C:\p2p-punch\logs'
$LogFile = Join-Path $LogDir 'watchdog.log'
$StateFile = Join-Path $LogDir 'watchdog.state'

if (!(Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }

function Write-Log([string]$msg) {
    $line = ('{0} {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg)
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    if ((Get-Item $LogFile).Length -gt 5MB) {
        Move-Item -Path $LogFile -Destination ($LogFile + '.old') -Force
    }
}

function Test-PunchUdp([int]$timeoutMs = 2000) {
    $udp = New-Object System.Net.Sockets.UdpClient
    try {
        $udp.Client.ReceiveTimeout = $timeoutMs
        $payload = [System.Text.Encoding]::UTF8.GetBytes('{"type":"heartbeat","device_id":"000000000"}')
        [void]$udp.Send($payload, $payload.Length, '127.0.0.1', 3478)
        $ep = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $recv = $udp.Receive([ref]$ep)
        $text = [System.Text.Encoding]::UTF8.GetString($recv)
        return ($text -like '*heartbeat_ack*')
    } catch {
        return $false
    } finally {
        $udp.Close()
    }
}

$udpOk = Test-PunchUdp 2000
$proc = Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine -like '*punch-server.js*' }
$procCount = @($proc).Count
$task = Get-ScheduledTask -TaskName 'P2P-PunchServer' -ErrorAction SilentlyContinue
$taskState = if ($task) { [string]$task.State } else { 'Missing' }

Write-Log ("CHECK udp3478={0} nodeProcs={1} task={2}" -f $udpOk, $procCount, $taskState)
if ($CheckOnly) { exit 0 }

if (-not $udpOk) {
    Write-Log "UNHEALTHY punch udp3478 -> restarting P2P-PunchServer"
    foreach ($p in @($proc)) {
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Seconds 2
    Start-ScheduledTask -TaskName 'P2P-PunchServer'
    Start-Sleep -Seconds 3
    $ok2 = Test-PunchUdp 2000
    Write-Log ("ACTION restarted P2P-PunchServer -> udp3478={0}" -f $ok2)
}
