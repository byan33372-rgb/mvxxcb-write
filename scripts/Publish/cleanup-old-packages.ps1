# cleanup-old-packages.ps1 - remove previous release artifacts, keep only the latest version.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File cleanup-old-packages.ps1 -KeepVersion 0.7.1
#   powershell -ExecutionPolicy Bypass -File cleanup-old-packages.ps1 -KeepVersion 0.7.1 -RemoveInstalled
#   powershell -ExecutionPolicy Bypass -File cleanup-old-packages.ps1 -KeepVersion 0.7.1 -CleanReleases
#   powershell -ExecutionPolicy Bypass -File cleanup-old-packages.ps1 -KeepVersion 0.7.1 -DryRun
#
# Behavior:
#   1) Desktop: remove all extracted package folders (*NovelStudio_v*) and old zip/sha256 files
#      that do not match KeepVersion; always keep the latest zip + sha.
#   2) -RemoveInstalled: use HKCU uninstall entry; if installed DisplayVersion != KeepVersion,
#      delete old program files, shortcuts and the uninstall registry. Project data is NOT touched.
#   3) -CleanReleases: remove Releases\v* and artifacts\publish\v* folders other than KeepVersion.
#   4) -DryRun: print what would be removed without deleting.
#
# Risk: -RemoveInstalled and -CleanReleases delete files; without switches only desktop packages are cleaned.
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$KeepVersion,
    [switch]$RemoveInstalled,
    [switch]$CleanReleases,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$Desktop = [Environment]::GetFolderPath('Desktop')
$StartMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

function Remove-Target([string]$Path, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    if ($DryRun) {
        Write-Host "[dry-run] $Label -> $Path"
    } else {
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[removed] $Label -> $Path"
    }
}

# ---------- 1) desktop packages ----------
Get-ChildItem -LiteralPath $Desktop -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like '*NovelStudio_v*' } |
    ForEach-Object { Remove-Target $_.FullName 'desktop extracted package' }

Get-ChildItem -LiteralPath $Desktop -File -ErrorAction SilentlyContinue |
    Where-Object {
        ($_.Name -like '*NovelStudio_v*.zip' -or $_.Name -like '*NovelStudio_v*.zip.sha256.txt') -and
        $_.Name -notlike "*v$KeepVersion*"
    } |
    ForEach-Object { Remove-Target $_.FullName 'desktop old package' }

# ---------- 2) old installed program (optional) ----------
if ($RemoveInstalled) {
    $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ChaJian'
    if (Test-Path $uninstallKey) {
        $info = Get-ItemProperty $uninstallKey
        $installDir = [string]$info.InstallLocation
        $installedVersion = [string]$info.DisplayVersion
        if ($installedVersion -ne $KeepVersion -and $installDir.Length -gt 0 -and (Test-Path -LiteralPath $installDir)) {
            foreach ($dir in @($Desktop, $StartMenuPrograms)) {
                Get-ChildItem -LiteralPath $dir -Filter '*.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
                    try {
                        $target = (New-Object -ComObject WScript.Shell).CreateShortcut($_.FullName).TargetPath
                        if ($target -and $target.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase)) {
                            Remove-Target $_.FullName 'old shortcut'
                        }
                    } catch { }
                }
            }
            Get-Process ChaJian -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
            Remove-Target $installDir 'old installed program'
            if (-not $DryRun) {
                Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction SilentlyContinue
                Write-Host "[removed] uninstall registry ($installedVersion)"
            } else {
                Write-Host "[dry-run] uninstall registry ($installedVersion)"
            }
        } else {
            Write-Host "[skip] installed version is current or missing: $installedVersion"
        }
    } else {
        Write-Host "[skip] no per-user installation found"
    }
}

# ---------- 3) old build folders (optional) ----------
if ($CleanReleases) {
    foreach ($root in @((Join-Path $RepoRoot 'Releases'), (Join-Path $RepoRoot 'artifacts\publish'))) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like 'v*' -and $_.Name -ne "v$KeepVersion" } |
            ForEach-Object { Remove-Target $_.FullName "old build ($root)" }
    }
}

Write-Host "cleanup done. keep version: v$KeepVersion"