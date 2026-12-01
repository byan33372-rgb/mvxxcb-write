# Draw-Architecture.ps1 - render Docs/Architecture/New_System_Architecture.png
# 目的：生成 v0.6.0 系统架构【示意图】（非运行截图），与 New_System_Architecture.md 配套。
# 参数：-OutPath 输出 PNG 路径（缺省仓库内 Docs/Architecture/New_System_Architecture.png）
# 风险操作：无（仅写一个 PNG 文件，不触碰源码/数据）。
param(
    [string]$OutPath
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir '..\..')).Path
if (-not $OutPath) { $OutPath = Join-Path $RepoRoot 'Docs\Architecture\New_System_Architecture.png' }

$W = 1600; $H = 1200
$bmp = New-Object System.Drawing.Bitmap($W, $H)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit

$paper = [System.Drawing.ColorTranslator]::FromHtml('#F5F2EB')
$ink = [System.Drawing.ColorTranslator]::FromHtml('#393A36')
$ink2 = [System.Drawing.ColorTranslator]::FromHtml('#81796E')
$green = [System.Drawing.ColorTranslator]::FromHtml('#3D5A47')
$accent = [System.Drawing.ColorTranslator]::FromHtml('#73877A')
$border = [System.Drawing.ColorTranslator]::FromHtml('#DCD5C9')
$boxFill = [System.Drawing.ColorTranslator]::FromHtml('#FAF8F3')
$bandFill = [System.Drawing.ColorTranslator]::FromHtml('#F5F0E6')
$g.Clear($paper)

$fTitle = New-Object System.Drawing.Font('Microsoft YaHei', 24, [System.Drawing.FontStyle]::Bold)
$fSub = New-Object System.Drawing.Font('Microsoft YaHei', 11)
$fBand = New-Object System.Drawing.Font('Microsoft YaHei', 13, [System.Drawing.FontStyle]::Bold)
$fBox = New-Object System.Drawing.Font('Microsoft YaHei', 12, [System.Drawing.FontStyle]::Bold)
$fSmall = New-Object System.Drawing.Font('Microsoft YaHei', 8.5)
$fArrow = New-Object System.Drawing.Font('Microsoft YaHei', 9)
$bTitle = New-Object System.Drawing.SolidBrush($ink)
$bInk2 = New-Object System.Drawing.SolidBrush($ink2)
$bGreen = New-Object System.Drawing.SolidBrush($green)
$bPaper = New-Object System.Drawing.SolidBrush($paper)
$pBorder = New-Object System.Drawing.Pen($border, 1.2)
$pGreen = New-Object System.Drawing.Pen($green, 2)
$pAccent = New-Object System.Drawing.Pen($accent, 1.6)
$bBoxFill = New-Object System.Drawing.SolidBrush($boxFill)
$bBandFill = New-Object System.Drawing.SolidBrush($bandFill)

function Draw-RoundBox {
    param($X, $Y, $W2, $H2, $Fill, $Pen)
    $r = 8
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($X, $Y, $r * 2, $r * 2, 180, 90)
    $path.AddArc($X + $W2 - $r * 2, $Y, $r * 2, $r * 2, 270, 90)
    $path.AddArc($X + $W2 - $r * 2, $Y + $H2 - $r * 2, $r * 2, $r * 2, 0, 90)
    $path.AddArc($X, $Y + $H2 - $r * 2, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush($Fill)), $path)
    $g.DrawPath($Pen, $path)
    $path.Dispose()
}

# 按像素宽度逐字折行（中文无空格，MeasureString 累积法最稳）
function Wrap-Text {
    param([string]$Text, $Font, $MaxWidth)
    if (-not $Text) { return @('') }
    $lines = New-Object System.Collections.ArrayList
    $cur = ''
    foreach ($ch in $Text.ToCharArray()) {
        $try = $cur + $ch
        if (($g.MeasureString($try, $Font).Width -gt $MaxWidth) -and ($cur.Length -gt 0)) {
            [void]$lines.Add($cur)
            $cur = [string]$ch
        } else {
            $cur = $try
        }
    }
    [void]$lines.Add($cur)
    return @($lines)
}

function Draw-Box {
    param($X, $Y, $W2, $H2, $Title, [string[]]$Lines, $Pen = $pBorder, $TitleBrush = $bGreen)
    Draw-RoundBox -X $X -Y $Y -W2 $W2 -H2 $H2 -Fill $boxFill -Pen $Pen
    $g.DrawString($Title, $fBox, $TitleBrush, ($X + 12), ($Y + 8))
    $ly = $Y + 30
    foreach ($line in $Lines) {
        foreach ($wrapped in (Wrap-Text -Text $line -Font $fSmall -MaxWidth ($W2 - 24))) {
            if (($ly + 14) -gt ($Y + $H2 - 4)) { break }
            $g.DrawString($wrapped, $fSmall, $bInk2, ($X + 12), $ly)
            $ly += 14
        }
    }
}

