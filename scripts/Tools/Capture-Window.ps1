# 【目的】按进程名或窗口标题捕获窗口截图到 PNG（不依赖 CUA，解决 B8 自动化不稳定瓶颈）
# 【参数】-ProcessName 进程名；-Title 可选窗口标题（弹窗取证，如“添加批注”）；-OutPath 输出 PNG 路径
# 【风险操作】无（只读截屏）
param([string]$ProcessName = "MojingNovelStudio", [string]$Title, [string]$OutPath)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class Win32Cap {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint procId);
    public struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>按窗口标题枚举可见顶层窗口，返回面积最大者（同标题可能存在隐藏小窗，如沉浸模式占位）。</summary>
    public static IntPtr FindByTitle(string title) {
        IntPtr found = IntPtr.Zero;
        long bestArea = 0;
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) { return true; }
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, 256);
            if (sb.ToString() != title) { return true; }
            RECT r;
            if (GetWindowRect(h, out r)) {
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; found = h; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>进程主窗口兜底：枚举该进程可见顶层窗口取面积最大者（MainWindowHandle 可能指向隐藏小窗）。</summary>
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
if ($Title) {
    # 按标题定位弹窗（弹窗为独立顶层窗口，主窗口 PrintWindow 不包含它）
    $h = [Win32Cap]::FindByTitle($Title)
    if ($h -eq [IntPtr]::Zero) { throw "未找到标题为 $Title 的窗口" }
} else {
    $h = [IntPtr]::Zero
    $bestArea = 0
    foreach ($proc in (Get-Process $ProcessName -ErrorAction SilentlyContinue)) {
        $cand = [Win32Cap]::FindLargestByProcess([uint32]$proc.Id)
        if ($cand -ne [IntPtr]::Zero) {
            $r2 = New-Object Win32Cap+RECT
            [Win32Cap]::GetWindowRect($cand, [ref]$r2) | Out-Null
            $area = [long]($r2.Right - $r2.Left) * ($r2.Bottom - $r2.Top)
            if ($area -gt $bestArea) { $bestArea = $area; $h = $cand }
        }
    }
    if ($h -eq [IntPtr]::Zero) { throw "未找到 $ProcessName 的可见窗口" }
}
[Win32Cap]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 400
$r = New-Object Win32Cap+RECT
[Win32Cap]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $ht = $r.Bottom - $r.Top
$bmp = New-Object System.Drawing.Bitmap($w, $ht)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$dc = $g.GetHdc()
# PW_RENDERFULLCONTENT(2)：含 WebView2 合成层内容（普通 PrintWindow 拿不到 GPU 合成层）
[Win32Cap]::PrintWindow($h, $dc, 2) | Out-Null
$g.ReleaseHdc($dc); $g.Dispose()
$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Host "saved $OutPath ($w x $ht)"
