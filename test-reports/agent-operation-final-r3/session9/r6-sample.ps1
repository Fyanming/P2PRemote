$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$out='C:\tmp\p2prm-r6\sample-summary.txt'
$log=New-Object System.Collections.ArrayList
function L($m){ [void]$log.Add($m); $log | Set-Content $out -Encoding UTF8 }
$hlog=Get-Content 'C:\tmp\p2prm-r6\host-s9.log' -Raw -Encoding UTF8
$m=[regex]::Matches($hlog,'observed=[0-9\.]+:(\d+)'); $hp=[int]$m[$m.Count-1].Groups[1].Value
L "HOST_OBSERVED_PORT=$hp"
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action add -Port $hp | ForEach-Object { L $_ }
Start-Sleep -Milliseconds 500
$exe='C:\tmp\p2prm-r6\art\client\P2PRemote.Client.exe'
Remove-Item 'C:\tmp\p2prm-r6\guest2.log' -ErrorAction SilentlyContinue
$gp=Start-Process -FilePath $exe -ArgumentList 'guest-e2e','--config','C:\tmp\p2prm-r6\guest.json','--target','286342033','--seconds','20','--no-lan','--no-clipboard','--no-files','--no-portmap','--no-input','--no-display','--identity','C:\tmp\p2prm-r6\guest-identity.key','--timeout','90' -PassThru -RedirectStandardOutput 'C:\tmp\p2prm-r6\guest2.log' -RedirectStandardError 'C:\tmp\p2prm-r6\guest2.err'
$prevHost=0.0; $prevCli=0.0; $prevT=Get-Date
$maxSys=0; $maxHost=0; $maxCli=0; $gpuSeen='NA'; $gpuMax=0
for($i=0;$i -lt 25;$i++){
  Start-Sleep -Seconds 2
  $p=Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | Select-Object -First 1
  $c=Get-Process -Id $gp.Id -ErrorAction SilentlyContinue
  $now=Get-Date; $dt=($now-$prevT).TotalSeconds; $prevT=$now
  $sys=0; try { $sys=[int](Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop).PercentProcessorTime } catch {}
  $hPct=0; $cPct=0
  if($p){ $hPct=[math]::Round((($p.CPU-$prevHost)/$dt)*100,1); $prevHost=$p.CPU }
  if($c){ $cPct=[math]::Round((($c.CPU-$prevCli)/$dt)*100,1); $prevCli=$c.CPU }
  if($sys -gt $maxSys){$maxSys=$sys}; if($hPct -gt $maxHost){$maxHost=$hPct}; if($cPct -gt $maxCli){$maxCli=$cPct}
  try {
    $g=Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -ErrorAction Stop | Where-Object { $_.Name -like 'pid_*engtype_Video*' -or $_.Name -like 'pid_*engtype_3D*' } | Measure-Object -Property UtilizationPercentage -Maximum -ErrorAction SilentlyContinue
    if($g -and $g.Maximum -ne $null){ $gpuSeen='OK'; if([double]$g.Maximum -gt $gpuMax){$gpuMax=[double]$g.Maximum} }
  } catch { $gpuSeen='NA' }
  L ("{0} hostCpu={1}% clientCpu={2}% sysCpu={3}% gpuMax={4}" -f $now.ToString('HH:mm:ss'), $hPct, $cPct, $sys, $(if($gpuSeen -eq 'OK'){$gpuMax}else{'NA'}))
  if($gp.HasExited){ break }
}
try { if(-not $gp.HasExited){ $gp.WaitForExit(30000) | Out-Null } } catch {}
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action del -Port $hp | ForEach-Object { L $_ }
L ("MAX hostCpu={0}% clientCpu={1}% sysCpu={2}% gpu={3}({4})" -f $maxHost,$maxCli,$maxSys,$(if($gpuSeen -eq 'OK'){$gpuMax}else{'NA'}),$gpuSeen)
L '=== GUEST2 LOG ==='
(Get-Content 'C:\tmp\p2prm-r6\guest2.log' -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Last 20) | ForEach-Object { L $_ }
