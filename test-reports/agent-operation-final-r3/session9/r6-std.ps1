$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$out='C:\tmp\p2prm-r6\std-summary.txt'
$log=New-Object System.Collections.ArrayList
function L($m){ [void]$log.Add($m); $log | Set-Content $out -Encoding UTF8 }
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\std-user-create.ps1 -UserName 'P2PRmStd' -Password 'P2PStd2026x' -OutFile 'C:\tmp\p2prm-r6\std-user.json' 2>&1 | ForEach-Object { L $_ }
$stdDir='C:\tmp\p2prm-r6\std'
New-Item -ItemType Directory -Force -Path $stdDir | Out-Null
icacls $stdDir /grant 'P2PRmStd:(OI)(CI)M' | Out-Null
secedit /export /cfg C:\tmp\p2prm-r6\secpol-orig.inf /areas USER_RIGHTS > $null 2>&1
$sid=(New-Object System.Security.Principal.NTAccount('P2PRmStd')).Translate([System.Security.Principal.SecurityIdentifier]).Value
$inf=Get-Content C:\tmp\p2prm-r6\secpol-orig.inf -Raw -Encoding Unicode
if($inf -match 'SeBatchLogonRight\s*=\s*(.*)'){ $line='SeBatchLogonRight = ' + $Matches[1].Trim() + ',*' + $sid; $inf=$inf -replace 'SeBatchLogonRight\s*=\s*.*', $line } else { $inf=$inf -replace '(\[Privilege Rights\])', ("`$1`r`nSeBatchLogonRight = *" + $sid) }
[IO.File]::WriteAllText('C:\tmp\p2prm-r6\secpol-new.inf', $inf, [Text.Encoding]::Unicode)
secedit /configure /db C:\tmp\p2prm-r6\secpol.sdb /cfg C:\tmp\p2prm-r6\secpol-new.inf /areas USER_RIGHTS > $null 2>&1
L ("SECPOL_ADDED sid=" + $sid)
[IO.File]::WriteAllText((Join-Path $stdDir 'approve.txt'), "y`r`ny`r`n", (New-Object Text.ASCIIEncoding))
$cmd = '@echo off' + "`r`n" + '"C:\tmp\p2prm-r6\art\agentcli\P2PRemote.AgentCli.exe" host --device 741798722 --secret bd8759d7bc49962e6418049609c2c541421b5279c9eda85c --identity "' + (Join-Path $stdDir 'identity.key') + '" --audit-dir "' + (Join-Path $stdDir 'host-audit') + '" --admin-allowed --confirm-timeout-sec 60 < "' + (Join-Path $stdDir 'approve.txt') + '" > "' + (Join-Path $stdDir 'host.log') + '" 2>&1' + "`r`n"
[IO.File]::WriteAllText((Join-Path $stdDir 'run-std-host.cmd'), $cmd, (New-Object Text.ASCIIEncoding))
schtasks /Create /TN P2PRmR6StdHost /TR "cmd /c C:\tmp\p2prm-r6\std\run-std-host.cmd" /SC ONCE /ST 23:59 /RU P2PRmStd /RP P2PStd2026x /RL LIMITED /F | ForEach-Object { L ("SCHTASKS_CREATE=" + $_) }
schtasks /Run /TN P2PRmR6StdHost | ForEach-Object { L ("SCHTASKS_RUN=" + $_) }
$deadline=(Get-Date).AddSeconds(35)
while((Get-Date) -lt $deadline){ $t=Get-Content (Join-Path $stdDir 'host.log') -Raw -Encoding UTF8 -ErrorAction SilentlyContinue; if($t -match 'punch=' -or $t -match '就绪'){ break }; Start-Sleep -Milliseconds 500 }
$hp=Get-Process P2PRemote.AgentCli -ErrorAction SilentlyContinue | Select-Object -First 1
L ("STD_HOST_PROC=" + $(if($hp){ "pid=$($hp.Id) session=$($hp.SessionId)" } else { 'none' }))
$ctrlArgs=@('controller','--device','249569664','--secret','c0fb18d684b751fae34d3727758e00f533b17a2bcca032ad','--allowed','741798722','--user','r6_77cd8bbc','--password','r6test123456','--harness-approval','off','--dev-plaintext-key','--identity','C:\tmp\p2prm-r6\ctrl-std.key','--token-file','C:\tmp\p2prm-r6\ctrl-std-token.dat','--audit-dir','C:\tmp\p2prm-r6\ctrl-std-audit','--port','47864')
$c=Start-Process -FilePath 'C:\tmp\p2prm-r6\art\agentcli\P2PRemote.AgentCli.exe' -ArgumentList $ctrlArgs -PassThru -RedirectStandardOutput 'C:\tmp\p2prm-r6\ctrl-std.log' -RedirectStandardError 'C:\tmp\p2prm-r6\ctrl-std.err'
Start-Sleep -Seconds 6
$clog=Get-Content 'C:\tmp\p2prm-r6\ctrl-std.log' -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
$m=[regex]::Match($clog,'AGENT_API_READY url=(\S+) token=([0-9a-f]{64})')
if(-not $m.Success){ L 'NO_API_READY'; L $clog; exit 1 }
$base=$m.Groups[1].Value; $tok=$m.Groups[2].Value; $hdr=@{Authorization='Bearer '+$tok}
function Api($method,$path,$body){
  $p=@{Method=$method;Uri=($base+$path);Headers=$hdr;UseBasicParsing=$true;TimeoutSec=40}
  if($body -ne $null){ $p['Body']=$body; $p['ContentType']='application/json' }
  try { $r=Invoke-WebRequest @p; return [pscustomobject]@{Status=[int]$r.StatusCode;Body=$r.Content} } catch { $resp=$_.Exception.Response; if($resp){ $sr=New-Object IO.StreamReader($resp.GetResponseStream()); return [pscustomobject]@{Status=[int]$resp.StatusCode;Body=$sr.ReadToEnd()} } else { return [pscustomobject]@{Status=0;Body=$_.Exception.Message} } }
}
function WaitJob($jobId){
  for($i=0;$i -lt 40;$i++){ $g=Api 'GET' ('/v1/jobs/'+$jobId) $null; $j=$g.Body | ConvertFrom-Json; if($j.job.state -in @('exited','denied','failed','cancelled','timeout')){ return $j }; Start-Sleep -Milliseconds 250 }; return $null
}
$r=Api 'POST' '/v1/sessions' ('{"deviceId":"741798722","waitMs":25000}')
L ("STD_SESSION_HTTP=" + $r.Status + " BODY=" + $r.Body)
$sid=($r.Body | ConvertFrom-Json).sessionId
$ar=Api 'POST' ('/v1/sessions/'+$sid+'/admin-request') '{"reason":"std-user-acceptance"}'
L ("ADMIN_REQUEST_HTTP=" + $ar.Status + " BODY=" + $ar.Body)
Start-Sleep -Seconds 2
$er=Api 'POST' ('/v1/sessions/'+$sid+'/exec') '{"command":"Stop-Service -Name WinDefend -Force","shell":"powershell","timeoutMs":10000}'
L ("ADMIN_EXEC_HTTP=" + $er.Status + " BODY=" + $er.Body)
$ej=($er.Body | ConvertFrom-Json).jobId; $ejj=WaitJob $ej
L ("ADMIN_EXEC_JOB=" + ($ejj | ConvertTo-Json -Depth 6 -Compress))
$nr=Api 'POST' ('/v1/sessions/'+$sid+'/exec') '{"command":"whoami /groups","shell":"cmd","timeoutMs":15000}'
L ("NORMAL_EXEC_HTTP=" + $nr.Status + " BODY=" + $nr.Body)
$nj=($nr.Body | ConvertFrom-Json).jobId; $njj=WaitJob $nj
L ("NORMAL_EXEC_JOB=" + ($njj | ConvertTo-Json -Depth 6 -Compress))
$no=Api 'GET' ('/v1/jobs/'+$nj+'/output?afterSeq=0') $null
$o=$no.Body | ConvertFrom-Json
$txt=($o.chunks | ForEach-Object { if($_.encoding -eq 'base64'){ [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_.data)) } else { $_.data } }) -join ''
L ("NORMAL_OUTPUT_HAS_ADMIN_SID=" + ($txt -match 'S-1-5-32-544') + " HAS_MEDIUM=" + ($txt -match 'S-1-16-8192') + " OUTPUT_TAIL=" + ($txt.Substring([Math]::Max(0,$txt.Length-260)) -replace "`r?`n",' | '))
try { Api 'DELETE' ('/v1/sessions/'+$sid) $null | Out-Null } catch {}
Stop-Process -Id $c.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
L '=== STD HOST LOG ==='
(Get-Content (Join-Path $stdDir 'host.log') -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Last 40) | ForEach-Object { L $_ }
L '=== AUDIT VERIFY ==='
$ad=Join-Path $stdDir 'host-audit'
$vf = & 'C:\tmp\p2prm-r6\art\agentcli\P2PRemote.AgentCli.exe' verify-audit --dir $ad --type host 2>&1 | Out-String
L ("VERIFY_EXIT=" + $LASTEXITCODE + " OUT=" + ($vf -replace "`r?`n",' | '))
L '=== AUDIT ACL ==='
(icacls $ad 2>&1 | Out-String).Split("`n") | Where-Object { $_ -match 'P2PRmStd|Users|SYSTEM|Administrators|root' } | ForEach-Object { L $_.Trim() }
Get-CimInstance Win32_Process | ForEach-Object { $o=$null; try { $o=$_.GetOwner().User } catch {}; if($o -eq 'P2PRmStd'){ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
Start-Sleep -Milliseconds 800
L '=== DELETE STD USER ==='
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\std-user-delete.ps1 -UserName 'P2PRmStd' 2>&1 | ForEach-Object { L $_ }
L ("DELETE_EXIT=" + $LASTEXITCODE)
secedit /configure /db C:\tmp\p2prm-r6\secpol-restore.sdb /cfg C:\tmp\p2prm-r6\secpol-orig.inf /areas USER_RIGHTS > $null 2>&1
L ('SECPOL_RESTORED=' + $LASTEXITCODE)
L 'STD_TEST_DONE'
