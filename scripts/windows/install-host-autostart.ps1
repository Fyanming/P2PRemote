param(
    [string]$ExePath = "",
    [string]$ConfigPath = "",
    [string]$TaskName = "P2PRemote-HostAgent",
    [switch]$Remove,
    [switch]$NoStage
)

# 已废弃：旧版以 AtLogOn/Interactive/Limited 计划任务运行 Host 的方式不再支持。
# 开机自启现由 UAC 提权 Broker 注册 LocalSystem SCM 自动启动服务（P2PRemoteAutostart），
# Session 0 承载网络/鉴权/会话监控，控制台会话 SYSTEM 助手负责抓屏（DXGI→GDI）/输入/剪贴板/显示。
# 本脚本仅保留为迁移入口：安装走 `P2PRemote.App.exe --autostart-install`，-Remove 清理旧任务。

$ErrorActionPreference = "Stop"

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Output "Removed legacy scheduled task: $TaskName"
    Write-Output "如需同时停止并删除开机自启服务，请在设置页关闭「开机自动启动」或执行 P2PRemote.App.exe --autostart-uninstall（UAC 提权）。"
    exit 0
}

if ([string]::IsNullOrWhiteSpace($ExePath)) {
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

$ownerSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$sha = [System.Security.Cryptography.SHA256]::Create()
$hashBytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($ConfigPath.ToLowerInvariant()))
$instance = ([System.BitConverter]::ToString($hashBytes) -replace "-", "").Substring(0, 16).ToLowerInvariant()

$arguments = "--autostart-install --config `"$ConfigPath`" --owner-sid `"$ownerSid`" --instance `"$instance`""
if ($NoStage) {
    $arguments += " --no-stage"
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
try {
    if ($isAdmin) {
        $proc = Start-Process -FilePath $ExePath -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    } else {
        $proc = Start-Process -FilePath $ExePath -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -PassThru -Wait
    }
} catch {
    Write-Error "UAC 提权或启动 Broker 失败：$($_.Exception.Message)"
    exit 1
}
if ($null -eq $proc -or $proc.ExitCode -ne 0) {
    $code = if ($null -eq $proc) { "unknown" } else { $proc.ExitCode }
    Write-Error "安装 LocalSystem 开机自启服务失败（退出码 $code）。请查看 %ProgramData%\P2PRemote\logs\service.log 与 last-broker-error.txt。"
    exit 1
}
Write-Output "Installed LocalSystem autostart service P2PRemoteAutostart (config=$ConfigPath instance=$instance)。旧任务 $TaskName 已由 Broker 清理。"
