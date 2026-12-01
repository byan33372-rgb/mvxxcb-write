# Make-Icon.ps1 - 由用户提供的 67 标识图生成多尺寸 Windows 图标
# 输入：-Source 源图（JPG/PNG）；输出：-OutIco（.ico）、-OutPng（256px PNG，供前端 favicon）
# 机制：System.Drawing 高质量缩放到 16/24/32/48/64/128/256，逐尺寸编码 PNG，写入 ICO 容器（Vista+ PNG 条目）。
# 风险操作：仅写图标文件，不触碰源码与项目数据。
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$OutIco,
    [string]$OutPng
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not (Test-Path -LiteralPath $Source)) { throw "source image not found: $Source" }
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$src = [System.Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Source).Path)
try {
    $entries = @()
    foreach ($size in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        # 白底填充（源图为白底黑字；小尺寸下保持对比）
        $g.Clear([System.Drawing.Color]::White)
        $g.DrawImage($src, 0, 0, $size, $size)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $entries += [pscustomobject]@{ Size = $size; Bytes = $ms.ToArray() }
        if ($size -eq 256 -and $OutPng) {
            $dirPng = Split-Path -Parent $OutPng
            if ($dirPng -and -not (Test-Path -LiteralPath $dirPng)) { New-Item -ItemType Directory -Path $dirPng -Force | Out-Null }
            [System.IO.File]::WriteAllBytes($OutPng, $ms.ToArray())
        }
        $ms.Dispose()
        $bmp.Dispose()
    }
} finally {
    $src.Dispose()
}

# ICO 容器：ICONDIR(6) + ICONDIRENTRY(16*n) + PNG 数据
$outDir = Split-Path -Parent $OutIco
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
$fs = [System.IO.File]::Create($OutIco)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    $bw.Write([UInt16]0)                 # reserved
    $bw.Write([UInt16]1)                 # type = icon
    $bw.Write([UInt16]$entries.Count)    # count
    $offset = 6 + 16 * $entries.Count
    foreach ($e in $entries) {
        $dim = if ($e.Size -ge 256) { 0 } else { $e.Size }
        $bw.Write([Byte]$dim)            # width（0 表示 256）
        $bw.Write([Byte]$dim)            # height
        $bw.Write([Byte]0)               # palette
        $bw.Write([Byte]0)               # reserved
        $bw.Write([UInt16]1)             # planes
        $bw.Write([UInt16]32)            # bpp
        $bw.Write([UInt32]$e.Bytes.Length)
        $bw.Write([UInt32]$offset)
        $offset += $e.Bytes.Length
    }
    foreach ($e in $entries) { $bw.Write($e.Bytes) }
} finally {
    $bw.Dispose()
    $fs.Dispose()
}
Write-Host ("saved {0} ({1} sizes: {2})" -f $OutIco, $entries.Count, ($sizes -join '/'))
if ($OutPng) { Write-Host ("saved {0} (256px)" -f $OutPng) }
