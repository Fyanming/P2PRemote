$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
Remove-Item 'C:\tmp\p2prm-s9\ctrl.log','C:\tmp\p2prm-s9\ctrl.err' -ErrorAction SilentlyContinue
$c=Start-Process -FilePath 'C:\tmp\p2prm-s9\art\agentcli\P2PRemote.AgentCli.exe' -ArgumentList 'controller','--device','375347448','--secret','618cdeab349e59cc22f384ed05d97398bb514b5036971483','--allowed','864590150','--user','s9_64bf6d34','--password','s9test123456','--harness-approval','off','--dev-plaintext-key','--identity','C:\tmp\p2prm-s9\ctrl.key','--token-file','C:\tmp\p2prm-s9\ctrl-token.dat','--audit-dir','C:\tmp\p2prm-s9\ctrl-audit','--port','47861' -PassThru -RedirectStandardOutput 'C:\tmp\p2prm-s9\ctrl.log' -RedirectStandardError 'C:\tmp\p2prm-s9\ctrl.err'
Start-Sleep -Seconds 6
$log = Get-Content 'C:\tmp\p2prm-s9\ctrl.log' -Raw -ErrorAction SilentlyContinue
$m = [regex]::Match($log, 'AGENT_API_READY url=(\S+) token=([0-9a-f]{64})')
if ($m.Success) {
  $url=$m.Groups[1].Value; $token=$m.Groups[2].Value
  try {
    $r=Invoke-WebRequest -Method POST -Uri ($url+'/v1/sessions') -Headers @{Authorization='Bearer '+$token} -ContentType 'application/json' -Body '{"deviceId":"864590150","waitMs":15000}' -UseBasicParsing -TimeoutSec 25
    Write-Output ('SESSION_HTTP=' + [int]$r.StatusCode + ' BODY=' + $r.Content)
  } catch {
    $resp=$_.Exception.Response
    if ($resp) { $sr=New-Object IO.StreamReader($resp.GetResponseStream()); Write-Output ('SESSION_HTTP=' + [int]$resp.StatusCode + ' BODY=' + $sr.ReadToEnd()) } else { Write-Output ('SESSION_ERR=' + $_.Exception.Message) }
  }
} else { Write-Output 'NO_API_READY' }
Start-Sleep -Milliseconds 300
Stop-Process -Id $c.Id -Force -ErrorAction SilentlyContinue
Write-Output '=== HOST LOG ==='
Get-Content 'C:\tmp\p2prm-s9\host-ui.log' -Encoding UTF8 -Tail 30 -ErrorAction SilentlyContinue
Write-Output '=== CTRL LOG ==='
Get-Content 'C:\tmp\p2prm-s9\ctrl.log' -Encoding UTF8 -Tail 20 -ErrorAction SilentlyContinue
