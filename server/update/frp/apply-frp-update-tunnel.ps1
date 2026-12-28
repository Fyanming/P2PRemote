# 将更新服务（本机 127.0.0.1:10443）的 TCP 隧道追加到现有 frp 配置。
# 前提：用户已在 frp 服务商控制台创建 TCP 隧道（本地 127.0.0.1:10443 -> 远程 10443），
#       并把控制台生成的隧道名称通过 -ProxyName 传入。
# 默认只备份 + 追加配置，不重启 frpmgr；确认维护窗口后再加 -RestartService 执行重启。
# 回滚：恢复 C:\p2p-relay\backup\conf1.toml.<ts>.bak 并重启 frpmgr 服务。
param(
    [Parameter(Mandatory = $true)][string]$ProxyName,
    [string]$FrpConfig = 'C:\p2p-relay\conf1.toml',
    [string]$BackupDir = 'C:\p2p-relay\backup',
    [switch]$RestartService,
    [string]$FrpService = 'frpmgr_6e73acdbedc1054aaf63e94897ec04ac'
)
$ErrorActionPreference = 'Stop'
if ($ProxyName -notmatch '^[A-Za-z0-9_-]{1,64}$') { throw 'ProxyName 必须是 1..64 位字母/数字/_/-，使用控制台生成的隧道名' }
if (!(Test-Path $FrpConfig)) { throw "找不到 frp 配置: $FrpConfig" }
$content = Get-Content -Path $FrpConfig -Raw
if ($content -match 'remotePort\s*=\s*10443') {
    Write-Output 'conf1.toml 已包含 remotePort = 10443，跳过追加'
    exit 0
}
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
$bak = Join-Path $BackupDir ("conf1.toml." + $ts + ".bak")
Copy-Item $FrpConfig $bak -Force
$block = @"

[[proxies]]
type = "tcp"
name = "$ProxyName"
localIP = "127.0.0.1"
localPort = 10443
remotePort = 10443
transport.useEncryption = true
transport.useCompression = true
"@
Add-Content -Path $FrpConfig -Value $block -Encoding UTF8
Write-Output ("backup: " + $bak)
Write-Output ("appended [[proxies]] name=" + $ProxyName + " local=127.0.0.1:10443 remote=10443")
if ($RestartService) {
    Write-Output ("restarting service " + $FrpService + " (existing tunnels 10163/63187/22266 will briefly reconnect)")
    Restart-Service -Name $FrpService -Force
    Start-Sleep -Seconds 8
    Get-Service -Name $FrpService | ForEach-Object { $_.Name + ' ' + $_.Status }
} else {
    Write-Output '未重启 frpmgr。请在维护窗口确认后重启 frpmgr 服务，或在 FRP Manager 中重新加载配置。'
}
Write-Output '验证命令（任意外部主机）:'
Write-Output '  curl -k https://8.163.29.60:10443/api/update/health'
