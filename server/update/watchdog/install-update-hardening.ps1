# Update host hardening installer (idempotent). Run as Administrator.
# 1) Restrict private key directory ACL to SYSTEM + Administrators
# 2) Create Windows Firewall inbound rule P2P-Update (TCP 10443)
# 3) Register P2P-UpdateServer (SYSTEM, boot start, PT0S, restart-on-failure)
# 4) Register P2P-UpdateWatchdog (every 2 minutes, SYSTEM, PT5M)
# Does not modify existing Auth/Relay/Punch tasks, data, or frpmgr service.
$ErrorActionPreference = 'Stop'
$Root = 'C:\p2p-update'
$WatchdogDir = Join-Path $Root 'watchdog'
$ScriptPath = Join-Path $WatchdogDir 'update-watchdog.ps1'
$StartBat = Join-Path $Root 'start-update.bat'
$KeysDir = Join-Path $Root 'keys'
$Port = 10443

foreach ($d in @($Root, $WatchdogDir, $KeysDir, (Join-Path $Root 'logs'), (Join-Path $Root 'packages'))) {
    if (!(Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
}
if (!(Test-Path $ScriptPath)) { throw "Missing $ScriptPath - upload watchdog script first" }
if (!(Test-Path $StartBat)) { throw "Missing $StartBat - upload start script first" }

# 1) Key ACL: remove inheritance, grant only SYSTEM and Administrators.
# Apply per-file explicitly (icacls dir /T /inheritance:r can leave files with empty DACL, causing EPERM under SYSTEM).
& icacls.exe $KeysDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' /Q | Out-Null
Get-ChildItem $KeysDir -File -ErrorAction SilentlyContinue | ForEach-Object {
    & icacls.exe $_.FullName /inheritance:r /grant:r 'SYSTEM:F' 'BUILTIN\Administrators:F' /Q | Out-Null
}
Write-Output 'hardened ACL on keys directory'

# 2) Firewall rule
$rule = Get-NetFirewallRule -DisplayName 'P2P-Update' -ErrorAction SilentlyContinue
if ($rule) {
    Set-NetFirewallRule -DisplayName 'P2P-Update' -Enabled True -Direction Inbound -Action Allow -Profile Any | Out-Null
} else {
    New-NetFirewallRule -DisplayName 'P2P-Update' -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow -Profile Any -Enabled True | Out-Null
}
Write-Output ("firewall rule P2P-Update TCP " + $Port + " ready")

# 3) P2P-UpdateServer task
& schtasks.exe /Create /TN 'P2P-UpdateServer' /TR $StartBat /SC ONSTART /RU SYSTEM /RL HIGHEST /F | Out-Null
$serverSettings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Set-ScheduledTask -TaskName 'P2P-UpdateServer' -Settings $serverSettings -Principal $principal | Out-Null
Write-Output 'installed task P2P-UpdateServer (SYSTEM, ONSTART, PT0S, restart-on-failure)'

# 4) P2P-UpdateWatchdog task (every 2 minutes, SYSTEM)
$ps = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
$tr = '"' + $ps + '" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $ScriptPath + '"'
& schtasks.exe /Create /TN 'P2P-UpdateWatchdog' /TR $tr /SC MINUTE /MO 2 /RU SYSTEM /RL HIGHEST /F | Out-Null
$wdSettings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew
Set-ScheduledTask -TaskName 'P2P-UpdateWatchdog' -Settings $wdSettings | Out-Null
Write-Output 'installed task P2P-UpdateWatchdog (every 2 minutes, SYSTEM)'
