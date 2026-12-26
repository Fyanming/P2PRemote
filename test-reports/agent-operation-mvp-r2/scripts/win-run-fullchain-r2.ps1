[Console]::OutputEncoding = [Text.Encoding]::UTF8
$acc = Get-Content C:\tmp\r2-account.json -Raw | ConvertFrom-Json
$dir = 'C:\tmp\p2prm-r2-chain-' + (Get-Random)
& powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\win-fullchain-r2.ps1 `
  -Dir $dir `
  -Exe 'C:\tmp\p2prm-r2-win\agentcli\P2PRemote.AgentCli.exe' `
  -User $acc.username `
  -Pass $acc.password `
  -HostId $acc.host.id `
  -HostSecret $acc.host.secret `
  -CtrlId $acc.controller.id `
  -CtrlSecret $acc.controller.secret `
  -Port 47831
Write-Output ('CHAINDIR=' + $dir)
