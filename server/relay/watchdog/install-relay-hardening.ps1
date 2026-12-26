# Relay host hardening installer (idempotent). Run as Administrator.
# 1) Remove 72h ExecutionTimeLimit on P2P node tasks, allow battery, add restart-on-failure
# 2) Configure frpmgr service failure recovery (restart after 60s)
# 3) Register P2P-FrpWatchdog scheduled task (every 2 minutes, SYSTEM)
$ErrorActionPreference = 'Stop'
$WatchdogDir = 'C:\p2p-relay\watchdog'
$ScriptPath = Join-Path $WatchdogDir 'frp-watchdog.ps1'
$FrpSvc = 'frpmgr_6e73acdbedc1054aaf63e94897ec04ac'

if (!(Test-Path $WatchdogDir)) { New-Item -ItemType Directory -Path $WatchdogDir -Force | Out-Null }
if (!(Test-Path $ScriptPath)) { throw "Missing $ScriptPath - upload watchdog script first" }

$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew

foreach ($taskName in 'P2P-AuthServer', 'P2P-RelayServer') {
    Set-ScheduledTask -TaskName $taskName -Settings $settings | Out-Null
    Write-Output ("updated task settings: " + $taskName)
}

# frpmgr service failure recovery (takes effect without restarting the service)
& sc.exe failure $FrpSvc reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null

# Watchdog task (every 2 minutes, SYSTEM)
$ps = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
$tr = '"' + $ps + '" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $ScriptPath + '"'
& schtasks.exe /Create /TN 'P2P-FrpWatchdog' /TR $tr /SC MINUTE /MO 2 /RU SYSTEM /RL HIGHEST /F | Out-Null
$wdSettings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew
Set-ScheduledTask -TaskName 'P2P-FrpWatchdog' -Settings $wdSettings | Out-Null
Write-Output 'installed task P2P-FrpWatchdog'
