# maximize-strip-test.ps1 - 最大化状态下的任务栏可见性验证（截取屏幕底部条带）
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class MS2 {
  [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool r);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
}
'@
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
$proc = Get-Process ChaJian -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$h = $proc.MainWindowHandle

[MS2]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 200
[MS2]::MoveWindow($h, 200, 200, 1400, 900, $true) | Out-Null
Start-Sleep -Milliseconds 400

function Click-Max([int]$winL, [int]$winT, [int]$winR) {
  [MS2]::SetCursorPos($winR - 83, $winT + 35) | Out-Null
  Start-Sleep -Milliseconds 120
  [MS2]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [MS2]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 700
}

$r = New-Object 'MS2+RECT'
[MS2]::GetWindowRect($h, [ref]$r) | Out-Null
Click-Max $r.L $r.T $r.R
$r2 = New-Object 'MS2+RECT'
[MS2]::GetWindowRect($h, [ref]$r2) | Out-Null
Write-Output ("MAX RECT L={0} T={1} W={2} H={3}" -f $r2.L, $r2.T, ($r2.R-$r2.L), ($r2.B-$r2.T))

# 截取任务栏条带（工作区底 1400 到屏幕底 1440）
$b = New-Object System.Drawing.Bitmap(2560, 80)
$g = [System.Drawing.Graphics]::FromImage($b)
$g.CopyFromScreen(0, 1380, 0, 0, $b.Size)
$b.Save('%TEMP%\chajian-max-taskbar-strip.png')
Write-Output 'strip saved (maximized)'

# 还原
Click-Max $r2.L $r2.T $r2.R
$r3 = New-Object 'MS2+RECT'
[MS2]::GetWindowRect($h, [ref]$r3) | Out-Null
Write-Output ("RESTORE L={0} T={1} W={2} H={3}" -f $r3.L, $r3.T, ($r3.R-$r3.L), ($r3.B-$r3.T))
