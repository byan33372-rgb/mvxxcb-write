# native-dialog-drive.ps1 - drive a native Save/Open dialog without mouse or focus.
# Usage: powershell -File native-dialog-drive.ps1 -Title "<dialog title>" -Text "<full file path>" [-Confirm "<button text>"]
# Mechanism: WM_SETTEXT to the first Edit child (filename combo edit), then BM_CLICK to the button
# whose text matches -Confirm (default OK/save). Works on background windows (PostMessage based).
param(
    [Parameter(Mandatory = $true)][string]$Title,
    [Parameter(Mandatory = $true)][string]$Text,
    [string]$Confirm = '',
    [string]$DesktopName = ''  # optional: dialog lives on a private Win32 desktop
)
Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class NDrv {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    public delegate bool EnumChildProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumChildProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")] public static extern IntPtr SendMessageStr(IntPtr h, uint msg, IntPtr wp, string lp);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public static IntPtr FoundTitle;
    public static string WantTitle;
    public static IntPtr FoundEdit;
    public static IntPtr FoundButton;
    public static string ButtonText;

    public static bool OnWindow(IntPtr h, IntPtr l) {
        if (!IsWindowVisible(h)) return true;
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, 256);
        if (sb.ToString() == WantTitle) { FoundTitle = h; return false; }
        return true;
    }
    public static bool OnChild(IntPtr h, IntPtr l) {
        var cn = new StringBuilder(64); GetClassName(h, cn, 64);
        var tt = new StringBuilder(256); GetWindowText(h, tt, 256);
        var cls = cn.ToString(); var txt = tt.ToString();
        if (cls == "Edit" && FoundEdit == IntPtr.Zero) FoundEdit = h;
        if (cls == "Button") {
            var bare = txt.Replace("&", "");
            if (ButtonText.Length > 0 && (txt == ButtonText || bare == ButtonText || txt.StartsWith(ButtonText))) { FoundButton = h; return false; }
        }
        return true;
    }
}
"@
$BM_CLICK = 0x00F5
$WM_SETTEXT = 0x000C
[NDrv]::WantTitle = $Title
if ($Confirm -ne '') { [NDrv]::ButtonText = $Confirm } else { [NDrv]::ButtonText = 'Save' }
if ($DesktopName -ne '') {
    # 对话框在私有 Win32 桌面上：用 EnumDesktopWindows 枚举（EnumWindows 只看当前桌面）
    # OpenDesktop 偶发瞬时失败：重试 3 次
    $hDesktop = [IntPtr]::Zero
    for ($try = 1; $try -le 3; $try++) {
        $hDesktop = [NDrv]::OpenDesktop($DesktopName.Trim(), [uint32]0, $false, [uint32]268435456)
        if ($hDesktop -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($hDesktop -eq [IntPtr]::Zero) { Write-Host 'desktop not found (retry exhausted)'; exit 4 } # DESKTOP_ENUMERATE
    if ($hDesktop -eq [IntPtr]::Zero) { Write-Host 'desktop not found'; exit 4 }
    [NDrv]::EnumDesktopWindows($hDesktop, [NDrv+EnumProc][Delegate]::CreateDelegate([NDrv+EnumProc], [NDrv], 'OnWindow'), [IntPtr]::Zero) | Out-Null
} else {
    [NDrv]::EnumWindows([NDrv+EnumProc][Delegate]::CreateDelegate([NDrv+EnumProc], [NDrv], 'OnWindow'), [IntPtr]::Zero) | Out-Null
}
if ([NDrv]::FoundTitle -eq [IntPtr]::Zero) { Write-Host 'dialog window not found'; exit 1 }
[NDrv]::EnumChildWindows([NDrv]::FoundTitle, [NDrv+EnumChildProc][Delegate]::CreateDelegate([NDrv+EnumChildProc], [NDrv], 'OnChild'), [IntPtr]::Zero) | Out-Null
if ([NDrv]::FoundEdit -eq [IntPtr]::Zero) { Write-Host 'edit control not found'; exit 2 }
[NDrv]::SendMessageStr([NDrv]::FoundEdit, $WM_SETTEXT, [IntPtr]::Zero, $Text) | Out-Null
Start-Sleep -Milliseconds 300
if ($Confirm -ne '' -and [NDrv]::FoundButton -ne [IntPtr]::Zero) {
    [NDrv]::SendMessage([NDrv]::FoundButton, $BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Write-Host 'text set + button clicked'
} else {
    Write-Host 'text set (no button matched)'
}
