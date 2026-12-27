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
    # Host 已合并进 P2PRemote.App（单一 exe 同时具备控制端与被控端），默认指向 App 构建产物。
    $ExePath = Join-Path $PSScriptRoot "..\..\src\P2PRemote.App\bin\Release\net10.0-windows\win-x64\P2PRemote.App.exe"
}
$ExePath = [System.IO.Path]::GetFullPath($ExePath)
if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "P2PRemote executable not found: $ExePath"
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
# `host` 子命令兼容旧 P2PRemote.Host 参数；App 也直接兼容 `--config/--minimized/--headless`。
$arguments = "host --config `"$ConfigPath`""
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
    -Description "P2PRemote unified client/host (interactive session tray, DXGI capture)" `
    -Force | Out-Null

Write-Output "Installed scheduled task: $TaskName (AtLogOn user=$User interactive, exe=$ExePath, config=$ConfigPath)"
