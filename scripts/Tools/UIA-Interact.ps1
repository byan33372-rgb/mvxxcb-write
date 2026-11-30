# UIA-Interact.ps1 - list or invoke UI Automation elements of a process main window (works with WebView2 DOM).
# Actions: list (dump name/control type), invoke (InvokePattern; falls back to clickable-point mouse click).
param(
    [string]$ProcessName = "MojingNovelStudio",
    [ValidateSet('list', 'invoke')][string]$Action = 'list',
    [string]$Name,
    [string]$Filter
)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32Uia {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    // v0.6.4：DPI 感知声明（UIA BoundingRectangle 为物理像素；非感知进程点击会跨屏错位）
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
"@
[Win32Uia]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$proc = Get-Process $ProcessName -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { throw "no window for process $ProcessName" }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)

if ($Action -eq 'list') {
    for ($i = 0; $i -lt $all.Count; $i++) {
        $e = $all.Item($i); $n = $e.Current.Name
        if (-not $n) { continue }
        if ($Filter -and ($n -notmatch $Filter)) { continue }
        Write-Host ($e.Current.ControlType.ProgrammaticName + ' | ' + $n)
    }
    exit 0
}

$target = $null
for ($i = 0; $i -lt $all.Count; $i++) {
    $e = $all.Item($i)
    if ($e.Current.Name -eq $Name) { $target = $e; break }
}
if (-not $target) { Write-Host "element not found: $Name"; exit 1 }
try {
    $pattern = $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
    Write-Host "invoked: $Name"
} catch {
    $pt = $target.GetClickablePoint()
    [Win32Uia]::SetCursorPos([int]$pt.X, [int]$pt.Y) | Out-Null
    Start-Sleep -Milliseconds 120
    [Win32Uia]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [Win32Uia]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Write-Host ("clicked point: {0} ({1},{2})" -f $Name, [int]$pt.X, [int]$pt.Y)
}