function Draw-Band {
    param($X, $Y, $W2, $H2, $Label)
    Draw-RoundBox -X $X -Y $Y -W2 $W2 -H2 $H2 -Fill $bandFill -Pen $pBorder
    $sz = $g.MeasureString($Label, $fBand)
    $g.FillRectangle($bBandFill, ($X + 14), ($Y - ($sz.Height / 2)), ($sz.Width + 6), $sz.Height)
    $g.DrawString($Label, $fBand, $bGreen, ($X + 17), ($Y - ($sz.Height / 2)))
}

function Draw-Arrow {
    param($X1, $Y1, $X2, $Y2, $Label, $Pen = $pAccent)
    $cap = New-Object System.Drawing.Drawing2D.AdjustableArrowCap(4, 5)
    $pen2 = New-Object System.Drawing.Pen($Pen.Color, $Pen.Width)
    $pen2.CustomEndCap = $cap
    $g.DrawLine($pen2, $X1, $Y1, $X2, $Y2)
    if ($Label) {
        $sz = $g.MeasureString($Label, $fArrow)
        $mx = ($X1 + $X2) / 2 + 8
        $my = ($Y1 + $Y2) / 2 - ($sz.Height / 2)
        $g.FillRectangle($bPaper, $mx - 2, $my, ($sz.Width + 4), $sz.Height)
        $g.DrawString($Label, $fArrow, $bInk2, $mx, $my)
    }
    $pen2.Dispose()
}

# ===== 标题区 =====
$g.DrawString('墨境 Novel Studio v0.6.0 系统架构', $fTitle, $bTitle, 50, 26)
$g.DrawString('示意架构图（非运行截图）· React + WebView2 混合宿主 · 白名单 Bridge 87 方法 · 单机离线', $fSub, $bInk2, 52, 70)
$g.DrawLine($pGreen, 50, 96, 1550, 96)

# ===== 呈现层 =====
Draw-Band -X 50 -Y 136 -W2 1070 -H2 150 -Label '呈现层：React 19 + TypeScript + Vite 8'
Draw-Box -X 72 -Y 174 -W2 238 -H2 92 -Title '壳与导航' -Lines @('AppLayout · TopBar · Sidebar', 'HashRouter（深链安全）')
Draw-Box -X 330 -Y 174 -W2 238 -H2 92 -Title '12 个页面模块' -Lines @('工作台 / 写作台 / 批注', '素材 / 设定库 / 关系图', '时间线 / 剧情 / 统计 / 搜索')
Draw-Box -X 588 -Y 174 -W2 238 -H2 92 -Title '状态与桥客户端' -Lines @('zustand appStore', 'bridgeClient + 事件总线')
Draw-Box -X 846 -Y 174 -W2 250 -H2 92 -Title '设计系统 tokens.css' -Lines @('14 色令牌 · 字号 14/16/18/20', '间距 8/12/16/24/32', '暖纸底 #F5F2EB · 墨绿 #3D5A47') -Pen $pGreen

# ===== 宿主层 =====
Draw-Band -X 50 -Y 330 -W2 1070 -H2 190 -Label '宿主进程 MojingNovelStudio.exe（.NET 10 + WPF + WebView2）'
Draw-Box -X 72 -Y 366 -W2 238 -H2 132 -Title 'BridgeHost' -Lines @('WebView2 生命周期', '虚拟主机 app.local', 'CSP 禁外部资源 · 导航封锁', '前端目录三级探测')
Draw-Box -X 330 -Y 366 -W2 238 -H2 132 -Title 'BridgeDispatcher' -Lines @('白名单 87 · 参数记录绑定', '未登记 → UnknownMethod', 'id 去重 → DuplicateRequest', '枚举按名传输') -Pen $pGreen
Draw-Box -X 588 -Y 366 -W2 238 -H2 132 -Title 'BridgeApi（纯转发）' -Lines @('IBridgeApi 87 方法', '14 个 Core 服务注入', '零业务逻辑 / 零 SQL')
Draw-Box -X 846 -Y 366 -W2 250 -H2 132 -Title 'HostWindow 混合路由' -Lines @('React 层 ⇄ WPF 层', 'App.Navigate → 切 Visibility', 'app.navigate 事件回推', 'WritingDeskView（AvalonEdit）')

