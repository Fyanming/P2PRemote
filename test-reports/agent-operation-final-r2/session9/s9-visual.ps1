$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class WinCap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$log = New-Object System.Collections.ArrayList
function L($m) { [void]$log.Add($m); $log | Set-Content 'C:\tmp\p2prm-s9\visual-out.txt' -Encoding UTF8 }
function Cap([IntPtr]$h, [string]$name) {
  $r = New-Object WinCap+RECT
  [WinCap]::GetWindowRect($h, [ref]$r) | Out-Null
  $w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
  if ($w -le 0 -or $hh -le 0) { L "CAP_FAIL $name ${w}x${hh}"; return }
  $bmp = New-Object System.Drawing.Bitmap($w, $hh)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $hdc = $g.GetHdc()
  [WinCap]::PrintWindow($h, $hdc, 2) | Out-Null
  $g.ReleaseHdc($hdc); $g.Dispose()
  $bmp.Save("C:\tmp\p2prm-s9\shots\$name.png", [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  L "CAP_OK $name ${w}x${hh}"
}
function FindWin($pid_, [int]$skipHwnd = 0) {
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $pid_)
  $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
  foreach ($w in $wins) {
    $h = [IntPtr]$w.Current.NativeWindowHandle
    if ($h -ne [IntPtr]::Zero -and $h -ne [IntPtr]$skipHwnd -and $w.Current.Name) { return $w }
  }
  return $null
}
function InvokeBtn($root, [string]$contains) {
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
  $btns = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
  foreach ($b in $btns) { if ($b.Current.Name -like "*$contains*") { $p = $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern); $p.Invoke(); return $true } }
  return $false
}
New-Item -ItemType Directory -Force -Path 'C:\tmp\p2prm-s9\shots' | Out-Null

# ---- Host ----
$hp = Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if ($hp) {
  Cap $hp.MainWindowHandle 'host-main'
  $hw = FindWin $hp.Id
  if ($hw) {
    L ("HOST_WIN=" + $hw.Current.Name)
    $ok = InvokeBtn $hw 'Agent 操作'
    L "HOST_INVOKE_AGENT_SETTINGS=$ok"
    Start-Sleep -Seconds 2
    $w2 = FindWin $hp.Id $hp.MainWindowHandle
    if ($w2) {
      L ("HOST_WIN2=" + $w2.Current.Name)
      Cap ([IntPtr]$w2.Current.NativeWindowHandle) 'host-agent-settings'
      try { $w2.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch {}
    } else { L 'HOST_WIN2=none' }
  } else { L 'HOST_UIA_WIN=none' }
} else { L 'HOST_PROC=none' }

# ---- App ----
$cfgDir = Join-Path $env:LOCALAPPDATA 'P2PRemote'
$bakDir = 'C:\tmp\p2prm-s9\profile-backup'
if (Test-Path $cfgDir) { if (Test-Path $bakDir) { Remove-Item -Recurse -Force $bakDir }; Copy-Item -Recurse -Force $cfgDir $bakDir; L 'PROFILE_BACKED_UP' } else { L 'PROFILE_ABSENT' }
try {
  $app = Start-Process -FilePath 'C:\tmp\p2prm-s9\art\app\P2PRemote.App.exe' -PassThru
  Start-Sleep -Seconds 6
  $aw = FindWin $app.Id
  if ($aw) {
    L ("APP_WIN=" + $aw.Current.Name)
    Cap ([IntPtr]$aw.Current.NativeWindowHandle) 'app-login'
    $edits = $aw.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)))
    L ("APP_EDITS=" + $edits.Count)
    $i = 0
    foreach ($e in $edits) {
      if ($i -eq 0) { try { $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('s9_64bf6d34'); L 'SET_USER_OK' } catch { L ('SET_USER_ERR=' + $_.Exception.Message) } }
      if ($i -eq 1) { try { $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('s9test123456'); L 'SET_PASS_OK' } catch { L ('SET_PASS_ERR=' + $_.Exception.Message) } }
      $i++
    }
    Start-Sleep -Milliseconds 300
    $inv = InvokeBtn $aw '登录'
    L "APP_LOGIN_INVOKE=$inv"
    Start-Sleep -Seconds 10
    $aw2 = FindWin $app.Id
    if ($aw2) {
      L ("APP_WIN2=" + $aw2.Current.Name)
      Cap ([IntPtr]$aw2.Current.NativeWindowHandle) 'app-shell'
      if ((InvokeBtn $aw2 '设置')) {
        Start-Sleep -Seconds 2
        Cap ([IntPtr]$aw2.Current.NativeWindowHandle) 'app-settings'
        $tabs = $aw2.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)))
        foreach ($t in $tabs) {
          if ($t.Current.Name -eq 'Agent 接入') {
            try { $t.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); L 'TAB_AGENT_SELECTED'; Start-Sleep -Seconds 2; Cap ([IntPtr]$aw2.Current.NativeWindowHandle) 'app-agent-settings' } catch { L ('TAB_ERR=' + $_.Exception.Message) }
          }
        }
      } else { L 'SETTINGS_BTN_NOT_FOUND' }
      if ((InvokeBtn $aw2 'Agent 会话')) { Start-Sleep -Seconds 2; Cap ([IntPtr]$aw2.Current.NativeWindowHandle) 'app-agent-sessions' } else { L 'SESSIONS_BTN_NOT_FOUND' }
      if ((InvokeBtn $aw2 '审计记录')) { Start-Sleep -Seconds 2; Cap ([IntPtr]$aw2.Current.NativeWindowHandle) 'app-agent-audit' } else { L 'AUDIT_BTN_NOT_FOUND' }
    } else { L 'APP_WIN2=none' }
  } else { L 'APP_WIN=none' }
  Get-Process P2PRemote.App -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
} catch { L ('APP_ERR=' + $_.Exception.ToString()) } finally {
  Get-Process P2PRemote.App -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 500
  if (Test-Path $cfgDir) { Remove-Item -Recurse -Force $cfgDir -ErrorAction SilentlyContinue }
  if (Test-Path $bakDir) { Copy-Item -Recurse -Force $bakDir $cfgDir; Remove-Item -Recurse -Force $bakDir -ErrorAction SilentlyContinue; L 'PROFILE_RESTORED' }
}
L 'VISUAL_DONE'
