# 临时本地标准用户删除脚本（幂等；仅允许 P2PRmStd*，绝不触碰 LaoFei/root 等其他账号）
# 清理顺序：终止该用户进程 -> 删除该用户计划任务 -> 删除 Profile/用户 -> 兜底删目录 -> 校验残留。
param(
    [string]$UserName = 'P2PRmStd'
)
$ErrorActionPreference = 'Continue'
if ($UserName -notmatch '^P2PRmStd[A-Za-z0-9]*$') { throw "拒绝：仅允许删除 P2PRmStd* 临时用户（当前 $UserName）" }

# 1) 终止该用户启动的进程
try {
    Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | ForEach-Object {
        $owner = $null
        try { $owner = $_.GetOwner().User } catch { }
        if ($owner -eq $UserName) {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
} catch { }

# 2) 删除以该用户为运行主体的计划任务（只删 Principal 指向该用户的）
try {
    Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object {
        $u = $_.Principal.UserId
        $u -and ($u -eq $UserName -or $u -like "*\$UserName")
    } | ForEach-Object {
        Unregister-ScheduledTask -TaskName $_.TaskName -Confirm:$false -ErrorAction SilentlyContinue
    }
} catch { }

# 3) 删除用户 Profile（按用户名精确匹配，避免误删其他 Profile）
try {
    Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue | Where-Object {
        $_.LocalPath -and ($_.LocalPath -like "*\$UserName")
    } | ForEach-Object {
        Remove-CimInstance -InputObject $_ -ErrorAction SilentlyContinue
    }
} catch { }

# 4) 删除本地用户
if (Get-LocalUser -Name $UserName -ErrorAction SilentlyContinue) {
    Remove-LocalUser -Name $UserName -ErrorAction SilentlyContinue
    Write-Output "DELETED_USER $UserName"
} else {
    Write-Output "USER_ABSENT $UserName"
}

# 5) 兜底清理 Profile 目录（仅该用户名）
$profileDir = Join-Path $env:SystemDrive "Users\$UserName"
if (Test-Path $profileDir) {
    Remove-Item -Recurse -Force $profileDir -ErrorAction SilentlyContinue
}

# 6) 校验残留
$userLeft = @(Get-LocalUser -Name $UserName -ErrorAction SilentlyContinue).Count
$profLeft = @(Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue | Where-Object { $_.LocalPath -like "*\$UserName" }).Count
$dirLeft = Test-Path $profileDir
Write-Output "VERIFY userExists=$userLeft profileCount=$profLeft dirExists=$dirLeft"
if ($userLeft -ne 0 -or $profLeft -ne 0 -or $dirLeft) { exit 1 } else { exit 0 }
