# drag-sweep-test.ps1 - 顶栏逐点拖拽扫描（真实鼠标，区分移动/缩放/死区）
# 每点：复位窗口(200,200,1400,900) → 按住该点拖 (+200,+120) → 记录矩形变化分类
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class SWEEP {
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
[SWEEP]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 300

function Get-Rect {
  $r = New-Object 'SWEEP+RECT'
  [SWEEP]::GetWindowRect($h, [ref]$r) | Out-Null
  return $r
}
function Drag-From([int]$px, [int]$py) {
  [SWEEP]::MoveWindow($h, 200, 200, 1400, 900, $true) | Out-Null
  Start-Sleep -Milliseconds 350
  $r0 = Get-Rect   # v2 修正：基准取自复位之后（此前取自上一点残留位置，delta 全部失真）
  $sx = 200 + $px; $sy = 200 + $py
  [SWEEP]::SetCursorPos($sx, $sy) | Out-Null
  Start-Sleep -Milliseconds 120
  [SWEEP]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 70
  for ($i = 1; $i -le 12; $i++) {
    [SWEEP]::SetCursorPos($sx + [int](200 * $i / 12), $sy + [int](120 * $i / 12)) | Out-Null
    Start-Sleep -Milliseconds 25
  }
  Start-Sleep -Milliseconds 80
  [SWEEP]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 700
  return $r0
}

$points = @(
  @{ name='P01_顶缘2px_中央';  x=700;  y=2 },
  @{ name='P02_顶缘6px_中央';  x=700;  y=6 },
  @{ name='P03_顶栏20px_中央'; x=700;  y=20 },
  @{ name='P04_顶栏40px_中央(搜索框中)'; x=700; y=40 },
  @{ name='P05_蝴蝶logo';      x=60;   y=27 },
  @{ name='P06_茶间字样';      x=120;  y=27 },
  @{ name='P07_项目切换按钮';  x=200;  y=27 },
  @{ name='P08_空隙1(项目名~搜索框)'; x=330; y=27 },
  @{ name='P09_搜索框左端';    x=420;  y=27 },
  @{ name='P10_搜索框右端';    x=820;  y=27 },
  @{ name='P11_空隙2(搜索框~数据管理)'; x=920; y=27 },
  @{ name='P12_数据管理链接';  x=1010; y=27 },
  @{ name='P13_空隙3(设置~winCtl)'; x=1180; y=27 },
  @{ name='P14_顶栏40px_左缘内侧10px'; x=210; y=40 },
  @{ name='P15_真空隙(按钮~搜索框)'; x=262; y=27 },
  @{ name='P16_真空隙(搜索框~数据管理)'; x=966; y=27 },
  @{ name='P17_顶栏底部内衬(搜索框下方)'; x=700; y=56 }
)

foreach ($p in $points) {
  $r0 = Drag-From $p.x $p.y
  $r1 = Get-Rect
  $dL = $r1.L - $r0.L; $dT = $r1.T - $r0.T
  $dW = ($r1.R - $r1.L) - ($r0.R - $r0.L); $dH = ($r1.B - $r1.T) - ($r0.B - $r0.T)
  if ([Math]::Abs($dL) -ge 100 -and [Math]::Abs($dT) -ge 60 -and $dW -eq 0 -and $dH -eq 0) {
    $cls = '移动OK'
  } elseif ($dW -ne 0 -or $dH -ne 0) {
    $cls = '缩放(误触)'
  } elseif ($dL -eq 0 -and $dT -eq 0) {
    $cls = '死区'
  } else {
    $cls = '异常'
  }
  Write-Output ("{0} ({1},{2}): {3}  dL={4} dT={5} dW={6} dH={7}" -f $p.name, $p.x, $p.y, $cls, $dL, $dT, $dW, $dH)
  Start-Sleep -Milliseconds 200
}
