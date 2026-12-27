# 临时本地标准用户创建脚本（验收后必须用 std-user-delete.ps1 删除）
# 约束：只允许 P2PRmStd* 用户名；仅加入 Users 组、确保不在 Administrators；不重启、不改系统显示设置。
param(
    [string]$UserName = 'P2PRmStd',
    [string]$Password = 'P2PStd2026x',
    [string]$OutFile = 'C:\tmp\p2prm-s9\std-user.json'
)
$ErrorActionPreference = 'Stop'
if ($UserName -notmatch '^P2PRmStd[A-Za-z0-9]*$') { throw "拒绝：用户名必须以 P2PRmStd 开头（当前 $UserName）" }
if ($Password -notmatch '^[A-Za-z0-9]{8,64}$') { throw '拒绝：临时标准用户密码请使用 8-64 位字母数字（便于键盘自动化，避免特殊字符）' }

$existing = Get-LocalUser -Name $UserName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Output "EXISTS $UserName"
} else {
    $secure = ConvertTo-SecureString $Password -AsPlainText -Force
    New-LocalUser -Name $UserName -Password $secure -AccountNeverExpires -PasswordNeverExpires `
        -Description 'P2PRemote temporary standard test user (delete after acceptance)' | Out-Null
    Write-Output "CREATED $UserName"
}
Add-LocalGroupMember -Group 'Users' -Member $UserName -ErrorAction SilentlyContinue
Remove-LocalGroupMember -Group 'Administrators' -Member $UserName -ErrorAction SilentlyContinue

$isAdmin = @(Get-LocalGroupMember -Group 'Administrators' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like "*\$UserName" -or $_.Name -eq $UserName }).Count -gt 0
$inUsers = @(Get-LocalGroupMember -Group 'Users' -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like "*\$UserName" -or $_.Name -eq $UserName }).Count -gt 0
$enabled = (Get-LocalUser -Name $UserName).Enabled
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile) | Out-Null
@{
    username = $UserName
    password = $Password
    enabled  = [bool]$enabled
    inUsers  = [bool]$inUsers
    isAdmin  = [bool]$isAdmin
    created  = (Get-Date).ToString('o')
} | ConvertTo-Json | Set-Content -Path $OutFile -Encoding UTF8

Write-Output "ENABLED=$enabled IN_USERS=$inUsers IS_ADMIN=$isAdmin OUTFILE=$OutFile"
if ($isAdmin) { throw '异常：临时用户不应属于 Administrators' }
