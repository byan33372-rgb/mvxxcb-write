# drag-single-test.ps1 - 顶栏拖动测试（复位窗口 → 真实鼠标按住顶栏空隙拖动 → 前后矩形对比）
# 用法: drag-single-test.ps1 [-Dx 250] [-Dy 80]
param(
  [int]$Dx = 250,
  [int]$Dy = 80
)
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class DST {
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

[DST]::ShowWindow($h, 9) | Out-Null
Start-Sleep -Milliseconds 400
[DST]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 200
[DST]::MoveWindow($h, 200, 200, 1400, 900, $true) | Out-Null
Start-Sleep -Milliseconds 400

$r = New-Object 'DST+RECT'
[DST]::GetWindowRect($h, [ref]$r) | Out-Null
Write-Output ("BEFORE L={0} T={1}" -f $r.L, $r.T)

# 拖点：顶栏「未加载项目」与搜索框之间的空隙（避开搜索框/按钮/下拉）
$cx0 = $r.L + 380
$cy0 = $r.T + 25
[DST]::SetCursorPos($cx0, $cy0) | Out-Null
Start-Sleep -Milliseconds 120
[DST]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)  # LEFTDOWN
Start-Sleep -Milliseconds 80
$steps = 10
for ($i = 1; $i -le $steps; $i++) {
  $cx = $cx0 + [int]($Dx * $i / $steps)
  $cy = $cy0 + [int]($Dy * $i / $steps)
  [DST]::SetCursorPos($cx, $cy) | Out-Null
  Start-Sleep -Milliseconds 25
}
Start-Sleep -Milliseconds 80
[DST]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)  # LEFTUP
Start-Sleep -Milliseconds 250

$r2 = New-Object 'DST+RECT'
[DST]::GetWindowRect($h, [ref]$r2) | Out-Null
Write-Output ("AFTER  L={0} T={1}  (dL{2:+0;-0} dT{3:+0;-0})" -f $r2.L, $r2.T, ($r2.L - $r.L), ($r2.T - $r.T))