# ===== 业务层 =====
Draw-Band -X 50 -Y 566 -W2 1070 -H2 162 -Label '业务层 Mojing.Core（接口 / DTO / 枚举 / 消息）'
Draw-Box -X 72 -Y 602 -W2 330 -H2 108 -Title '项目与文稿' -Lines @('IProjectService', 'IChapterTreeService', 'IChapterDocumentService', '自动保存 / 版本 / 批注')
Draw-Box -X 420 -Y 602 -W2 330 -H2 108 -Title '素材与设定' -Lines @('IMaterialService · IEntryService', 'IMentionScanService', '标签 / 摘录 / 别名 / 字段 / 关系')
Draw-Box -X 768 -Y 602 -W2 330 -H2 108 -Title '规划 · 统计 · 系统' -Lines @('ITimelineService · IPlotBoardService', 'IForeshadowService · IWritingStatsService', 'IBackupService · IGlobalSearchService')

# ===== 数据层 =====
Draw-Band -X 50 -Y 786 -W2 1070 -H2 150 -Label '数据层 Mojing.Data / Mojing.Parsing（SQLite + Dapper）'
Draw-Box -X 72 -Y 822 -W2 330 -H2 96 -Title '项目库 .mojing' -Lines @('SQLite WAL · 35 表 · 3 FTS', '单写连接 + BEGIN IMMEDIATE')
Draw-Box -X 420 -Y 822 -W2 330 -H2 96 -Title '文件资产' -Lines @('备份包 + manifest.json', '版本快照 GZip / 20 版每章')
Draw-Box -X 768 -Y 822 -W2 330 -H2 96 -Title '解析器' -Lines @('Txt / Epub / Pdf / Html / Mhtml', '剪贴板 · 流式指纹 · 去重')

# ===== 右侧信息栏 =====
Draw-Box -X 1150 -Y 136 -W2 400 -H2 300 -Title '白名单域分布（87）' -Lines @(
    'Project 6 · Preference 2',
    'ChapterDocument 6 · ChapterTree 5',
    'Material 8 · Excerpt 7 · Entry 12',
    'Mention 2 · Timeline 8 · PlotBoard 10',
    'Foreshadow 10 · App 1',
    'WritingStats 5 · Backup 4 · GlobalSearch 1',
    '',
    'FE-only = 0 ｜ CS-only = 0',
    '前端 methods.ts 与 C# 白名单逐字一致') -Pen $pGreen
Draw-Box -X 1150 -Y 466 -W2 400 -H2 240 -Title '三条红线' -Lines @(
    '① 白名单即安全边界：',
    '    未登记方法一律拒绝并记日志',
    '② 离线优先：',
    '    CSP 禁外部资源，无 CDN / 无遥测',
    '③ 单一数据源：',
    '    React 不直连文件/数据库，',
    '    全部经 Core 服务落库') -Pen $pGreen
Draw-Box -X 1150 -Y 736 -W2 400 -H2 250 -Title '发布布局（单文件 EXE）' -Lines @(
    '发布目录/',
    '  MojingNovelStudio.exe',
    '  webview2/app/index.html',
    '  webview2/app/assets/*.js|css',
    '  README.md / build-info.txt',
    '  SHA256SUMS.txt（递归相对路径）',
    '',
    'dist 缺失 → csproj fail-fast',
    '禁止发布“占位页”版本')

# ===== 主链路箭头（仅层间垂直 + 一条路由斜线，避免穿框） =====
Draw-Arrow -X1 640 -Y1 286 -X2 640 -Y2 330 -Label ''
Draw-Arrow -X1 640 -Y1 520 -X2 640 -Y2 566 -Label ''
Draw-Arrow -X1 640 -Y1 728 -X2 640 -Y2 786 -Label ''
Draw-Arrow -X1 940 -Y1 286 -X2 970 -Y2 366 -Label 'App.Navigate 切层'
Draw-Arrow -X1 955 -Y1 366 -X2 985 -Y2 286 -Label 'app.navigate 事件'
$g.DrawString('构造注入 → 服务调用', $fArrow, $bInk2, 660, 536)
$g.DrawString('Dapper / 单事务写', $fArrow, $bInk2, 660, 756)

# ===== 页脚 =====
$g.DrawString('生成：scripts/Tools/Draw-Architecture.ps1 ｜ 说明：Docs/Architecture/New_System_Architecture.md ｜ 运行态证据：artifacts/review/screenshots/', $fSmall, $bInk2, 50, 1140)
$g.DrawString('本图为示意架构图，不是运行截图；分层与调用方向来自 AD-076/077/078/079/080 与源代码实现。', $fSmall, $bInk2, 50, 1160)

$g.Dispose()
$dir = Split-Path -Parent $OutPath
if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Host ("saved {0} ({1} x {2})" -f $OutPath, $W, $H)
