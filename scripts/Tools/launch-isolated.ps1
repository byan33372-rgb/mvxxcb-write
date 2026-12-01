# launch-isolated.ps1 - launch the app on a private Win32 desktop (zero impact on the
# user's real desktop: no focus steal, no mouse/keyboard injection, invisible to user).
#
# Usage:
#   powershell -File launch-isolated.ps1 -ExePath "D:\...\MojingNovelStudio.exe" `
#     [-WorkDir "D:\..."] [-DesktopName MoJingVerify] [-Width 1600] [-Height 1000] [-WaitCdpPort 9224]
#
# Mechanics: CreateDesktopW + CreateProcessW(STARTUPINFO.lpDesktop = desktop,
# STARTF_USESHOWWINDOW|SW_SHOWNOACTIVATE). The app lives entirely on the private
# desktop with its own input queue; automation talks to it via CDP (localhost) and
# PostMessage/SendMessage to its HWNDs - never via the user's mouse/keyboard.

param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [string]$WorkDir = '',
    [string]$DesktopName = 'MoJingVerify',
    [int]$Width = 1600,
    [int]$Height = 1000,
    [int]$WaitCdpPort = 0
)
$ErrorActionPreference = 'Stop'

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class IsoLaunch {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devMode, uint flags, uint access, IntPtr attrs);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("kernel32.dll", EntryPoint = "CloseHandle")] public static extern bool CloseHandle(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool repaint);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint procId);

    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool CreateProcess(string app, string cmd, IntPtr procAttr, IntPtr threadAttr, bool inherit, uint creationFlags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    public const uint GENERIC_ALL = 0x10000000u;
    public const int STARTF_USESHOWWINDOW = 0x1;
    public const short SW_SHOWNOACTIVATE = 4;
    public const uint DESKTOP_ENUMERATE = 0x40u;

    public static IntPtr Desktop;
    public static uint Pid;
    public static IntPtr Best;
    public static long BestArea;

    public static bool OnWindow(IntPtr h, IntPtr l) {
        if (!IsWindowVisible(h)) return true;
        uint pid; GetWindowThreadProcessId(h, out pid);
        if (pid != Pid) return true;
        RECT r;
        if (GetWindowRect(h, out r)) {
            long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
            if (area > BestArea) { BestArea = area; Best = h; }
        }
        return true;
    }
}
"@

if (-not (Test-Path -LiteralPath $ExePath)) { throw "exe not found: $ExePath" }
if ($WorkDir -eq '') { $WorkDir = Split-Path -Parent $ExePath }

$Iso = [IsoLaunch]::OpenDesktop($DesktopName, 0, $false, [IsoLaunch]::GENERIC_ALL)
if ($Iso -eq [IntPtr]::Zero) {
    $Iso = [IsoLaunch]::CreateDesktop($DesktopName, [IntPtr]::Zero, [IntPtr]::Zero, 0, [IsoLaunch]::GENERIC_ALL, [IntPtr]::Zero)
}
if ($Iso -eq [IntPtr]::Zero) { throw "cannot create/open desktop $DesktopName" }

$si = New-Object IsoLaunch+STARTUPINFO
$si.cb = [System.Runtime.InteropServices.Marshal]::SizeOf($si)
$si.lpDesktop = $DesktopName
$si.dwFlags = [IsoLaunch]::STARTF_USESHOWWINDOW
$si.wShowWindow = [IsoLaunch]::SW_SHOWNOACTIVATE
$pi = New-Object IsoLaunch+PROCESS_INFORMATION
$ok = [IsoLaunch]::CreateProcess($ExePath, '"' + $ExePath + '"', [IntPtr]::Zero, [IntPtr]::Zero, $false, [uint32]0, [IntPtr]::Zero, $WorkDir, [ref]$si, [ref]$pi)
if (-not $ok) { throw "CreateProcess failed" }
[IsoLaunch]::CloseHandle($pi.hProcess) | Out-Null
[IsoLaunch]::CloseHandle($pi.hThread) | Out-Null
Write-Host ("pid=" + $pi.dwProcessId + " desktop=" + $DesktopName)

Start-Sleep -Seconds 8

[IsoLaunch]::Desktop = $Iso
[IsoLaunch]::Pid = [uint32]$pi.dwProcessId
[IsoLaunch]::Best = [IntPtr]::Zero
[IsoLaunch]::BestArea = 0
[IsoLaunch]::EnumDesktopWindows($Iso, [IsoLaunch+EnumProc][Delegate]::CreateDelegate([IsoLaunch+EnumProc], [IsoLaunch], 'OnWindow'), [IntPtr]::Zero) | Out-Null
if ([IsoLaunch]::Best -eq [IntPtr]::Zero) { throw "no visible window of pid on desktop $DesktopName" }
[IsoLaunch]::MoveWindow([IsoLaunch]::Best, 0, 0, $Width, $Height, $true) | Out-Null
Write-Host ("hwnd=" + [IsoLaunch]::Best + " moved to " + $Width + "x" + $Height + " on " + $DesktopName)

if ($WaitCdpPort -gt 0) {
    $deadline = (Get-Date).AddSeconds(30)
    $up = $false
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri ("http://127.0.0.1:" + $WaitCdpPort + "/json/version") -UseBasicParsing -TimeoutSec 2
            if ($resp.StatusCode -eq 200) { $up = $true; break }
        } catch { }
        Start-Sleep -Milliseconds 600
    }
    Write-Host ("cdp=" + ($(if ($up) { 'up' } else { 'TIMEOUT' })))
}
