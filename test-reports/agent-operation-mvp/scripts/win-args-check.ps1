$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$s = @'
Write-Output 'a''b' '$env:USERNAME' '"q"' 'a b' ''
'@
$b = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($s))
Write-Output 'PS_ARGS_OUT_BEGIN'
& powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand $b
Write-Output 'PS_ARGS_OUT_END'

$b2 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('Write-Output ABBREV_OK'))
foreach ($flag in @('-encoded', '-enco', '-encod', '-enc')) {
    Write-Output ("PS_ABBREV_BEGIN " + $flag)
    & powershell.exe -NoLogo -NoProfile -NonInteractive $flag $b2
    Write-Output ("PS_ABBREV_END " + $flag + " exit=" + $LASTEXITCODE)
}

$cmd = "@echo off`r`nchcp 65001>nul`r`necho `"%%USERNAME%%`"`r`n"
[IO.File]::WriteAllText('C:\tmp\argtest.cmd', $cmd, (New-Object Text.UTF8Encoding($false)))
Write-Output 'CMD_OUT_BEGIN'
& cmd.exe /d /s /c C:\tmp\argtest.cmd
Write-Output 'CMD_OUT_END'
