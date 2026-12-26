param(
    [string]$ExePath = "",
    [string]$ConfigPath = "",
    [string]$TaskName = "P2PRemote-HostAgent",
    [string]$User = "",
    [switch]$Headless,
    [switch]$Remove
)

$ErrorActionPreference = "Stop"

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Output "Removed scheduled task: $TaskName"
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $PSScriptRoot "..\..\src\P2PRemote.Host\bin\Release\net10.0-windows\win-x64\P2PRemote.Host.exe"
}
$ExePath = [System.IO.Path]::GetFullPath($ExePath)
if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Host executable not found: $ExePath"
}

if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $env:LOCALAPPDATA "P2PRemote\host.json"
}
$ConfigPath = [System.IO.Path]::GetFullPath($ConfigPath)

if ([string]::IsNullOrWhiteSpace($User)) {
    $User = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
}

# 以当前用户登录时在交互会话（Session 1+）启动，DXGI Desktop Duplication 需要交互桌面；
# 因此采用“登录自启 + 托盘常驻”而非 Session 0 Windows 服务（Session 0 无 DXGI 输出）。
$arguments = "--config `"$ConfigPath`""
if ($Headless) {
    $arguments += " --headless --log-file `"$([System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($ConfigPath), 'host.log'))`""
} else {
    $arguments += " --minimized"
}

$action = New-ScheduledTaskAction -Execute $ExePath -Argument $arguments -WorkingDirectory (Split-Path -Parent $ExePath)
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $User
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -ExecutionTimeLimit ([TimeSpan]::Zero)

Register-ScheduledTask `
    -TaskName $TaskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Description "P2PRemote Host Agent (interactive session tray/agent, DXGI capture)" `
    -Force | Out-Null

Write-Output "Installed scheduled task: $TaskName (AtLogOn user=$User interactive, exe=$ExePath, config=$ConfigPath)"
