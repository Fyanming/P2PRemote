param(
    [string]$Dir,
    [string]$Exe,
    [string]$User,
    [string]$Pass,
    [string]$HostId,
    [string]$HostSecret,
    [string]$CtrlId,
    [string]$CtrlSecret,
    [int]$Port = 47831
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $Dir | Out-Null

$confirmFile = Join-Path $Dir 'confirm.txt'
[IO.File]::WriteAllText($confirmFile, "y`r`nCONFIRM`r`ny`r`n", (New-Object Text.ASCIIEncoding))
$hostLog = Join-Path $Dir 'host.log'
$ctrlLog = Join-Path $Dir 'ctrl.log'
$hostCmd = Join-Path $Dir 'host.cmd'
$ctrlCmd = Join-Path $Dir 'ctrl.cmd'

$hostLine = '"' + $Exe + '" host --device ' + $HostId + ' --secret ' + $HostSecret + ' --identity "' + (Join-Path $Dir 'host.key') + '" --audit-dir "' + (Join-Path $Dir 'host-audit') + '" --confirm-timeout-sec 60 < "' + $confirmFile + '" > "' + $hostLog + '" 2>&1'
$ctrlLine = '"' + $Exe + '" controller --device ' + $CtrlId + ' --secret ' + $CtrlSecret + ' --allowed ' + $HostId + ' --user ' + $User + ' --password ' + $Pass + ' --identity "' + (Join-Path $Dir 'ctrl.key') + '" --token-file "' + (Join-Path $Dir 'api-token.dat') + '" --audit-dir "' + (Join-Path $Dir 'ctrl-audit') + '" --port ' + $Port + ' > "' + $ctrlLog + '" 2>&1'
[IO.File]::WriteAllText($hostCmd, "@echo off`r`n" + $hostLine + "`r`n", (New-Object Text.ASCIIEncoding))
[IO.File]::WriteAllText($ctrlCmd, "@echo off`r`n" + $ctrlLine + "`r`n", (New-Object Text.ASCIIEncoding))

$pHost = Start-Process -FilePath cmd.exe -ArgumentList '/c', ('"' + $hostCmd + '"') -PassThru -WindowStyle Hidden
$deadline = (Get-Date).AddSeconds(40)
$hostText = ''
while ((Get-Date) -lt $deadline) {
    $hostText = Get-Content $hostLog -Raw -ErrorAction SilentlyContinue
    if ($hostText -match '\[host-agent\][^\r\n]*device=[^\r\n]*punch=') { break }
    Start-Sleep -Milliseconds 300
}
Write-Output ('HOST_READY=' + ($hostText -match '\[host-agent\][^\r\n]*device=[^\r\n]*punch='))

$pCtrl = Start-Process -FilePath cmd.exe -ArgumentList '/c', ('"' + $ctrlCmd + '"') -PassThru -WindowStyle Hidden
$deadline = (Get-Date).AddSeconds(45)
$ctrlText = ''
$url = ''
$token = ''
while ((Get-Date) -lt $deadline) {
    $ctrlText = Get-Content $ctrlLog -Raw -ErrorAction SilentlyContinue
    if ($ctrlText -match 'AGENT_API_READY url=(http://127\.0\.0\.1:\d+) token=([0-9a-f]{64})') {
        $url = $Matches[1]
        $token = $Matches[2]
        break
    }
    Start-Sleep -Milliseconds 300
}
if (-not $url) {
    Write-Output 'CTRL_NOT_READY'
    Write-Output $ctrlText
    Write-Output $hostText
    Get-CimInstance Win32_Process -Filter "Name='P2PRemote.AgentCli.exe'" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    exit 1
}
Write-Output ('CTRL_READY url=' + $url + ' tokenLen=' + $token.Length)

$run1 = & $Exe run --url $url --token $token --device $HostId --command "Write-Output ('full-'+'chain-ok') token=hostchainsecret" --wait-timeout-ms 60000 2>&1 | Out-String
Write-Output '--- RUN1_DANGEROUS ---'
Write-Output $run1
$run2 = & $Exe run --url $url --token $token --device $HostId --command "Write-Output 'normal-ok'" --wait-timeout-ms 60000 2>&1 | Out-String
Write-Output '--- RUN2_NORMAL ---'
Write-Output $run2

Start-Sleep -Milliseconds 1000
Get-CimInstance Win32_Process -Filter "Name='P2PRemote.AgentCli.exe'" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
try { Stop-Process -Id $pCtrl.Id -Force -ErrorAction SilentlyContinue } catch {}
try { Stop-Process -Id $pHost.Id -Force -ErrorAction SilentlyContinue } catch {}
Start-Sleep -Milliseconds 500

$hostText = Get-Content $hostLog -Raw -ErrorAction SilentlyContinue
$ctrlText = Get-Content $ctrlLog -Raw -ErrorAction SilentlyContinue
Write-Output '--- HOST_LOG ---'
Write-Output $hostText
Write-Output '--- CTRL_LOG ---'
Write-Output $ctrlText

$hostAudit = ''
$hostAuditDir = Join-Path $Dir 'host-audit'
if (Test-Path $hostAuditDir) {
    $hostAudit = ((Get-ChildItem $hostAuditDir -Filter *.jsonl | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n")
}
$ctrlAudit = ''
$ctrlAuditDir = Join-Path $Dir 'ctrl-audit'
if (Test-Path $ctrlAuditDir) {
    $ctrlAudit = ((Get-ChildItem $ctrlAuditDir -Filter *.jsonl | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n")
}
$sid = ''
if ($run1 -match '"sessionId":"(ses_[0-9a-f]+)"') { $sid = $Matches[1] }
Write-Output ('AUDIT hostLen=' + $hostAudit.Length + ' ctrlLen=' + $ctrlAudit.Length + ' sid=' + $sid)
Write-Output ('AUDIT_HOST logicalOpen=' + ($hostAudit -match '"scope":"logical"') + ' execFinished=' + ($hostAudit -match '"event":"exec_finished"') + ' hasSecret=' + ($hostAudit -match 'hostchainsecret') + ' hasOutput=' + ($hostAudit -match 'full-chain-ok') + ' sidMatch=' + ($sid -ne '' -and $hostAudit.Contains($sid)) + ' closeLogical=' + ($hostAudit -match '"event":"session_close"'))
Write-Output ('AUDIT_CTRL hasSecret=' + ($ctrlAudit -match 'hostchainsecret') + ' hasOutput=' + ($ctrlAudit -match 'full-chain-ok') + ' sidMatch=' + ($sid -ne '' -and $ctrlAudit.Contains($sid)))
Write-Output ('LOG_HOST ppe1=' + ($hostText -match 'PPE1') + ' pathDirect=' + ($hostText -match 'path=direct') + ' sameOwner=' + ($hostText -match 'sameOwner=True') + ' e2e=' + ($hostText -match 'e2e=True') + ' dangerous=' + ($hostText -match 'dangerous') + ' confirmWord=' + ($hostText -match 'CONFIRM') + ' stepBack=' + ($hostText -match ' b '))
Write-Output ('LOG_CTRL ppe1=' + ($ctrlText -match 'PPE1') + ' pathDirect=' + ($ctrlText -match 'path=direct'))
Write-Output ('RUN1_OK=' + (($run1 -match 'HARNESS_RESULT PASS state=exited exitCode=0') -and ($run1 -match 'full-chain-ok')) + ' RUN2_OK=' + (($run2 -match 'HARNESS_RESULT PASS state=exited exitCode=0') -and ($run2 -match 'normal-ok')))
Write-Output '--- ACL ---'
if (Test-Path $hostAuditDir) { & icacls $hostAuditDir }
Write-Output '--- DONE ---'
