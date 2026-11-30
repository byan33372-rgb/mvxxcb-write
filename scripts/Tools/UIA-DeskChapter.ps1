# UIA-DeskChapter.ps1 - 在 WPF 写作台层展开"未分卷"并选中第一章（取证辅助）
# 机制：RawView 遍历找到 Text "未分卷" 的 TreeItem 祖先 → Expand；再找文本形如“第…章”的
# TreeItem 祖先 → SelectionItemPattern.Select。只读 UI 自动化，无文件写入。
param([string]$ProcessName = "MojingNovelStudio")
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
# 主窗口句柄可能指向隐藏小窗（沉浸占位等）：枚举进程可见顶层窗口取面积最大者
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32Uia {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint procId);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    public struct RECT { public int Left, Top, Right, Bottom; }
    public static IntPtr FindLargestByProcess(uint procId) {
        IntPtr found = IntPtr.Zero; long bestArea = 0;
        EnumWindows((h, l) => {
            if (!IsWindowVisible(h)) { return true; }
            uint pid; GetWindowThreadProcessId(h, out pid);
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

$proc = Get-Process $ProcessName -ErrorAction Stop | Select-Object -First 1
if (-not $proc) { throw "no window for process $ProcessName" }
$h = [Win32Uia]::FindLargestByProcess([uint32]$proc.Id)
if ($h -eq [IntPtr]::Zero) { throw "no visible window for process $ProcessName" }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
$walker = [System.Windows.Automation.TreeWalker]::RawViewWalker

function Find-TextElement([string]$Exact, [string]$Regex) {
    $stack = New-Object System.Collections.Stack
    $stack.Push($root)
    $visited = 0
    while ($stack.Count -gt 0 -and $visited -lt 5000) {
        $e = $stack.Pop(); $visited++
        $name = $e.Current.Name
        if ($name) {
            if ($Exact -and $name -eq $Exact -and $e.Current.ControlType -eq [System.Windows.Automation.ControlType]::Text) { return $e }
            if ($Regex -and $name -match $Regex -and $e.Current.ControlType -eq [System.Windows.Automation.ControlType]::Text) { return $e }
        }
        $c = $walker.GetFirstChild($e)
        while ($c -ne $null) { $stack.Push($c); $c = $walker.GetNextSibling($c) }
    }
    return $null
}

$vol = Find-TextElement -Exact '未分卷'
if ($vol) {
    $item = $walker.GetParent($vol)
    try {
        $item.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Write-Host 'expanded: 未分卷'
    } catch { Write-Host ('expand failed: ' + $_.Exception.Message) }
    Start-Sleep -Milliseconds 400
}

$chapter = Find-TextElement -Regex '^第.+章'
if (-not $chapter) { Write-Host 'chapter not found'; exit 1 }
$chapterItem = $walker.GetParent($chapter)
try {
    $chapterItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Write-Host ('selected: ' + $chapter.Current.Name)
} catch {
    Write-Host ('select failed: ' + $_.Exception.Message)
    exit 1
}
