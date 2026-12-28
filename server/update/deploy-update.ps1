# P2PRemote UpdateServer repeatable deploy script (run as Administrator on 8.163.29.60).
# Usage:
#   1) Upload repo server/update files into C:\p2p-update\stage\ (including keys\ and packages\)
#   2) powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-update\stage\deploy-update.ps1
#      [-ReplaceConfig] [-ReplaceKeys]
# - Always backs up current runtime files to C:\p2p-update\backup\deploy-<ts>\
# - Syntax-checks new update-server.js before switching (bad syntax never goes live)
# - Preserves existing keys/config unless explicitly replaced (avoid accidental pin/config loss)
# - Only restarts update-server.js task P2P-UpdateServer; does not touch Auth/Relay/Punch/frpmgr
param(
    [string]$Root = 'C:\p2p-update',
    [string]$Stage = 'C:\p2p-update\stage',
    [switch]$ReplaceConfig,
    [switch]$ReplaceKeys
)
$ErrorActionPreference = 'Stop'
$NodeExe = 'C:\Program Files\nodejs\node.exe'
if (!(Test-Path $NodeExe)) { throw "Node.js not found: $NodeExe" }
if (!(Test-Path (Join-Path $Stage 'update-server.js'))) { throw "Stage missing update-server.js: $Stage" }

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$Backup = Join-Path $Root ("backup\deploy-" + $ts)
New-Item -ItemType Directory -Path $Backup -Force | Out-Null

function Backup-File([string]$relative) {
    $src = Join-Path $Root $relative
    if (Test-Path $src) {
        $dst = Join-Path $Backup $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
        if (Test-Path $src -PathType Container) {
            Copy-Item $src $dst -Recurse -Force
        } else {
            Copy-Item $src $dst -Force
        }
    }
}

# 1) Backup existing runtime artifacts (not packages: large release assets stay untouched)
foreach ($rel in @('update-server.js', 'start-update.bat', 'deploy-update.ps1', 'update-config.json', 'keys', 'watchdog', 'tools', 'frp')) {
    Backup-File $rel
}
Write-Output ("backup created: " + $Backup)

# 2) Syntax check staged server script using a temporary .js copy
$checkFile = Join-Path $Root 'update-server.check.js'
Copy-Item (Join-Path $Stage 'update-server.js') $checkFile -Force
& $NodeExe --check $checkFile
$checkExit = $LASTEXITCODE
Remove-Item $checkFile -Force -ErrorAction SilentlyContinue
if ($checkExit -ne 0) { throw 'update-server.js syntax check failed; nothing switched' }
Write-Output 'syntax check passed'

# 3) Switch code files via .new + Move-Item
foreach ($name in @('update-server.js', 'start-update.bat')) {
    $src = Join-Path $Stage $name
    if (Test-Path $src) {
        $newPath = Join-Path $Root ($name + '.new')
        Copy-Item $src $newPath -Force
        Move-Item $newPath (Join-Path $Root $name) -Force
        Write-Output ("installed " + $name)
    }
}
$stageWatchdog = Join-Path $Stage 'watchdog'
if (Test-Path $stageWatchdog) {
    $dstWatchdog = Join-Path $Root 'watchdog'
    New-Item -ItemType Directory -Path $dstWatchdog -Force | Out-Null
    Get-ChildItem $stageWatchdog -File | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $dstWatchdog $_.Name) -Force
    }
    Write-Output 'installed watchdog scripts'
}
foreach ($dirName in @('tools', 'frp')) {
    $srcDir = Join-Path $Stage $dirName
    if (Test-Path $srcDir) {
        $dstDir = Join-Path $Root $dirName
        New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
        Get-ChildItem $srcDir -File | ForEach-Object {
            Copy-Item $_.FullName (Join-Path $dstDir $_.Name) -Force
        }
        Write-Output ("installed " + $dirName + " files")
    }
}
$deploySrc = Join-Path $Stage 'deploy-update.ps1'
if (Test-Path $deploySrc) {
    Copy-Item $deploySrc (Join-Path $Root 'deploy-update.ps1') -Force
}

