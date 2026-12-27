# Session 9 一键截图：枚举 Host/App 全部可见窗口（含弹窗/指示器/覆盖层）并 PrintWindow 截图（不抢前台）
# 用法（Session 9，LaoFei）：powershell -STA -File C:\tmp\p2prm-s9\prep\session9-shots.ps1 -Tag agent-settings
param(
    [string]$Tag = 'shot',
    [string]$ShotsDir = 'C:\tmp\p2prm-s9\shots',
    [string]$OutFile = 'C:\tmp\p2prm-s9\shots-out.txt',
    [string[]]$ProcessNames = @('P2PRemote.Host', 'P2PRemote.App')
)
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$lib = Join-Path $PSScriptRoot 's9-uia-lib.ps1'
if (Test-Path $lib) { . $lib } else { . 'C:\tmp\p2prm-s9\prep\s9-uia-lib.ps1' }
New-Item -ItemType Directory -Force -Path $ShotsDir | Out-Null
$log = New-Object System.Collections.ArrayList
$stamp = Get-Date -Format 'HHmmss'
$idx = 0
foreach ($name in $ProcessNames) {
    Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        $proc = $_
        $wins = @(Get-S9Windows -ProcessId $proc.Id)
        [void]$log.Add("PROC $name pid=$($proc.Id) session=$($proc.SessionId) windows=$($wins.Count)")
        foreach ($w in $wins) {
            if ([string]::IsNullOrWhiteSpace($w.Title)) { continue }
            $idx++
            $safe = ($w.Title -replace '[^\w\u4e00-\u9fff\-]', '_')
            if ($safe.Length -gt 28) { $safe = $safe.Substring(0, 28) }
            $file = "{0}_{1}_{2}_{3}.png" -f $stamp, $Tag, $idx, $safe
            $ok = Save-S9WindowShot -Hwnd $w.Hwnd -Path (Join-Path $ShotsDir $file)
            [void]$log.Add("WIN hwnd=$($w.Hwnd) title=$($w.Title) shot=$file ok=$ok")
        }
    }
}
if ($idx -eq 0) { [void]$log.Add('NO_VISIBLE_WINDOWS') }
$log | Set-Content -Path $OutFile -Encoding UTF8
Get-Content $OutFile -Encoding UTF8
