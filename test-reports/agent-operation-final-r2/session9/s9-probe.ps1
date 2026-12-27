$ErrorActionPreference='Continue'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$out = @()
$out += "SESSION=" + [System.Diagnostics.Process]::GetCurrentProcess().SessionId
$out += "USER=" + [Environment]::UserName
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
try {
$sc = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$out += "SCREEN=$($sc.Width)x$($sc.Height)"
Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | ForEach-Object {
  $out += "HOSTPID=$($_.Id) Session=$($_.SessionId) Title=$($_.MainWindowTitle) Handle=$($_.MainWindowHandle)"
}
$out += "--- files ---"
Get-ChildItem 'C:\tmp\p2prm-s9' | ForEach-Object { $out += "$($_.Name) $($_.Length)" }
$out += "--- host-ui.log ---"
if (Test-Path 'C:\tmp\p2prm-s9\host-ui.log') { $out += (Get-Content 'C:\tmp\p2prm-s9\host-ui.log' -Raw -Encoding UTF8) }
$out += "--- host.json ---"
$out += (Get-Content 'C:\tmp\p2prm-s9\host.json' -Raw -Encoding UTF8)

# PrintWindow capture of Host main window
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class WinCap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$hp = Get-Process P2PRemote.Host -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if ($hp) {
  $r = New-Object WinCap+RECT
  [WinCap]::GetWindowRect($hp.MainWindowHandle, [ref]$r) | Out-Null
  $w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
  if ($w -gt 0 -and $h -gt 0) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [WinCap]::PrintWindow($hp.MainWindowHandle, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc); $g.Dispose()
    $bmp.Save('C:\tmp\p2prm-s9\host-window.png', [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $out += "CAPTURED_HOST=$w x $h"
  }
}
} catch { $out += ('ERR=' + $_.Exception.ToString()) }
$out | Set-Content 'C:\tmp\p2prm-s9\probe-out.txt' -Encoding UTF8
