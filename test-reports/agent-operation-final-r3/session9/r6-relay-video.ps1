$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$out='C:\tmp\p2prm-r6\relay-video-summary.txt'
$log=New-Object System.Collections.ArrayList
function L($m){ [void]$log.Add($m); $log | Set-Content $out -Encoding UTF8 }
$hlog=Get-Content 'C:\tmp\p2prm-r6\host-s9.log' -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
$matches=[regex]::Matches($hlog,'observed=[0-9\.]+:(\d+)')
if($matches.Count -eq 0){ L 'NO_HOST_OBSERVED'; exit 1 }
$hp=[int]$matches[$matches.Count-1].Groups[1].Value
L "HOST_OBSERVED_PORT=$hp"
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action add -Port $hp | ForEach-Object { L $_ }
Start-Sleep -Milliseconds 500
$hostStart=(Get-Date).ToString('HH:mm:ss.fff')
$before=Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | Select-Object -First 1
$t0=Get-Date
$job=Start-Job -ScriptBlock {
  param($hpPort)
  $samples=@()
  for($i=0;$i -lt 30;$i++){
    Start-Sleep -Seconds 2
    $p=Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | Select-Object -First 1
    $c=Get-Process P2PRemote.Client -ErrorAction SilentlyContinue | Select-Object -First 1
    $sys=$null
    try { $sys=(Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction Stop).PercentProcessorTime } catch {}
    $gpu='NA'
    try { $g=(Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -ErrorAction Stop | Where-Object { $_.Name -like 'pid_*engtype_Video*' } | Measure-Object -Property UtilizationPercentage -Maximum -ErrorAction SilentlyContinue); if($g -and $g.Maximum){ $gpu=[math]::Round($g.Maximum,1) } } catch { $gpu='NA' }
    $samples += ("{0} hostCpu={1} clientCpu={2} sysCpu={3} gpuVideoMax={4}" -f (Get-Date -Format 'HH:mm:ss'), $(if($p){[math]::Round($p.CPU,1)}else{'NA'}), $(if($c){[math]::Round($c.CPU,1)}else{'NA'}), $sys, $gpu)
  }
  $samples
} -ArgumentList $hp
$exe='C:\tmp\p2prm-r6\art\client\P2PRemote.Client.exe'
& $exe guest-e2e --config 'C:\tmp\p2prm-r6\guest.json' --target '286342033' --seconds 45 --no-lan --no-clipboard --no-files --no-portmap --no-input --no-display --identity 'C:\tmp\p2prm-r6\guest-identity.key' --timeout 120 2>&1 | ForEach-Object { "$(Get-Date -Format 'HH:mm:ss.fff') $_" } | Set-Content 'C:\tmp\p2prm-r6\guest.log' -Encoding UTF8
$t1=Get-Date
Stop-Job $job -ErrorAction SilentlyContinue; Receive-Job $job | Set-Content 'C:\tmp\p2prm-r6\samples.txt' -Encoding UTF8; Remove-Job $job -Force -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\r6-fw.ps1 -Action del -Port $hp | ForEach-Object { L $_ }
L ("RUN_SECONDS=" + [math]::Round(($t1-$t0).TotalSeconds,1))
L '=== GUEST LOG ==='
(Get-Content 'C:\tmp\p2prm-r6\guest.log' -Encoding UTF8 -ErrorAction SilentlyContinue) | ForEach-Object { L $_ }
L '=== SAMPLES (tail) ==='
(Get-Content 'C:\tmp\p2prm-r6\samples.txt' -ErrorAction SilentlyContinue | Select-Object -Last 12) | ForEach-Object { L $_ }
L '=== HOST LOG (since test) ==='
(Get-Content 'C:\tmp\p2prm-r6\host-s9.log' -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Last 60) | ForEach-Object { L $_ }
