# App 登录自动化（键盘输入，替代 UIA PasswordBox ValuePattern —— 后者不更新 WPF 绑定密码）
# 在 Session 9 以 LaoFei 运行：. C:\tmp\p2prm-s9\prep\s9-uia-lib.ps1; & .\app-login-keyboard.ps1 ...
# 说明：账号/密码仅使用字母数字（避免 SendKeys 特殊字符）；仅在输入瞬间短暂置前窗口。
param(
    [Parameter(Mandatory = $true)][string]$User,
    [Parameter(Mandatory = $true)][string]$Pass,
    [string]$AppPath = 'C:\tmp\p2prm-s9\art\app\P2PRemote.App.exe',
    [string]$ShotsDir = 'C:\tmp\p2prm-s9\shots',
    [string]$OutFile = 'C:\tmp\p2prm-s9\login-out.txt',
    [switch]$KeepOpen
)
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$lib = Join-Path $PSScriptRoot 's9-uia-lib.ps1'
if (Test-Path $lib) { . $lib } else { . 'C:\tmp\p2prm-s9\prep\s9-uia-lib.ps1' }
$log = New-Object System.Collections.ArrayList
function L($m) { [void]$log.Add($m); $log | Set-Content $OutFile -Encoding UTF8 }

if ($User -notmatch '^[A-Za-z0-9_\-]+$') { L 'ERR_USER_CHARS'; exit 2 }
if ($Pass -notmatch '^[A-Za-z0-9]{6,64}$') { L 'ERR_PASS_CHARS'; exit 2 }

try {
    $app = Get-Process P2PRemote.App -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $app) {
        $app = Start-Process -FilePath $AppPath -PassThru
        L "APP_STARTED pid=$($app.Id)"
        Start-Sleep -Seconds 6
    } else {
        L "APP_ALREADY_RUNNING pid=$($app.Id)"
    }
    $app.Refresh()
    $wins = @(Get-S9Windows -ProcessId $app.Id)
    $login = $wins | Where-Object { $_.Title -like '*登录*' } | Select-Object -First 1
    if (-not $login) {
        # 若已是 Shell（上次已登录）直接截图返回
        $shell = $wins | Where-Object { $_.Title -eq 'P2PRemote' -or $_.Title -like 'P2PRemote*' } | Select-Object -First 1
        if ($shell) { L "ALREADY_SHELL title=$($shell.Title)"; Save-S9WindowShot -Hwnd $shell.Hwnd -Path (Join-Path $ShotsDir 'app-shell.png') | Out-Null; L 'SHOT=app-shell.png'; L 'LOGIN_SKIPPED'; exit 0 }
        L ("ERR_NO_LOGIN_WINDOW wins=" + (($wins | ForEach-Object { $_.Title }) -join ' / '))
        exit 3
    }
    Save-S9WindowShot -Hwnd $login.Hwnd -Path (Join-Path $ShotsDir 'app-login.png') | Out-Null
    L "LOGIN_WINDOW=$($login.Title) SHOT=app-login.png"

    $root = Get-S9Uia -Hwnd $login.Hwnd
    $edits = @(Get-S9Edits -Root $root)
    L "EDITS=$($edits.Count)"
    if ($edits.Count -lt 2) { L 'ERR_EDIT_COUNT'; exit 4 }
    $userEdit = $edits[0]
    $passEdit = $null
    foreach ($e in $edits) { if ($e.Current.IsPassword) { $passEdit = $e; break } }
    if (-not $passEdit) { $passEdit = $edits[1] }

    Activate-S9Window -Hwnd $login.Hwnd
    try { $userEdit.SetFocus() } catch { }
    Start-Sleep -Milliseconds 200
    # 先清空（账号框可能残留上次输入）
    [System.Windows.Forms.SendKeys]::SendWait('^a{BACKSPACE}')
    Send-S9Keys -Text $User
    L 'USER_TYPED'
    Start-Sleep -Milliseconds 200
    try { $passEdit.SetFocus() } catch { }
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('^a{BACKSPACE}')
    Send-S9Keys -Text $Pass
    L 'PASS_TYPED'
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    L 'ENTER_SENT'

    $deadline = (Get-Date).AddSeconds(25)
    $shell = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $wins = @(Get-S9Windows -ProcessId $app.Id)
        $shell = $wins | Where-Object { $_.Title -eq 'P2PRemote' } | Select-Object -First 1
        if ($shell) { break }
    }
    if ($shell) {
        Start-Sleep -Milliseconds 800
        Save-S9WindowShot -Hwnd $shell.Hwnd -Path (Join-Path $ShotsDir 'app-shell.png') | Out-Null
        L "LOGIN_OK shellTitle=$($shell.Title) SHOT=app-shell.png"
        L 'LOGIN_RESULT=PASS'
        if (-not $KeepOpen) { Get-Process P2PRemote.App -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue }
        exit 0
    } else {
        $wins = @(Get-S9Windows -ProcessId $app.Id)
        Save-S9WindowShot -Hwnd $login.Hwnd -Path (Join-Path $ShotsDir 'app-login-after.png') | Out-Null
        L ("LOGIN_RESULT=FAIL wins=" + (($wins | ForEach-Object { $_.Title }) -join ' / '))
        exit 5
    }
} catch {
    L ('ERR=' + $_.Exception.ToString())
    exit 9
}
