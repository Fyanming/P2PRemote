# Punch host hardening installer (idempotent). Run as Administrator.
# 1) Disable legacy UdpHolePunchServer task (prevents UDP 3478 conflict on next boot)
# 2) P2P-PunchServer: run as SYSTEM (boot start without logon), no 72h limit, battery-safe, restart-on-failure
# 3) Register P2P-PunchWatchdog scheduled task (every 2 minutes, SYSTEM)
$ErrorActionPreference = 'Stop'
$WatchdogDir = 'C:\p2p-punch\watchdog'
$ScriptPath = Join-Path $WatchdogDir 'punch-watchdog.ps1'

if (!(Test-Path $WatchdogDir)) { New-Item -ItemType Directory -Path $WatchdogDir -Force | Out-Null }
if (!(Test-Path $ScriptPath)) { throw "Missing $ScriptPath - upload watchdog script first" }

# 1) disable legacy task
$legacy = Get-ScheduledTask -TaskName 'UdpHolePunchServer' -ErrorAction SilentlyContinue
if ($legacy -and $legacy.State -ne 'Disabled') {
    Disable-ScheduledTask -TaskName 'UdpHolePunchServer' | Out-Null
    Write-Output 'disabled legacy task UdpHolePunchServer'
}

# 2) update P2P-PunchServer
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Set-ScheduledTask -TaskName 'P2P-PunchServer' -Settings $settings -Principal $principal | Out-Null
Write-Output 'updated task P2P-PunchServer (SYSTEM, PT0S, restart-on-failure)'

# 3) watchdog task
$ps = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
$tr = '"' + $ps + '" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $ScriptPath + '"'
& schtasks.exe /Create /TN 'P2P-PunchWatchdog' /TR $tr /SC MINUTE /MO 2 /RU SYSTEM /RL HIGHEST /F | Out-Null
$wdSettings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew
Set-ScheduledTask -TaskName 'P2P-PunchWatchdog' -Settings $wdSettings | Out-Null
Write-Output 'installed task P2P-PunchWatchdog'
