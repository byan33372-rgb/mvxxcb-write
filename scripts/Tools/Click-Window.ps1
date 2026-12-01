# Click-Window.ps1 - click at window-relative coordinates of a process main window.
# Params: -ProcessName name, -X/-Y pixels relative to the window rect (same coords as Capture-Window.png).
# No file writes; single left click injected into the foreground window.
param(
    [string]$ProcessName = "MojingNovelStudio",
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y
)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32Click {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint procId);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    // v0.6.4 自动化修复：非 DPI 感知进程在多显示器/124% 缩放下会把 SetCursorPos 坐标虚拟化，
    // 导致第二屏点击错位（实测光标落到他处）。调用前声明 PerMonitorV2，坐标恢复物理像素口径。
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    public struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>按进程 Id 定位主窗口（取可见顶层窗口中面积最大者）。</summary>
    public static IntPtr FindLargestByProcess(uint procId) {
        IntPtr found = IntPtr.Zero;
        long bestArea = 0;
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) { return true; }
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid != procId) { return true; }
            RECT r;
            if (GetWindowRect(h, out r)) {
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; found = h; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
# -4 = DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2（失败则沿用系统默认，不阻断点击）
[Win32Click]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$proc = Get-Process $ProcessName -ErrorAction Stop | Select-Object -First 1
if (-not $proc) { throw "no window for process $ProcessName" }
$h = [Win32Click]::FindLargestByProcess([uint32]$proc.Id)
if ($h -eq [IntPtr]::Zero) { throw "no visible window for process $ProcessName" }
[Win32Click]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 400
$r = New-Object Win32Click+RECT
[Win32Click]::GetWindowRect($h, [ref]$r) | Out-Null
$sx = $r.Left + $X
$sy = $r.Top + $Y
[Win32Click]::SetCursorPos($sx, $sy) | Out-Null
Start-Sleep -Milliseconds 150
[Win32Click]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 70
[Win32Click]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Write-Host ("clicked window({0},{1}) -> screen({2},{3})" -f $X, $Y, $sx, $sy)
