$ErrorActionPreference = 'Stop'
$taskName = 'P2PVerifyV021'
$out = 'C:\tmp\p2p-verify\out'
$summary = Join-Path $out 'session1-summary.txt'
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
Remove-Item $summary -ErrorAction SilentlyContinue
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\tmp\p2p-verify\scripts\run-session1.ps1'
$principal = New-ScheduledTaskPrincipal -UserId 'DESKTOP-N24G7E3\laofei' -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 6) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Output 'STARTED'
$deadline = (Get-Date).AddSeconds(240)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 1000
    if (Test-Path $summary) {
        $txt = Get-Content $summary -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
        if ($txt -and $txt.Contains('DONE')) { break }
    }
}
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
if (Test-Path $summary) { Get-Content $summary -Encoding UTF8 } else { Write-Output 'NO_SUMMARY' }
