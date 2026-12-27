$ErrorActionPreference='Continue'
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\std-user-create.ps1 -UserName 'P2PRmStd' -Password 'P2PStd2026x' -OutFile 'C:\tmp\p2prm-r6\std-user.json' | Out-String | Write-Output
$stdDir='C:\tmp\p2prm-r6\std'
icacls $stdDir /grant 'P2PRmStd:(OI)(CI)M' | Out-Null
Get-Content (Join-Path $stdDir 'run-std-host.cmd') -Raw
$sec=ConvertTo-SecureString 'P2PStd2026x' -AsPlainText -Force
$cred=New-Object System.Management.Automation.PSCredential('P2PRmStd',$sec)
$p=Start-Process -FilePath 'C:\Windows\System32\cmd.exe' -ArgumentList '/c','whoami /user > C:\tmp\p2prm-r6\std\whoami.txt 2>&1' -Credential $cred -WorkingDirectory $stdDir -WindowStyle Hidden -PassThru -Wait
Write-Output ("WHOAMI_EXIT=" + $p.ExitCode)
Get-Content (Join-Path $stdDir 'whoami.txt') -ErrorAction SilentlyContinue
# test access to art
$p2=Start-Process -FilePath 'C:\Windows\System32\cmd.exe' -ArgumentList '/c','dir C:\tmp\p2prm-r6\art\agentcli > C:\tmp\p2prm-r6\std\dir.txt 2>&1' -Credential $cred -WorkingDirectory $stdDir -WindowStyle Hidden -PassThru -Wait
Write-Output ("DIR_EXIT=" + $p2.ExitCode)
Get-Content (Join-Path $stdDir 'dir.txt') -ErrorAction SilentlyContinue | Select-Object -First 6
# run host cmd directly and wait 8s
$p3=Start-Process -FilePath 'C:\Windows\System32\cmd.exe' -ArgumentList '/c','C:\tmp\p2prm-r6\std\run-std-host.cmd' -Credential $cred -WorkingDirectory $stdDir -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 8
Write-Output ("HOST_LAUNCH_PID=" + $p3.Id + " exited=" + $p3.HasExited)
Get-Process P2PRemote.AgentCli -ErrorAction SilentlyContinue | Select-Object Id,SessionId | Format-Table -AutoSize
Write-Output '--- host.log ---'
Get-Content (Join-Path $stdDir 'host.log') -Encoding UTF8 -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process | ForEach-Object { $o=$null; try { $o=$_.GetOwner().User } catch {}; if($o -eq 'P2PRmStd'){ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
Start-Sleep -Milliseconds 500
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\std-user-delete.ps1 -UserName 'P2PRmStd' | Out-String | Write-Output
