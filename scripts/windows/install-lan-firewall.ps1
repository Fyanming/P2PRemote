<#
.SYNOPSIS
  为 P2PRemote LAN 直连添加/删除 UDP 47820 入站防火墙规则（需管理员）。
.DESCRIPTION
  -Profile Current（默认）：按当前活动网络位置自动选择 Private / Public / Domain 规则；
    Public 规则仅允许本地子网（LocalSubnet）；Private 放行；Domain 仅允许本地子网。
  -ProgramPath <exe>：同时添加程序规则（P2PRemote App LAN Direct ...），限制 UDP 47820 + 指定程序。
  -Remove：删除全部 P2PRemote LAN Direct / P2PRemote App LAN Direct 规则。
  规则命名与客户端「一键启用 LAN 直连」（LanFirewallService）一致。
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File install-lan-firewall.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File install-lan-firewall.ps1 -Profile Public
  powershell -NoProfile -ExecutionPolicy Bypass -File install-lan-firewall.ps1 -ProgramPath "C:\Program Files\P2PRemote\P2PRemote.App.exe"
  powershell -NoProfile -ExecutionPolicy Bypass -File install-lan-firewall.ps1 -Remove
#>
[CmdletBinding()]
param(
    [ValidateSet("Current", "Private", "Public", "All")]
    [string]$Profile = "Current",
    [string]$ProgramPath = "",
    [switch]$Remove
)

$ErrorActionPreference = "Stop"

function Test-IsAdmin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-ProfileCategories {
    if ($Profile -eq "Private") { return @("Private") }
    if ($Profile -eq "Public") { return @("Public") }
    if ($Profile -eq "All") { return @("Private", "Public", "Domain") }
    $cats = @()
    try {
        $cats = @(Get-NetConnectionProfile -ErrorAction Stop | ForEach-Object { $_.NetworkCategory.ToString() } | Sort-Object -Unique)
    } catch {
        throw "无法读取当前网络位置（Get-NetConnectionProfile 失败）：$($_.Exception.Message)"
    }
    $mapped = @()
    foreach ($c in $cats) {
        switch ($c) {
            "Private" { $mapped += "Private" }
            "Public" { $mapped += "Public" }
            "DomainAuthenticated" { $mapped += "Domain" }
        }
    }
    if ($mapped.Count -eq 0) {
        throw "未检测到活动网络位置（Private/Public/Domain），请使用 -Profile Private 或 -Profile Public 显式指定"
    }
    return @($mapped | Sort-Object -Unique)
}

if (-not (Test-IsAdmin)) {
    Write-Error "需要管理员权限：请以管理员身份运行 PowerShell 后重试（UAC）。"
    exit 1
}

if ($Remove) {
    $removed = @()
    $rules = @(Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like 'P2PRemote LAN Direct*' -or $_.DisplayName -like 'P2PRemote App LAN Direct*' })
    foreach ($r in $rules) {
        try {
            $name = $r.DisplayName
            Remove-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue
            $removed += $name
        } catch { }
    }
    Write-Output ("REMOVED=" + (($removed | Sort-Object -Unique) -join ";"))
    exit 0
}

$program = ""
if (-not [string]::IsNullOrWhiteSpace($ProgramPath)) {
    $program = [System.IO.Path]::GetFullPath($ProgramPath)
    if (-not (Test-Path -LiteralPath $program)) {
        Write-Error "程序路径不存在: $program"
        exit 1
    }
}

$categories = Get-ProfileCategories
$created = @()

function New-LanFirewallRule {
    param(
        [string]$Name,
        [string]$ProfileName,
        [string]$RemoteAddress,
        [string]$ProgramFile,
        [string]$Description
    )
    Remove-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue
    $params = @{
        DisplayName = $Name
        Description = $Description
        Direction = "Inbound"
        Action = "Allow"
        Protocol = "UDP"
        LocalPort = 47820
        Profile = $ProfileName
        Enabled = "True"
    }
    if (-not [string]::IsNullOrWhiteSpace($RemoteAddress)) { $params.RemoteAddress = $RemoteAddress }
    if (-not [string]::IsNullOrWhiteSpace($ProgramFile)) { $params.Program = $ProgramFile }
    New-NetFirewallRule @params | Out-Null
}

foreach ($cat in $categories) {
    switch ($cat) {
        "Public" {
            $name = "P2PRemote LAN Direct (UDP 47820, Public, LocalSubnet)"
            New-LanFirewallRule -Name $name -ProfileName "Public" -RemoteAddress "LocalSubnet" -ProgramFile "" -Description "P2PRemote LAN Direct (UDP 47820, Public profile, LocalSubnet only)"
            $created += $name
            if ($program -ne "") {
                $pname = "P2PRemote App LAN Direct (UDP 47820, Public, LocalSubnet)"
                New-LanFirewallRule -Name $pname -ProfileName "Public" -RemoteAddress "LocalSubnet" -ProgramFile $program -Description "P2PRemote App LAN Direct (UDP 47820, Public profile, LocalSubnet only, program rule)"
                $created += $pname
            }
        }
        "Private" {
            $name = "P2PRemote LAN Direct (UDP 47820, Private)"
            New-LanFirewallRule -Name $name -ProfileName "Private" -RemoteAddress "" -ProgramFile "" -Description "P2PRemote LAN Direct (UDP 47820, Private profile)"
            $created += $name
            if ($program -ne "") {
                $pname = "P2PRemote App LAN Direct (UDP 47820, Private)"
                New-LanFirewallRule -Name $pname -ProfileName "Private" -RemoteAddress "" -ProgramFile $program -Description "P2PRemote App LAN Direct (UDP 47820, Private profile, program rule)"
                $created += $pname
            }
        }
        "Domain" {
            $name = "P2PRemote LAN Direct (UDP 47820, Domain)"
            New-LanFirewallRule -Name $name -ProfileName "Domain" -RemoteAddress "LocalSubnet" -ProgramFile "" -Description "P2PRemote LAN Direct (UDP 47820, Domain profile, LocalSubnet only)"
            $created += $name
            if ($program -ne "") {
                $pname = "P2PRemote App LAN Direct (UDP 47820, Domain)"
                New-LanFirewallRule -Name $pname -ProfileName "Domain" -RemoteAddress "LocalSubnet" -ProgramFile $program -Description "P2PRemote App LAN Direct (UDP 47820, Domain profile, program rule)"
                $created += $pname
            }
        }
    }
}

Write-Output ("PROFILES=" + ($categories -join ";"))
Write-Output ("INSTALLED=" + ($created -join ";"))
exit 0