# 4) Keys: copy only if missing or -ReplaceKeys
$stageKeys = Join-Path $Stage 'keys'
$dstKeys = Join-Path $Root 'keys'
if (Test-Path $stageKeys) {
    $needKeys = $ReplaceKeys
    if (!(Test-Path (Join-Path $dstKeys 'server-cert.pem')) -or
        !(Test-Path (Join-Path $dstKeys 'server-key.pem')) -or
        !(Test-Path (Join-Path $dstKeys 'manifest-ed25519.key.pem'))) {
        $needKeys = $true
    }
    if ($needKeys) {
        New-Item -ItemType Directory -Path $dstKeys -Force | Out-Null
        Get-ChildItem $stageKeys -File | ForEach-Object {
            Copy-Item $_.FullName (Join-Path $dstKeys $_.Name) -Force
        }
        Write-Output 'installed keys (server cert/key + manifest signing key)'
    } else {
        Write-Output 'existing keys preserved (use -ReplaceKeys to rotate; remember to update client pin/key)'
    }
}

# 5) Packages: merge files into packages dir
$stagePackages = Join-Path $Stage 'packages'
if (Test-Path $stagePackages) {
    $pkgRoot = (Resolve-Path $stagePackages).Path
    $dstPackages = Join-Path $Root 'packages'
    New-Item -ItemType Directory -Path $dstPackages -Force | Out-Null
    Get-ChildItem $stagePackages -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($pkgRoot.Length).TrimStart('\')
        $dst = Join-Path $dstPackages $rel
        New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
        Copy-Item $_.FullName $dst -Force
    }
    Write-Output 'merged packages directory'
}

# 6) Config: copy only if missing or -ReplaceConfig (ops edits must not be clobbered by code deploy)
$stageConfig = Join-Path $Stage 'update-config.json'
$dstConfig = Join-Path $Root 'update-config.json'
if (Test-Path $stageConfig) {
    if ($ReplaceConfig -or !(Test-Path $dstConfig)) {
        Copy-Item $stageConfig ($dstConfig + '.new') -Force
        Move-Item ($dstConfig + '.new') $dstConfig -Force
        Write-Output 'installed update-config.json'
    } else {
        Write-Output 'existing update-config.json preserved (use -ReplaceConfig to overwrite)'
    }
}

# 7) Tasks, firewall, ACL
$installer = Join-Path $Root 'watchdog\install-update-hardening.ps1'
if (!(Test-Path $installer)) { throw "Missing $installer" }
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer

# 8) Restart only P2P-UpdateServer (wait for old cmd/node task instance to finish before starting)
$procs = Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine -like '*update-server.js*' }
foreach ($p in @($procs)) {
    Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
}
Stop-ScheduledTask -TaskName 'P2P-UpdateServer' -ErrorAction SilentlyContinue
for ($i = 0; $i -lt 20; $i++) {
    $st = (Get-ScheduledTask -TaskName 'P2P-UpdateServer').State
    if ($st -ne 'Running') { break }
    Start-Sleep -Milliseconds 500
}
Start-Sleep -Seconds 1
Start-ScheduledTask -TaskName 'P2P-UpdateServer'
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 500
    try {
        $h = & curl.exe -sk --max-time 2 https://127.0.0.1:10443/api/update/health 2>$null
        if ($h -and ($h -match '"ok"\s*:\s*true')) { break }
    } catch {}
}

Write-Output '--- tasks ---'
Get-ScheduledTask -TaskName 'P2P-UpdateServer', 'P2P-UpdateWatchdog' | ForEach-Object { $_.TaskName + ' | ' + $_.State }
Write-Output '--- node processes ---'
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
    Where-Object { $_.CommandLine -like '*update-server.js*' } |
    ForEach-Object { 'pid=' + $_.ProcessId + ' ' + $_.CommandLine }
if (Test-Path 'C:\p2p-update\watchdog\update-watchdog.ps1') {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\p2p-update\watchdog\update-watchdog.ps1' -CheckOnly
}
Write-Output '--- update.log tail ---'
if (Test-Path (Join-Path $Root 'logs\update.log')) {
    Get-Content (Join-Path $Root 'logs\update.log') -Tail 10
}
