# real-click.ps1 - REAL mouse interaction for foreground testing (user-authorized).
# Moves the real cursor, then injects buttons/wheel at window-relative coordinates
# (window = largest visible top-level window of the process).
#
# Params:
#   -X/-Y      window-relative target (required unless -MoveOnly with -AbsX/-AbsY)
#   -AbsX/-AbsY  absolute screen coordinates (overrides -X/-Y)
#   -Right     right button instead of left
#   -MoveOnly  just position the cursor (for hover screenshots)
#   -DragX/-DragY  after pressing at X,Y, move to X+DragX,Y+DragY in steps, then release
#   -Steps     drag step count (default 12)
#   -Double    double click
param(
    [int]$X = -1,
    [int]$Y = -1,
    [int]$AbsX = -1,
    [int]$AbsY = -1,
    [switch]$Right,
    [switch]$MoveOnly,
    [int]$DragX = 0,
    [int]$DragY = 0,
    [int]$Steps = 0,
    [switch]$Double
)
Add-Type @'
using System; using System.Runtime.InteropServices;
public class DPI0 { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }
'@
[DPI0]::SetProcessDPIAware() | Out-Null
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public class RC {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    public struct RECT { public int Left, Top, Right, Bottom; }
    public static IntPtr Find(string proc, string skipTitle) {
        IntPtr best = IntPtr.Zero; long bestArea = 0;
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) return true;
            uint q; GetWindowThreadProcessId(h, out q);
            if (q != Pid) return true;
            RECT r;
            if (GetWindowRect(h, out r)) {
                var sb = new StringBuilder(256); GetWindowTextT(h, sb, 256);
                if (sb.ToString() == skipTitle) return true; // skip main shell window if asked
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; best = h; }
            }
            return true;
        }, IntPtr.Zero);
        return best;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")] public static extern int GetWindowTextT(IntPtr h, StringBuilder s, int n);
    public static uint Pid;
}
'@

$MOUSEEVENTF_MOVE = 0x0001
$MOUSEEVENTF_LEFTDOWN = 0x0002
$MOUSEEVENTF_LEFTUP = 0x0004
$MOUSEEVENTF_RIGHTDOWN = 0x0008
$MOUSEEVENTF_RIGHTUP = 0x0010
$MOUSEEVENTF_ABSOLUTE = 0x8000

$proc = Get-Process ChaJian -ErrorAction Stop | Select-Object -First 1
[RC]::Pid = [uint32]$proc.Id
$h = [RC]::Find('ChaJian', '')
if ($h -eq [IntPtr]::Zero) { throw 'no window' }
$r = New-Object RC+RECT
[RC]::GetWindowRect($h, [ref]$r) | Out-Null
if ($AbsX -ge 0 -and $AbsY -ge 0) {
    $ax = $AbsX
    $ay = $AbsY
} else {
    $ax = $r.Left + $X
    $ay = $r.Top + $Y
}

if ($MoveOnly) {
    [RC]::SetCursorPos($ax, $ay) | Out-Null
    Write-Host ("hover at screen($ax,$ay) win(" + $r.Left + "," + $r.Top + ") size " + ($r.Right-$r.Left) + "x" + ($r.Bottom-$r.Top))
    exit 0
}

[RC]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 250
[RC]::SetCursorPos($ax, $ay) | Out-Null
Start-Sleep -Milliseconds 120

if ($DragX -ne 0 -or $DragY -ne 0) {
    [RC]::mouse_event($MOUSEEVENTF_LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 120
    $steps = if ($Steps -gt 0) { $Steps } else { 12 }
    for ($i = 1; $i -le $steps; $i++) {
        $dx = $ax + [int][Math]::Round($DragX * $i / $steps)
        $dy = $ay + [int][Math]::Round($DragY * $i / $steps)
        [RC]::SetCursorPos($dx, $dy) | Out-Null
        Start-Sleep -Milliseconds 25
    }
    Start-Sleep -Milliseconds 120
    [RC]::mouse_event($MOUSEEVENTF_LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
    Write-Host ("drag (" + $ax + "," + $ay + ") -> (" + ($ax + $DragX) + "," + ($ay + $DragY) + ")")
    exit 0
}

if ($Right) {
    [RC]::mouse_event($MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 70
    [RC]::mouse_event($MOUSEEVENTF_RIGHTUP, 0, 0, 0, [UIntPtr]::Zero)
    Write-Host ("right-click window(" + $X + "," + $Y + ") -> screen($ax,$ay)")
} else {
    if ($Double) {
        [RC]::mouse_event($MOUSEEVENTF_LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 40
        [RC]::mouse_event($MOUSEEVENTF_LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 90
        [RC]::mouse_event($MOUSEEVENTF_LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 40
        [RC]::mouse_event($MOUSEEVENTF_LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
        Write-Host ("double-click window(" + $X + "," + $Y + ") -> screen($ax,$ay)")
    } else {
        [RC]::mouse_event($MOUSEEVENTF_LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 70
        [RC]::mouse_event($MOUSEEVENTF_LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
        Write-Host ("click window(" + $X + "," + $Y + ") -> screen($ax,$ay)")
    }
}
