# Send-Text.ps1 - focus a UIA element by accessible name, then paste given text via clipboard (Ctrl+V).
# Use for WebView2 inputs: SendKeys with Chinese is unreliable, clipboard paste fires real input events.
param(
    [string]$ProcessName = "MojingNovelStudio",
    [Parameter(Mandatory = $true)][string]$Name,
    [Parameter(Mandatory = $true)][string]$Text
)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
$proc = Get-Process $ProcessName -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { throw "no window for process $ProcessName" }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$target = $null
for ($i = 0; $i -lt $all.Count; $i++) {
    $e = $all.Item($i)
    if ($e.Current.Name -eq $Name) { $target = $e; break }
}
if (-not $target) { Write-Host "element not found: $Name"; exit 1 }
$target.SetFocus()
Start-Sleep -Milliseconds 200
Set-Clipboard -Value $Text
Start-Sleep -Milliseconds 100
[System.Windows.Forms.SendKeys]::SendWait('^a')
Start-Sleep -Milliseconds 60
[System.Windows.Forms.SendKeys]::SendWait('^v')
Start-Sleep -Milliseconds 400
Write-Host ("pasted into: {0}" -f $Name)
