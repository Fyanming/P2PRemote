$ErrorActionPreference = 'Continue'
$root = 'C:\tmp\p2p-verify'
$out = Join-Path $root 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$summary = Join-Path $out 'session1-summary.txt'
$lines = New-Object System.Collections.Generic.List[string]
function Add-Line([string]$s) { $lines.Add($s); Add-Content -Path $summary -Value $s -Encoding UTF8 }

Remove-Item $summary -ErrorAction SilentlyContinue
Add-Line ("START " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Add-Line ("whoami=" + (whoami))
Add-Line ("session=" + [System.Diagnostics.Process]::GetCurrentProcess().SessionId)
Add-Line ("interactive=" + [Environment]::UserInteractive)
try {
    Add-Type -AssemblyName System.Windows.Forms
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    Add-Line ("screen=" + $b.Width + "x" + $b.Height)
} catch { Add-Line ("screen=ERR " + $_.Exception.Message) }
try {
    $p = Get-Process -Name explorer -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) { Add-Line ("explorerSession=" + $p.SessionId) }
} catch { }
try {
    Add-Line ("exeSha256=" + (Get-FileHash (Join-Path $root 'P2PRemote.App.exe') -Algorithm SHA256).Hash)
    Add-Line ("exeSize=" + (Get-Item (Join-Path $root 'P2PRemote.App.exe')).Length)
} catch { Add-Line ("exeHashERR " + $_.Exception.Message) }

$running = @(Get-Process -Name 'P2PRemote.App' -ErrorAction SilentlyContinue)
Add-Line ("preexistingAppProcesses=" + $running.Count)

function Run-Step([string]$name, [string]$exe, [string]$argLine, [string]$outFile, [string]$errFile) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $exe
        $psi.Arguments = $argLine
        $psi.WorkingDirectory = Split-Path $exe -Parent
        $psi.UseShellExecute = $false
        $psi.WindowStyle = 'Hidden'
        if ($outFile) { $psi.RedirectStandardOutput = $true; $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8 }
        if ($errFile) { $psi.RedirectStandardError = $true; $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8 }
        $p = [System.Diagnostics.Process]::Start($psi)
        if ($outFile) { $p.StandardOutput.ReadToEnd() | Set-Content -Path $outFile -Encoding UTF8 }
        if ($errFile) { $p.StandardError.ReadToEnd() | Set-Content -Path $errFile -Encoding UTF8 }
        $p.WaitForExit(180000) | Out-Null
        if (-not $p.HasExited) { try { $p.Kill() } catch { }; Add-Line ("$name=KILLED_TIMEOUT") }
        else { Add-Line ("$name=EXIT " + $p.ExitCode) }
    } catch {
        Add-Line ("$name=EXCEPTION " + $_.Exception.Message)
    }
    Add-Line ("$name.elapsedMs=" + $sw.ElapsedMilliseconds)
}

# 1) Release exe: --smoke-test
$smokeLog = Join-Path $out 'smoke.log'
Remove-Item $smokeLog -ErrorAction SilentlyContinue
Run-Step 'smoke' (Join-Path $root 'P2PRemote.App.exe') ('--smoke-test "' + $smokeLog + '"') $null $null
if (Test-Path $smokeLog) {
    Add-Line '--- smoke.log ---'
    Get-Content $smokeLog -Encoding UTF8 | ForEach-Object { Add-Line $_ }
}

# 2) Release exe: host --smoke-test
$hostSmokeLog = Join-Path $out 'host-smoke.log'
Remove-Item $hostSmokeLog -ErrorAction SilentlyContinue
Run-Step 'hostSmoke' (Join-Path $root 'P2PRemote.App.exe') ('host --smoke-test "' + $hostSmokeLog + '"') $null $null
if (Test-Path $hostSmokeLog) {
    Add-Line '--- host-smoke.log ---'
    Get-Content $hostSmokeLog -Encoding UTF8 | ForEach-Object { Add-Line $_ }
}

# 3) AppTests full (built from source at b282afb)
$appTestsExe = Join-Path $root 'repo\tests\P2PRemote.AppTests\bin\Release\net10.0-windows\win-x64\P2PRemote.AppTests.exe'
Run-Step 'appTests' $appTestsExe '' (Join-Path $out 'apptests-out.txt') (Join-Path $out 'apptests-err.txt')
if (Test-Path (Join-Path $out 'apptests-out.txt')) {
    Add-Line '--- apptests-out.txt ---'
    Get-Content (Join-Path $out 'apptests-out.txt') -Encoding UTF8 | ForEach-Object { Add-Line $_ }
}

# 4) Independent UI verification (geometry + pixel + screenshots)
$uiVerifyExe = Join-Path $root 'UiVerify\bin\Release\net10.0-windows\win-x64\UiVerify.exe'
Run-Step 'uiVerify' $uiVerifyExe ('"' + $out + '"') (Join-Path $out 'uiverify-out.txt') (Join-Path $out 'uiverify-err.txt')
if (Test-Path (Join-Path $out 'uiverify-err.txt')) {
    $errText = Get-Content (Join-Path $out 'uiverify-err.txt') -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
    if ($errText -and $errText.Trim().Length -gt 0) { Add-Line '--- uiverify-err.txt ---'; Add-Line $errText }
}

# 5) UIA on the actual release exe
$uiaExe = Join-Path $root 'ReleaseExeUia\bin\Release\net10.0-windows\ReleaseExeUia.exe'
Run-Step 'releaseExeUia' $uiaExe ((Join-Path $root 'P2PRemote.App.exe') + ' "' + $out + '"') (Join-Path $out 'uia-out.txt') (Join-Path $out 'uia-err.txt')
if (Test-Path (Join-Path $out 'release-exe-uia-report.txt')) {
    Add-Line '--- release-exe-uia-report.txt ---'
    Get-Content (Join-Path $out 'release-exe-uia-report.txt') -Encoding UTF8 | ForEach-Object { Add-Line $_ }
}
if (Test-Path (Join-Path $out 'ui-verify-report.txt')) {
    Add-Line '--- ui-verify-report.txt ---'
    Get-Content (Join-Path $out 'ui-verify-report.txt') -Encoding UTF8 | ForEach-Object { Add-Line $_ }
}

$remain = @(Get-Process -Name 'P2PRemote.App' -ErrorAction SilentlyContinue)
Add-Line ("postAppProcesses=" + $remain.Count)
Add-Line ("END " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Add-Line 'DONE'
