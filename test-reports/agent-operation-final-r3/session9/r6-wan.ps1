param([string]$Mode='direct',[string]$Port='47861',[string]$OutFile='C:\tmp\p2prm-r6\wan-result.txt')
$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$log = New-Object System.Collections.ArrayList
function L($m) { [void]$log.Add($m); $log | Set-Content $OutFile -Encoding UTF8 }
Remove-Item 'C:\tmp\p2prm-r6\ctrl.log','C:\tmp\p2prm-r6\ctrl.err' -ErrorAction SilentlyContinue
$c=Start-Process -FilePath 'C:\tmp\p2prm-r6\art\agentcli\P2PRemote.AgentCli.exe' -ArgumentList 'controller','--device','249569664','--secret','c0fb18d684b751fae34d3727758e00f533b17a2bcca032ad','--allowed','286342033','--user','r6_77cd8bbc','--password','r6test123456','--harness-approval','off','--dev-plaintext-key','--identity','C:\tmp\p2prm-r6\ctrl.key','--token-file','C:\tmp\p2prm-r6\ctrl-token.dat','--audit-dir','C:\tmp\p2prm-r6\ctrl-audit','--port',$Port -PassThru -RedirectStandardOutput 'C:\tmp\p2prm-r6\ctrl.log' -RedirectStandardError 'C:\tmp\p2prm-r6\ctrl.err'
Start-Sleep -Seconds 6
$clog = Get-Content 'C:\tmp\p2prm-r6\ctrl.log' -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
$hlog = Get-Content 'C:\tmp\p2prm-r6\host-s9.log' -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
L ("CTRL_OBSERVED=" + ([regex]::Match($clog,'observed=([0-9\.]+):(\d+)').Value))
L ("HOST_OBSERVED=" + ([regex]::Match($hlog,'observed=([0-9\.]+):(\d+)').Value))
if ($Mode -eq 'relay') {
  $hp = [regex]::Match($hlog,'observed=[0-9\.]+:(\d+)').Groups[1].Value
  $cp = [regex]::Match($clog,'observed=[0-9\.]+:(\d+)').Groups[1].Value
  if ($hp) { & powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action add -Port ([int]$hp) | ForEach-Object { L $_ } }
  if ($cp) { & powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action add -Port ([int]$cp) | ForEach-Object { L $_ } }
  Start-Sleep -Milliseconds 500
}
$m = [regex]::Match($clog, 'AGENT_API_READY url=(\S+) token=([0-9a-f]{64})')
if ($m.Success) {
  $url=$m.Groups[1].Value; $token=$m.Groups[2].Value
  $sw=[System.Diagnostics.Stopwatch]::StartNew()
  try {
    $r=Invoke-WebRequest -Method POST -Uri ($url+'/v1/sessions') -Headers @{Authorization='Bearer '+$token} -ContentType 'application/json' -Body '{"deviceId":"286342033","waitMs":25000}' -UseBasicParsing -TimeoutSec 35
    $sw.Stop(); L ("SESSION_HTTP=" + [int]$r.StatusCode + " ms=" + $sw.ElapsedMilliseconds + " BODY=" + $r.Content)
    if ($r.Content -match '"sessionId":"([^"]+)"') { $sid=$Matches[1]; try { Invoke-WebRequest -Method DELETE -Uri ($url+'/v1/sessions/'+$sid) -Headers @{Authorization='Bearer '+$token} -UseBasicParsing -TimeoutSec 10 | Out-Null } catch {} }
  } catch {
    $sw.Stop(); $resp=$_.Exception.Response
    if ($resp) { $sr=New-Object IO.StreamReader($resp.GetResponseStream()); L ("SESSION_HTTP=" + [int]$resp.StatusCode + " ms=" + $sw.ElapsedMilliseconds + " BODY=" + $sr.ReadToEnd()) } else { L ("SESSION_ERR=" + $_.Exception.Message) }
  }
} else { L 'NO_API_READY' }
Start-Sleep -Milliseconds 800
Stop-Process -Id $c.Id -Force -ErrorAction SilentlyContinue
if ($Mode -eq 'relay') {
  $hp = [regex]::Match($hlog,'observed=[0-9\.]+:(\d+)').Groups[1].Value
  $cp = [regex]::Match($clog,'observed=[0-9\.]+:(\d+)').Groups[1].Value
  if ($hp) { & powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action del -Port ([int]$hp) | ForEach-Object { L $_ } }
  if ($cp) { & powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action del -Port ([int]$cp) | ForEach-Object { L $_ } }
}
L '=== HOST LOG TAIL ==='
(Get-Content 'C:\tmp\p2prm-r6\host-s9.log' -Encoding UTF8 -Tail 30 -ErrorAction SilentlyContinue) | ForEach-Object { L $_ }
L '=== CTRL LOG TAIL ==='
(Get-Content 'C:\tmp\p2prm-r6\ctrl.log' -Encoding UTF8 -Tail 15 -ErrorAction SilentlyContinue) | ForEach-Object { L $_ }
