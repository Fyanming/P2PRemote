[Console]::OutputEncoding = [Text.Encoding]::UTF8
$b2 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('Write-Output ENCODED_OK'))
Write-Output "CASE space-separated -encoded <b64>"
& powershell.exe -NoLogo -NoProfile -NonInteractive -encoded $b2
Write-Output ("EXIT=" + $LASTEXITCODE)
Write-Output "CASE colon -encoded:<b64>"
& powershell.exe -NoLogo -NoProfile -NonInteractive "-encoded:$b2"
Write-Output ("EXIT=" + $LASTEXITCODE)
Write-Output "CASE equals -encoded=<b64>"
& powershell.exe -NoLogo -NoProfile -NonInteractive "-encoded=$b2"
Write-Output ("EXIT=" + $LASTEXITCODE)
