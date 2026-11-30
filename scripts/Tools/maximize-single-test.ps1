# maximize-single-test.ps1 - 最大化/还原测试（真实点击 TopBar □ 按钮 → 前后矩形对比）
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class MST {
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

[MST]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 200
[MST]::MoveWindow($h, 200, 200, 1400, 900, $true) | Out-Null
Start-Sleep -Milliseconds 400

$r = New-Object 'MST+RECT'
[MST]::GetWindowRect($h, [ref]$r) | Out-Null
Write-Output ("BEFORE L={0} T={1} W={2} H={3}" -f $r.L, $r.T, ($r.R-$r.L), ($r.B-$r.T))

function Click-Max([int]$winL, [int]$winT, [int]$winR) {
  $bx = $winR - 83   # □ 按钮（右锚定：距右缘约 83 物理像素）
  $by = $winT + 35
  [MST]::SetCursorPos($bx, $by) | Out-Null
  Start-Sleep -Milliseconds 120
  [MST]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [MST]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 700
}

# 最大化
Click-Max $r.L $r.T $r.R
$r2 = New-Object 'MST+RECT'
[MST]::GetWindowRect($h, [ref]$r2) | Out-Null
Write-Output ("MAX    L={0} T={1} W={2} H={3}" -f $r2.L, $r2.T, ($r2.R-$r2.L), ($r2.B-$r2.T))

Add-Type -AssemblyName System.Windows.Forms,System.Drawing
$b = New-Object System.Drawing.Bitmap(2800,1600)
$g = [System.Drawing.Graphics]::FromImage($b)
$g.CopyFromScreen(0,0,0,0,$b.Size)
$b.Save('%TEMP%\chajian-v1011-max.png')

# 还原（按钮随新宽度右锚定）
Click-Max $r2.L $r2.T $r2.R
$r3 = New-Object 'MST+RECT'
[MST]::GetWindowRect($h, [ref]$r3) | Out-Null
Write-Output ("RESTORE L={0} T={1} W={2} H={3}" -f $r3.L, $r3.T, ($r3.R-$r3.L), ($r3.B-$r3.T))
