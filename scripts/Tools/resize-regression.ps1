# resize-regression.ps1 - R1-R8 八方向缩放回归（真实鼠标注入，窗口控制由桥完成）
# 每方向：记录缩放前矩形 → 真实鼠标按住该方向边缘/角拖动 → 记录缩放后矩形 → 判定
param([int]$EdgePx = 6)
Add-Type @'
using System; using System.Runtime.InteropServices;
public class RR {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
}
'@
$proc = Get-Process ChaJian -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$h = $proc.MainWindowHandle
[RR]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 300

function Get-Rect {
  $r = New-Object 'RR+RECT'
  [RR]::GetWindowRect($h, [ref]$r) | Out-Null
  return $r
}
function Inject-Drag([int]$sx, [int]$sy, [int]$ex, [int]$ey) {
  [RR]::SetCursorPos($sx, $sy) | Out-Null
  Start-Sleep -Milliseconds 80
  [RR]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)  # LEFTDOWN
  Start-Sleep -Milliseconds 60
  $steps = 10
  for ($i = 1; $i -le $steps; $i++) {
    $cx = $sx + [int](($ex - $sx) * $i / $steps)
    $cy = $sy + [int](($ey - $sy) * $i / $steps)
    [RR]::SetCursorPos($cx, $cy) | Out-Null
    Start-Sleep -Milliseconds 25
  }
  Start-Sleep -Milliseconds 60
  [RR]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)  # LEFTUP
  Start-Sleep -Milliseconds 150
}

# 复位窗口到 (200,200) 1600×1000（避免窗口已长到屏幕极限导致无法再扩）
Add-Type -TypeDefinition 'using System;using System.Runtime.InteropServices;public class RW { [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool r); }'
[RW]::MoveWindow($h, 200, 200, 1600, 1000, $true) | Out-Null
Start-Sleep -Milliseconds 400

# 八方向定义：名称 / 按点(窗口矩形坐标) / 期望位移方向
$tests = @(
  @{ name='R1_左缘';   px=-3; py=0.5; dx=-60;  dy=0 },
  @{ name='R2_右缘';   px=3;  py=0.5; dx=60;  dy=0 },
  @{ name='R3_上缘';   px=0.5; py=-3; dx=0;   dy=-60 },
  @{ name='R4_下缘';   px=0.5; py=3;  dx=0;   dy=60 },
  @{ name='R5_左上角'; px=-3; py=-3;  dx=-60; dy=-60 },
  @{ name='R6_右上角'; px=3;  py=-3;  dx=60;  dy=-60 },
  @{ name='R7_左下角'; px=-3; py=3;  dx=-60; dy=60 },
  @{ name='R8_右下角'; px=3;  py=3;   dx=60;  dy=60 }
)

$pass = 0; $fail = 0
foreach ($t in $tests) {
  $r = Get-Rect
  $w = $r.R - $r.L; $ht = $r.B - $r.T
  $pressX = $r.L + [int]($w / 2) + [int]($t.px * 0 - [Math]::Sign($t.px) * $EdgePx * -1 * [Math]::Sign($t.px)) 
  # 按 px/py 符号取边缘点：px=-3 → 左缘(L+EdgePx)，px=3 → 右缘(R-EdgePx)；0 → 中线
  $pressX = if ($t.px -lt 0) { $r.L + $EdgePx } elseif ($t.px -gt 0) { $r.R - $EdgePx } else { $r.L + [int]($w/2) }
  $pressY = if ($t.py -lt 0) { $r.T + $EdgePx } elseif ($t.py -gt 0) { $r.B - $EdgePx } else { $r.T + [int]($ht/2) }
  Inject-Drag $pressX $pressY ($pressX + $t.dx) ($pressY + $t.dy)
  $r2 = Get-Rect
  $w2 = $r2.R - $r2.L; $ht2 = $r2.B - $r2.T
  $ok = switch -Wildcard ($t.name) {
    'R1_左缘*'   { $w2 - $w -ge 30 -and $r2.L -lt $r.L }
    'R2_右缘*'   { $w2 - $w -ge 30 -and $r2.R -gt $r.R }
    'R3_上缘*'   { $ht2 - $ht -ge 30 -and $r2.T -lt $r.T }
    'R4_下缘*'   { $ht2 - $ht -ge 30 -and $r2.B -gt $r.B }
    'R5_左上角*' { $w2 - $w -ge 30 -and $ht2 - $ht -ge 30 -and $r2.L -le $r.L -and $r2.T -le $r.T }
    'R6_右上角*' { $w2 - $w -ge 30 -and $ht2 - $ht -ge 30 -and $r2.R -gt $r.R -and $r2.T -lt $r.T }
    'R7_左下角*' { $w2 - $w -ge 30 -and $ht2 - $ht -ge 30 -and $r2.L -le $r.L -and $r2.B -ge $r.B }
    'R8_右下角*' { $w2 - $w -ge 30 -and $ht2 - $ht -ge 30 -and $r2.R -gt $r.R -and $r2.B -gt $r.B }
  }
  if ($ok) { $pass++; Write-Output ("{0}: PASS（宽 {1}→{2}，高 {3}→{4}）" -f $t.name, $w, $w2, $ht, $ht2) }
  else     { $fail++; Write-Output ("{0}: FAIL（宽 {1}→{2}，高 {3}→{4}）" -f $t.name, $w, $w2, $ht, $ht2) }
  Start-Sleep -Milliseconds 200
}
Write-Output ("=== 八方向回归：PASS={0} FAIL={1} ===" -f $pass, $fail)
