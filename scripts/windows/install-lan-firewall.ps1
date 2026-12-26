param(
    [switch]$Remove
)

$ErrorActionPreference = "Stop"
$ruleName = "P2PRemote LAN Direct (UDP 47820, Private)"

if ($Remove) {
    Remove-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
    Write-Output "Removed firewall rule: $ruleName"
    exit 0
}

# 仅专用网络（Private）放行入站 UDP 47820；不添加 Public/Domain 规则。
Remove-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue
New-NetFirewallRule `
    -DisplayName $ruleName `
    -Description "P2PRemote LAN Direct discovery/ARQ (UDP 47820, private profile only)" `
    -Direction Inbound `
    -Action Allow `
    -Protocol UDP `
    -LocalPort 47820 `
    -Profile Private `
    -Enabled True | Out-Null

Write-Output "Installed firewall rule: $ruleName (Profile=Private, Protocol=UDP, LocalPort=47820)"
