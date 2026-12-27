# Session 9 截图/UIA/键盘自动化公共库（在交互会话内以 LaoFei 运行；尽量不抢前台）
# 用法：. C:\tmp\p2prm-s9\prep\s9-uia-lib.ps1
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public class S9Win {
  public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static List<string> ListWindows(uint pid) {
    var res = new List<string>();
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && IsWindowVisible(h)) {
        var sb = new StringBuilder(512); GetWindowText(h, sb, 512);
        res.Add(h.ToInt64() + "|" + sb.ToString());
      }
      return true;
    }, IntPtr.Zero);
    return res;
  }
}
"@

function Get-S9Windows {
    param([int]$ProcessId)
    $out = @()
    foreach ($line in [S9Win]::ListWindows([uint32]$ProcessId)) {
        $idx = $line.IndexOf('|')
        $out += [pscustomobject]@{ Hwnd = [IntPtr][int64]$line.Substring(0, $idx); Title = $line.Substring($idx + 1) }
    }
    return $out
}

function Save-S9WindowShot {
    param([IntPtr]$Hwnd, [string]$Path)
    $r = New-Object S9Win+RECT
    [S9Win]::GetWindowRect($Hwnd, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
    if ($w -le 0 -or $h -le 0) { return $false }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [S9Win]::PrintWindow($Hwnd, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc); $g.Dispose()
    New-Item -ItemType Directory -Force -Path (Split-Path $Path) | Out-Null
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return $true
}

function Get-S9Uia {
    param([IntPtr]$Hwnd)
    return [System.Windows.Automation.AutomationElement]::FromHandle($Hwnd)
}

function Find-S9Button {
    param($Root, [string]$Contains)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
    $btns = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    foreach ($b in $btns) {
        if ($b.Current.Name -like "*$Contains*") { return $b }
    }
    return $null
}

function Invoke-S9Button {
    param($Root, [string]$Contains)
    $b = Find-S9Button $Root $Contains
    if ($null -eq $b) { return $false }
    try {
        $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        return $true
    } catch { return $false }
}

function Select-S9Tab {
    param($Root, [string]$Name)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)
    $tabs = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    foreach ($t in $tabs) {
        if ($t.Current.Name -eq $Name) {
            try { $t.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); return $true } catch { return $false }
        }
    }
    return $false
}

function Get-S9Edits {
    param($Root)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function ConvertTo-S9SendKeys {
    param([string]$Text)
    # SendKeys 特殊字符转义（推荐密码/账号仅用字母数字；此处仍做转义兜底）
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $Text.ToCharArray()) {
        if ('+^%~(){}[]'.Contains([string]$ch)) { [void]$sb.Append('{' + $ch + '}') } else { [void]$sb.Append($ch) }
    }
    return $sb.ToString()
}

function Send-S9Keys {
    param([string]$Text, [switch]$Enter)
    $payload = (ConvertTo-S9SendKeys $Text) + $(if ($Enter) { '{ENTER}' } else { '' })
    [System.Windows.Forms.SendKeys]::SendWait($payload)
}

function Activate-S9Window {
    param([IntPtr]$Hwnd)
    # 仅在键盘输入前短暂置前，输入完不主动抢焦点；用于替代 UIA PasswordBox SetValue（WPF 绑定不生效）
    [S9Win]::ShowWindow($Hwnd, 9) | Out-Null
    [S9Win]::SetForegroundWindow($Hwnd) | Out-Null
    Start-Sleep -Milliseconds 200
}
