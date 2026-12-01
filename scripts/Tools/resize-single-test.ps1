# resize-single-test.ps1 - 单方向缩放测试（复位窗口 → 边缘拖拽 → 前后矩形对比）
# 用法: resize-single-test.ps1 -Edge right|left|top|bottom|tl|tr|bl|br [-Delta 100]
param(
  [Parameter(Mandatory)][string]$Edge,
  [int]$Delta = 100
)
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class RST {
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool r);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
}
'@
$proc = Get-Process ChaJian -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$h = $proc.MainWindowHandle

[RST]::ShowWindow($h, 9) | Out-Null
Start-Sleep -Milliseconds 400
[RST]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 200
[RST]::MoveWindow($h, 200, 200, 1400, 900, $true) | Out-Null
Start-Sleep -Milliseconds 400

$r = New-Object 'RST+RECT'
[RST]::GetWindowRect($h, [ref]$r) | Out-Null
$w0 = $r.R - $r.L; $ht0 = $r.B - $r.T
Write-Output ("BEFORE L={0} T={1} W={2} H={3}" -f $r.L, $r.T, $w0, $ht0)

$cx0 = 0; $cy0 = 0
switch ($Edge) {
  'right'  { $cx0 = $r.R - 4; $cy0 = $r.T + [int]($ht0 / 2) }
  'left'   { $cx0 = $r.L + 4; $cy0 = $r.T + [int]($ht0 / 2) }
  'top'    { $cx0 = $r.L + [int]($w0 / 2); $cy0 = $r.T + 4 }
  'bottom' { $cx0 = $r.L + [int]($w0 / 2); $cy0 = $r.B - 4 }
  'tl'     { $cx0 = $r.L + 4; $cy0 = $r.T + 4 }
  'tr'     { $cx0 = $r.R - 4; $cy0 = $r.T + 4 }
  'bl'     { $cx0 = $r.L + 4; $cy0 = $r.B - 4 }
  'br'     { $cx0 = $r.R - 4; $cy0 = $r.B - 4 }
}

[RST]::SetCursorPos($cx0, $cy0) | Out-Null
Start-Sleep -Milliseconds 80
[RST]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 60
$steps = 10
for ($i = 1; $i -le $steps; $i++) {
  $cx = $cx0 + [int]($Delta * $i / $steps)
  $cy = $cy0 + [int]($Delta * $i / $steps / 2)
  [RST]::SetCursorPos($cx, $cy) | Out-Null
  Start-Sleep -Milliseconds 25
}
Start-Sleep -Milliseconds 60
[RST]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 200

$r2 = New-Object 'RST+RECT'
[RST]::GetWindowRect($h, [ref]$r2) | Out-Null
$w1 = $r2.R - $r2.L; $ht1 = $r2.B - $r2.T
Write-Output ("AFTER  L={0} T={1} W={2} H={3}  (W{4:+0;-0} H{5:+0;-0})" -f $r2.L, $r2.T, $w1, $ht1, ($w1 - $w0), ($ht1 - $ht0))
