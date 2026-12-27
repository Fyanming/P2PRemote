param([string]$Script = 'C:\tmp\p2prm-s9\probe.ps1', [string]$Task = 'P2PRmS9Exec', [int]$Wait = 12, [string]$Out = 'C:\tmp\p2prm-s9\task-out.txt')
$a = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c powershell.exe -NoProfile -ExecutionPolicy Bypass -File $Script > $Out 2>&1"
$p = New-ScheduledTaskPrincipal -UserId 'LaoFei' -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $Task -Action $a -Principal $p -Force | Out-Null
Start-ScheduledTask -TaskName $Task
Start-Sleep -Seconds $Wait
$info = Get-ScheduledTaskInfo -TaskName $Task
Write-Output ("TASK_LAST_RESULT=" + $info.LastTaskResult)
Unregister-ScheduledTask -TaskName $Task -Confirm:$false
