<#
茶间 — 一键构建发布脚本（Agent 09 · 开发阶段 0 交叉项）

【目的】
  一键产出可发布产物：restore → build(Release) → test(Release) → 前端构建(npm) → publish(self-contained 单文件 win-x64)
  → 收集产物至 <仓库根>\Releases\v<版本>\ → 生成 build-info.txt 与 SHA256SUMS.txt。
  目录策略（用户指令）：源码与发布包同仓分层——源码在仓库根（src/frontend/tests/Docs），
  发布包统一在 Releases\，交付归档在 Deliverables\；均已被 .gitignore 排除，不进源码历史。
  模板依据：Docs/Archive_M0/09_Build_Release_Plan.md §5/§6；脚本头注释要求：Docs/Development/02 §6。

【批次 4 发布链路（v0.6.0 React/WebView2 混合架构）】
  - 发布前必须先构建 frontend（TypeScript + Vite）：npm ci（有锁文件时）→ npm run build；
    产物 frontend/dist 由 csproj 的 CopyFrontendDistToPublish 目标拷入发布输出 webview2/app/；
    本脚本再把 webview2/app/ 随包收进发布目录——这样 EXE 不在仓库内也能加载 React 界面。
  - 前端构建失败（含 node/npm 缺失、dist/index.html 缺失）与 dotnet 各步同等待遇：立即终止，不产出半成品。

【参数】
  -Version <string>       发布版本号（SemVer）。缺省从仓库根 Directory.Build.props 的 <Version> 读取；
                          显式传入时必须与 Directory.Build.props 完全一致，否则报错终止（版本唯一来源 AD-050）。
  -FrameworkDependent     切换为 framework-dependent 形态（需用户预装 .NET 10 Desktop Runtime，体积约 15-25MB）。
                          缺省为 self-contained 单文件（运行时内嵌、压缩后约 90-110MB，开箱即用，09 §2 默认形态）。
  -SkipTest               跳过 dotnet test。
                          【风险操作】必须同时追加 -Force 才生效，生效时打印醒目警告。
  -Force                  仅用于解锁 -SkipTest 风险操作（单独使用无效果）。
  -Overwrite              【风险操作】目标发布目录已存在时删除重建（历史产物与校验和被覆盖，覆盖后重算全部 SHA256）。
                          缺省遇已存在目录直接报错退出，禁止静默覆盖历史版本（09 §6）。
  -GitHubRelease          （v0.6.3 P2-5，可选）本地发布完成后经 GitHub CLI（gh）创建 Release v<版本>
                          并上传产物：主 EXE / SHA256SUMS.txt / build-info.txt / ReleaseNotes.md /
                          D1-D24_Audit.md / webview2-app.zip（前端界面必须随 EXE 同源分发，否则新界面退回占位页）。
                          认证令牌只从环境变量读取（GH_TOKEN 优先，其次 GITHUB_TOKEN）——禁止明文令牌进参数/脚本；
                          gh 缺失、无令牌或 origin 非 GitHub 时醒目提示并跳过（本地产物已完成，不算失败）。

【风险操作】
  1) -SkipTest + -Force   —— 跳过 Release 测试直接发布，发布质量未经验证，严禁用于正式分发；
  2) -Overwrite           —— 删除并重建已存在的发布目录。

【其他纪律】
  - 每一步执行后检查 $LASTEXITCODE，任一步失败立即终止，不进入下一步、不产出半成品目录（09 §5）。
  - 脚本只读仓库源码与 Docs，不修改 src/；脚本自身不联网（NuGet 恢复与 -GitHubRelease 的 gh 发布除外）；
    不含明文密钥（GitHub 令牌只经环境变量传递）。
#>

param(
    [string]$Version,
    [switch]$FrameworkDependent,
    [switch]$SkipTest,
    [switch]$Force,
    [switch]$Overwrite,
    [switch]$GitHubRelease
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# 定位仓库根：脚本可能从任意工作目录被调用，以脚本自身位置（scripts/Publish）上两级为仓库根；
# 失败处理：关键锚点文件不存在时立即终止，避免在错误目录里构建出半成品。
# ---------------------------------------------------------------------------
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot  = (Resolve-Path (Join-Path $ScriptDir '..\..')).Path
$Solution  = Join-Path $RepoRoot 'ChaJian.slnx'
$PropsFile = Join-Path $RepoRoot 'Directory.Build.props'
$Readme    = Join-Path $RepoRoot 'README.md'
if (-not (Test-Path -LiteralPath $PropsFile)) {
    Write-Host "错误：未找到版本唯一来源文件 $PropsFile" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path -LiteralPath $Solution)) {
    Write-Host "错误：未找到解决方案 $Solution" -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------------------
# 定位 dotnet.exe：优先 PATH 中的 dotnet；本机 SDK 为用户级安装（%USERPROFILE%\.dotnet），
# 系统 PATH 可能不含，故回退用户级安装目录；
# 失败处理：两处均找不到时提示安装 .NET 10 SDK 并终止。
# ---------------------------------------------------------------------------
$DotNet = $null
$dotnetCmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
if ($dotnetCmd) { $DotNet = $dotnetCmd.Source }
$Fallback = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
# PATH 中的 dotnet 可能只有运行时、无 SDK（本机全局 dotnet 即如此）；此时切换用户级安装目录。
if ($DotNet -and -not (@(& $DotNet --list-sdks) | Where-Object { $_ -match '^10\.' }) -and (Test-Path -LiteralPath $Fallback)) {
    $DotNet = $Fallback
}
if (-not $DotNet) {
    if (Test-Path -LiteralPath $Fallback) { $DotNet = $Fallback }
}
if (-not $DotNet) {
    Write-Host '错误：未找到 dotnet.exe，请安装 .NET 10 SDK（用户级安装到 %USERPROFILE%\.dotnet 亦可被识别）。' -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------------------
# 版本解析与一致性校验：版本唯一来源 Directory.Build.props（09 §1 / AD-050）；
# 显式传入 -Version 时必须与其完全一致，不一致属发布事故风险，直接终止；
# 失败处理：props 中读不到 <Version> 元素也终止。
# ---------------------------------------------------------------------------
$PropsText = Get-Content -LiteralPath $PropsFile -Raw
if ($PropsText -match '<Version>\s*([^<\r\n]+?)\s*</Version>') {
    $PropsVersion = $Matches[1].Trim()
} else {
    Write-Host "错误：$PropsFile 中未找到 <Version> 元素。" -ForegroundColor Red
    exit 1
}
if ($PSBoundParameters.ContainsKey('Version') -and $Version -ne $PropsVersion) {
    Write-Host ('错误：传入 -Version {0} 与 Directory.Build.props 中的版本 {1} 不一致（版本唯一来源为 props，AD-050）。' -f $Version, $PropsVersion) -ForegroundColor Red
    exit 1
}
$Version = $PropsVersion

# ---------------------------------------------------------------------------
# 醒目警告横幅：风险操作（跳过测试 / 覆盖目录）生效时调用，
# 用黄色边框保证操作者在控制台无法忽略（Development/02 §6 脚本头"风险操作"要求的配套输出）。
# ---------------------------------------------------------------------------
function Write-RiskBanner {
    param([string[]]$Lines)
    Write-Host ''
    Write-Host ('#' * 64) -ForegroundColor Yellow
    foreach ($line in $Lines) { Write-Host ('##  ' + $line) -ForegroundColor Yellow }
    Write-Host ('#' * 64) -ForegroundColor Yellow
    Write-Host ''
}

# ---------------------------------------------------------------------------
# 风险操作守门一：跳过测试。-SkipTest 必须同时追加 -Force 才生效，否则直接终止；
# 生效时打印无法忽略的醒目警告（Development/02 §6 / 09 §5）。
# ---------------------------------------------------------------------------
if ($SkipTest -and -not $Force) {
    Write-Host '错误：-SkipTest 属风险操作，必须同时追加 -Force 才允许跳过测试；本次未执行任何构建。' -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------------------
# 发布形态参数（09 §2）：缺省 self-contained 单文件（目标用户是作者而非程序员，开箱即用优先）；
# -FrameworkDependent 时切换 framework-dependent（进阶用户，需自装 .NET 10 Desktop Runtime）。
# ---------------------------------------------------------------------------
if ($FrameworkDependent) {
    $SelfContainedArg = 'false'
    $PublishForm = 'framework-dependent (win-x64)'
} else {
    $SelfContainedArg = 'true'
    $PublishForm = 'self-contained 单文件 (win-x64)'
}

# ---------------------------------------------------------------------------
# 目标发布目录检查【风险操作守门二】：目标目录已存在时禁止静默覆盖（09 §6）；
# 必须显式传 -Overwrite 才允许删除重建；未传时立即终止（提前失败，不浪费构建时间）。
# ---------------------------------------------------------------------------
$ReleaseRoot = Join-Path $RepoRoot 'Releases'   # 用户指令：发布包与源码同仓分层（Releases/ 已 gitignore）
$TargetDir   = Join-Path $ReleaseRoot ('v' + $Version)
if (Test-Path -LiteralPath $TargetDir) {
    if (-not $Overwrite) {
        Write-Host ('错误：目标发布目录已存在：{0}；禁止静默覆盖历史版本，如确需覆盖请追加 -Overwrite 参数重新执行。' -f $TargetDir) -ForegroundColor Red
        exit 1
    }
    Write-RiskBanner -Lines @(
        ('风险操作确认：-Overwrite 已传入，将删除并重建目标发布目录：' + $TargetDir),
        '该目录下历史产物与 SHA256SUMS.txt 将被覆盖，覆盖后将重新计算全部校验和。'
    )
    Remove-Item -LiteralPath $TargetDir -Recurse -Force
}

# ---------------------------------------------------------------------------
# 统一步骤执行器：目的——每步计时、透传 dotnet 输出、检查 $LASTEXITCODE；
# 失败处理：非 0 退出码立即终止整个脚本，不进入下一步、不产出半成品目录（09 §5 失败即停）。
# ---------------------------------------------------------------------------
$Script:StepDurations = @()
function Invoke-DotNetStep {
    param([string]$Name, [string[]]$StepArgs)
    Write-Host ''
    Write-Host ('===== 步骤 [{0}] dotnet {1} =====' -f $Name, ($StepArgs -join ' ')) -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $DotNet @StepArgs
    $sw.Stop()
    # 每步检查 $LASTEXITCODE：任一步失败即停（09 §5）
    if ($LASTEXITCODE -ne 0) {
        Write-Host ('步骤 [{0}] 失败（退出码 {1}），终止发布流程，不产出半成品。' -f $Name, $LASTEXITCODE) -ForegroundColor Red
        exit $LASTEXITCODE
    }
    $Script:StepDurations += ('{0}={1:N1}s' -f $Name, $sw.Elapsed.TotalSeconds)
    Write-Host ('步骤 [{0}] 成功，耗时 {1:N1} 秒。' -f $Name, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
}

# ---------------------------------------------------------------------------
# 构建前检查 .NET 10 SDK 就位（README"从源码构建"的系统要求）；
# 失败处理：dotnet --list-sdks 中无 10.x 时直接终止，避免用错误 SDK 构建出不可运行产物。
# ---------------------------------------------------------------------------
$SdkLines = @(& $DotNet --list-sdks)
if (-not ($SdkLines | Where-Object { $_ -match '^10\.' })) {
    Write-Host '错误：未检测到 .NET 10 SDK（dotnet --list-sdks 无 10.x 条目），无法构建 net10.0 目标。' -ForegroundColor Red
    exit 1
}
Write-Host ('使用 dotnet：{0}' -f $DotNet)
Write-Host ('发布版本  ：{0}（来源：Directory.Build.props）' -f $Version)
Write-Host ('发布形态  ：{0}' -f $PublishForm)

$TotalSw = [System.Diagnostics.Stopwatch]::StartNew()

# ---------------------------------------------------------------------------
# 步骤 1 restore：还原解决方案全部 NuGet 依赖（低风险；依赖版本已按 AD-015 清单锁定在 csproj）。
# ---------------------------------------------------------------------------
Invoke-DotNetStep -Name 'restore' -StepArgs @('restore', $Solution, '--nologo')

# ---------------------------------------------------------------------------
# 步骤 2 build：Release 配置全量编译（--no-restore 复用上一步还原结果，保持"每步单一职责"）。
# ---------------------------------------------------------------------------
Invoke-DotNetStep -Name 'build' -StepArgs @('build', $Solution, '-c', 'Release', '--no-restore', '--nologo')

# ---------------------------------------------------------------------------
# 步骤 3 test：Release 配置运行全部 xUnit 测试（--no-build 复用编译产物）；
# 仅当 -SkipTest 与 -Force 同时传入才跳过（前文已守门，此处补打印醒目警告）。
# ---------------------------------------------------------------------------
if (-not ($SkipTest -and $Force)) {
    Invoke-DotNetStep -Name 'test' -StepArgs @('test', $Solution, '-c', 'Release', '--no-build', '--nologo')
} else {
    Write-RiskBanner -Lines @(
        '风险操作生效：本次发布已跳过全部自动化测试（-SkipTest -Force）。',
        '发布质量未经验证，严禁用于正式分发！'
    )
    Write-Host '已按 -SkipTest -Force 跳过测试步骤。' -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# 步骤 3.5 前端构建（批次 4 发布链路集成）：TypeScript + Vite 产出 frontend/dist。
# 依赖链：node/npm → npm ci(锁文件存在时，保证依赖可复现) → npm run build → 校验 dist/index.html。
# 失败处理：node/npm 缺失、任一步非 0 退出、产物缺失，均立即终止（与 dotnet 各步同纪律）。
# ---------------------------------------------------------------------------
$FrontendDir = Join-Path $RepoRoot 'frontend'
if (-not (Test-Path -LiteralPath (Join-Path $FrontendDir 'package.json'))) {
    Write-Host ('错误：未找到前端工程 {0}\package.json，无法构建 React 界面，终止。' -f $FrontendDir) -ForegroundColor Red
    exit 1
}
$NpmCmd = Get-Command npm.cmd -ErrorAction SilentlyContinue
if (-not $NpmCmd) { $NpmCmd = Get-Command npm -ErrorAction SilentlyContinue }
if (-not $NpmCmd) {
    Write-Host '错误：未找到 npm，请安装 Node.js LTS（自带 npm）后重试；前端界面无法构建，终止。' -ForegroundColor Red
    exit 1
}
Write-Host ''
Write-Host ('===== 步骤 [frontend] npm 构建（{0}） =====' -f $FrontendDir) -ForegroundColor Cyan
$FrontendSw = [System.Diagnostics.Stopwatch]::StartNew()
Push-Location -LiteralPath $FrontendDir
try {
    if (Test-Path -LiteralPath (Join-Path $FrontendDir 'package-lock.json')) {
        & $NpmCmd.Source ci --no-audit --no-fund
    } else {
        & $NpmCmd.Source install --no-audit --no-fund
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Host ('前端依赖安装失败（退出码 {0}），终止发布流程。' -f $LASTEXITCODE) -ForegroundColor Red
        exit $LASTEXITCODE
    }
    & $NpmCmd.Source run build
    if ($LASTEXITCODE -ne 0) {
        Write-Host ('前端构建失败（退出码 {0}），终止发布流程。' -f $LASTEXITCODE) -ForegroundColor Red
        exit $LASTEXITCODE
    }
    if (-not (Test-Path -LiteralPath (Join-Path $FrontendDir 'dist\index.html'))) {
        Write-Host '错误：前端构建完成但未找到 frontend\dist\index.html，终止发布流程。' -ForegroundColor Red
        exit 1
    }
} finally {
    Pop-Location
}
$FrontendSw.Stop()
$Script:StepDurations += ('frontend={0:N1}s' -f $FrontendSw.Elapsed.TotalSeconds)
Write-Host ('步骤 [frontend] 成功，耗时 {0:N1} 秒。' -f $FrontendSw.Elapsed.TotalSeconds) -ForegroundColor Green

# ---------------------------------------------------------------------------
# 步骤 4 publish：产出 self-contained 单文件 EXE（发布开关依据 09 §3 单文件细节表）。
# 先清理中间发布目录，避免上一版残留文件混入本次产物。
# ---------------------------------------------------------------------------
$PublishDir = Join-Path $RepoRoot ('artifacts\publish\v' + $Version)
if (Test-Path -LiteralPath $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
$PublishArgs = @(
    'publish', (Join-Path $RepoRoot 'src\Mojing.App\Mojing.App.csproj'),
    '-c', 'Release', '-r', 'win-x64',
    '--self-contained', $SelfContainedArg,
    # 单文件承诺：主交付形态锁定（09 §3）
    '/p:PublishSingleFile=true',
    # 原生库自解压：e_sqlite3.dll 等必须随宿主打入单文件（09 §3）
    '/p:IncludeNativeLibrariesForSelfExtract=true',
    # 单文件内压缩：体积约减半，代价为首次启动一次性解压（09 §3，README 已说明）
    '/p:EnableCompressionInSingleFile=true',
    '-o', $PublishDir,
    '--nologo'
)
Invoke-DotNetStep -Name 'publish' -StepArgs $PublishArgs

# ---------------------------------------------------------------------------
# 单文件完整性冒烟验证（09 §3/§10）：发布目录除 EXE 外不得散落任何 DLL，
# 否则说明原生库未入包、破坏单文件承诺——直接终止，不收集半成品。
# （.pdb 符号不随包，仅留构建机 bin 归档，属正常。）
# ---------------------------------------------------------------------------
$StrayDlls = @(Get-ChildItem -LiteralPath $PublishDir -Filter '*.dll' -File)
if ($StrayDlls.Count -gt 0) {
    Write-Host ('错误：单文件完整性校验失败，发布目录存在散落 DLL：{0}' -f (($StrayDlls | ForEach-Object { $_.Name }) -join ', ')) -ForegroundColor Red
    exit 1
}
$ExeFiles = @(Get-ChildItem -LiteralPath $PublishDir -Filter '*.exe' -File)
if ($ExeFiles.Count -ne 1) {
    Write-Host ('错误：发布目录应恰好含 1 个 EXE，实际 {0} 个，终止收集。' -f $ExeFiles.Count) -ForegroundColor Red
    exit 1
}
$Exe = $ExeFiles[0]

# ---------------------------------------------------------------------------
# 步骤 5 收集产物：新建目标目录（v<版本>），仅拷贝主 EXE 与 README.md（发布目录规范 09 §6）。
# 失败处理：README.md 缺失属文档交付缺陷，终止。
# ---------------------------------------------------------------------------
if (-not (Test-Path -LiteralPath $Readme)) {
    Write-Host "错误：仓库根缺少 README.md，无法随包交付，终止。" -ForegroundColor Red
    exit 1
}
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
Copy-Item -LiteralPath $Exe.FullName -Destination (Join-Path $TargetDir $Exe.Name) -Force
Copy-Item -LiteralPath $Readme -Destination (Join-Path $TargetDir 'README.md') -Force

# 步骤 5a 随包交付文档（批次 5）：发布说明 + 对应版本 D1–D24 重验（存在才拷，缺失不阻断发布——
# 文档属说明性交付，不改变程序可运行性；文件名简化为 ReleaseNotes.md / D1-D24_Audit.md 便于用户阅读）。
$ReleaseNotesSrc = Join-Path $RepoRoot ("Docs\Releases\v{0}\ReleaseNotes_v{0}.md" -f $Version)
if (Test-Path -LiteralPath $ReleaseNotesSrc) {
    Copy-Item -LiteralPath $ReleaseNotesSrc -Destination (Join-Path $TargetDir 'ReleaseNotes.md') -Force
}
$AuditSrc = Join-Path $RepoRoot ("Docs\Quality\D1-D24_Audit_v{0}.md" -f $Version)
if (Test-Path -LiteralPath $AuditSrc) {
    Copy-Item -LiteralPath $AuditSrc -Destination (Join-Path $TargetDir 'D1-D24_Audit.md') -Force
}

# ---------------------------------------------------------------------------
# 步骤 5b 随包收集前端界面（批次 4）：发布输出 webview2\app\（csproj AfterPublish 从 frontend/dist 拷入）
# → 发布目录 webview2\app\。BridgeHost.ResolveFrontendDist 优先探测该目录，缺失则回落占位页——
# 发布包不允许出现占位页，故此处 index.html 缺失即终止。
# ---------------------------------------------------------------------------
$PublishedApp = Join-Path $PublishDir 'webview2\app'
if (-not (Test-Path -LiteralPath (Join-Path $PublishedApp 'index.html'))) {
    Write-Host ('错误：发布输出缺少前端界面 {0}\index.html（csproj CopyFrontendDistToPublish 目标未生效？），终止。' -f $PublishedApp) -ForegroundColor Red
    exit 1
}
$TargetApp = Join-Path $TargetDir 'webview2\app'
New-Item -ItemType Directory -Path $TargetApp -Force | Out-Null
Copy-Item -Path (Join-Path $PublishedApp '*') -Destination $TargetApp -Recurse -Force
$FrontendFileCount = @(Get-ChildItem -LiteralPath $TargetApp -File -Recurse).Count
Write-Host ('已随包收集前端界面：webview2\app\（{0} 个文件）' -f $FrontendFileCount) -ForegroundColor Green

# ---------------------------------------------------------------------------
# 步骤 6 生成 build-info.txt：版本/构建时间/发布形态/dotnet 版本摘要/各步耗时（09 §5 第 6 步）。
# ---------------------------------------------------------------------------
$SdkVersion = (@(& $DotNet --version) | Select-Object -First 1)
$DesktopRuntime = (@(& $DotNet --list-runtimes) | Where-Object { $_ -like 'Microsoft.WindowsDesktop.App*' } | Sort-Object -Descending | Select-Object -First 1)
$ExeSizeMB = [math]::Round($Exe.Length / 1MB, 1)
$BuildTime = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
$InfoLines = @(
    '茶间 构建信息 (build-info)',
    ('=' * 60),
    ('版本号        : ' + $Version),
    ('构建时间      : ' + $BuildTime + '（本地时间）'),
    ('发布形态      : ' + $PublishForm),
    ('目标 RID      : win-x64'),
    ('.NET SDK      : ' + $SdkVersion),
    ('桌面运行时    : ' + $DesktopRuntime),
    ('主产物        : ' + $Exe.Name + '（' + $ExeSizeMB + ' MB）'),
    ('前端界面      : webview2\app\index.html（React/Vite 构建产物，' + $FrontendFileCount + ' 个文件）'),
    ('完整性校验    : 见同目录 SHA256SUMS.txt'),
    ('各步骤耗时    : ' + ($Script:StepDurations -join ' / '))
)
$InfoLines | Set-Content -LiteralPath (Join-Path $TargetDir 'build-info.txt') -Encoding UTF8

# ---------------------------------------------------------------------------
# 步骤 7 生成 SHA256SUMS.txt：对目标目录全部产物（EXE/README/build-info/webview2 界面文件）递归计算 SHA-256，
# 行格式与 sha256sum 兼容（"<hash>  <相对路径，正斜杠>"），供用户核对完整性（09 §6、§7 杀软误报应对）。
# 说明：批次 4 起产物含 webview2\app\ 子目录，故改为递归收集并输出相对路径（sha256sum -c 可直接校验）。
# ---------------------------------------------------------------------------
$TargetFiles = @(Get-ChildItem -LiteralPath $TargetDir -File -Recurse | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object FullName)
$SumLines = foreach ($f in $TargetFiles) {
    # PowerShell 5.1 基于 .NET Framework，无 Path.GetRelativePath（.NET Core API）；
    # 以“目标目录前缀裁剪”求相对路径（目标目录为本脚本自建，路径前缀必然成立）。
    $rel = $f.FullName.Substring($TargetDir.Length).TrimStart('\', '/').Replace('\', '/')
    $h = Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256
    ('{0}  {1}' -f $h.Hash.ToLowerInvariant(), $rel)
}
# 注意：不能用 Set-Content -Encoding UTF8（PowerShell 5.1 会写 BOM，sha256sum -c 首行会带不可见字符）；
# 同时必须用 LF 换行（CRLF 会让 sha256sum 把 \r 当成文件名一部分）。
[System.IO.File]::WriteAllText(
    (Join-Path $TargetDir 'SHA256SUMS.txt'),
    (($SumLines -join "`n") + "`n"),
    (New-Object System.Text.UTF8Encoding($false)))

# ---------------------------------------------------------------------------
# 发布目录规范自检（09 §10）：目标目录顶层只允许 EXE/README/SHA256SUMS/build-info + webview2 界面目录，
# 不得散落任何 DLL；发现即终止并提示。
# ---------------------------------------------------------------------------
$TargetDlls = @(Get-ChildItem -LiteralPath $TargetDir -Filter '*.dll' -File)
if ($TargetDlls.Count -gt 0) {
    Write-Host ('错误：目标发布目录存在散落 DLL，不符合单文件发布规范：{0}' -f (($TargetDlls | ForEach-Object { $_.Name }) -join ', ')) -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------------------
# 最终汇总：产物清单（文件名+大小）、总耗时、各步耗时，便于归档进构建报告。
# ---------------------------------------------------------------------------
$TotalSw.Stop()
Write-Host ''
Write-Host ('=' * 64) -ForegroundColor Green
Write-Host ('发布完成：v{0}（{1}）' -f $Version, $PublishForm) -ForegroundColor Green
Write-Host ('产物目录：{0}' -f $TargetDir)
Get-ChildItem -LiteralPath $TargetDir -File | Sort-Object Name | ForEach-Object {
    Write-Host ('  {0,-26} {1,12:N1} KB' -f $_.Name, ($_.Length / 1KB))
}
Write-Host ('总耗时：{0:N1} 秒（各步：{1}）' -f $TotalSw.Elapsed.TotalSeconds, ($Script:StepDurations -join ' / '))

# ---------------------------------------------------------------------------
# 步骤 8 GitHub Release 发布（v0.6.3 P2-5，可选）：仅 -GitHubRelease 开关触发。
#   - 仓库从 git remote origin 解析（owner/repo 显式传 gh -R，不依赖脚本工作目录）；
#   - 认证令牌只从环境变量读取（GH_TOKEN 优先，其次 GITHUB_TOKEN），gh 原生识别 GH_TOKEN；
#   - tag v<版本> 已存在 Release 时报错终止（防重复发布，历史 tag 属不可变发布锚点）；
#   - 上传：主 EXE / SHA256SUMS.txt / build-info.txt / ReleaseNotes.md / D1-D24_Audit.md（存在才传）
#           + webview2-app.zip（webview2\app\ 前端界面压缩包——EXE 运行必需同源界面，
#             单发 EXE 会退回占位页，违背"发布包不允许占位页"纪律）；
#   - gh / git 缺失、无令牌、origin 非 GitHub：醒目提示后跳过（本地产物已完成，不算失败）。
# ---------------------------------------------------------------------------
if ($GitHubRelease) {
    $GhCmd = Get-Command gh.exe -ErrorAction SilentlyContinue
    if (-not $GhCmd) {
        Write-Host '提示：未找到 GitHub CLI（gh.exe），跳过 GitHub Release 发布；本地产物已完成。' -ForegroundColor Yellow
        exit 0
    }
    if (-not $env:GH_TOKEN -and -not $env:GITHUB_TOKEN) {
        # 环境变量未设令牌：退而检查 gh 自身认证（keyring 登录，gh auth login）；两者皆无才跳过。
        $PrevEapAuth = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & $GhCmd.Source auth status 2>$null | Out-Null; $authExit = $LASTEXITCODE } finally { $ErrorActionPreference = $PrevEapAuth }
        if ($authExit -ne 0) {
            Write-Host '提示：未设置 GH_TOKEN（或 GITHUB_TOKEN）环境变量，且 gh CLI 未登录（gh auth login）——令牌禁止明文进参数/脚本，跳过 GitHub Release 发布；本地产物已完成。' -ForegroundColor Yellow
            exit 0
        }
    }
    $GitCmd = Get-Command git.exe -ErrorAction SilentlyContinue
    if (-not $GitCmd) {
        Write-Host '提示：未找到 git.exe，无法解析仓库 origin，跳过 GitHub Release 发布；本地产物已完成。' -ForegroundColor Yellow
        exit 0
    }
    $OriginUrl = (& git.exe -C $RepoRoot remote get-url origin 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $OriginUrl -or ($OriginUrl -notmatch 'github\.com[/:]([^/]+)/([^/]+?)(?:\.git)?$')) {
        Write-Host ('提示：origin 非 GitHub 远程（{0}），跳过 GitHub Release 发布；本地产物已完成。' -f $OriginUrl) -ForegroundColor Yellow
        exit 0
    }
    $RepoSlug = ('{0}/{1}' -f $Matches[1], $Matches[2])
    $Tag = 'v' + $Version

    # 前端界面压缩包（webview2\app\ → webview2-app.zip；发布包内已有原始目录，zip 供 Release 附件）
    $FrontendZip = Join-Path $TargetDir 'webview2-app.zip'
    if (Test-Path -LiteralPath $FrontendZip) { Remove-Item -LiteralPath $FrontendZip -Force }
    Compress-Archive -Path (Join-Path $TargetApp '*') -DestinationPath $FrontendZip -Force

    # 附件清单：EXE + 校验和 + 构建信息 + 文档（存在才收）+ 前端 zip
    $Assets = @(
        (Join-Path $TargetDir $Exe.Name),
        (Join-Path $TargetDir 'SHA256SUMS.txt'),
        (Join-Path $TargetDir 'build-info.txt'),
        $FrontendZip
    )
    foreach ($doc in @('ReleaseNotes.md', 'D1-D24_Audit.md')) {
        $docPath = Join-Path $TargetDir $doc
        if (Test-Path -LiteralPath $docPath) { $Assets += $docPath }
    }

    # gh 调用统一降级 ErrorActionPreference：PS 5.1 下原生命令 stderr 重定向会被 EAP=Stop 放大成终止错误。
    $PrevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $GhCmd.Source release view $Tag -R $RepoSlug 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            Write-Host ('错误：GitHub Release {0} 已存在（{1}），禁止重复发布；如需重发请先在 GitHub 上删除该 Release。' -f $Tag, $RepoSlug) -ForegroundColor Red
            exit 1
        }
        $CreateArgs = @('release', 'create', $Tag, '-R', $RepoSlug, '--title', ('茶间 v' + $Version))
        $NotesPath = Join-Path $TargetDir 'ReleaseNotes.md'
        if (Test-Path -LiteralPath $NotesPath) {
            $CreateArgs += @('--notes-file', $NotesPath)
        }
        $CreateArgs += $Assets
        Write-Host ('开始创建 GitHub Release {0}（{1}）并上传 {2} 个附件…' -f $Tag, $RepoSlug, $Assets.Count)
        & $GhCmd.Source @CreateArgs
        if ($LASTEXITCODE -ne 0) {
            Write-Host '错误：gh release create 失败（网络/令牌权限/附件超限等），详见上方输出；本地产物已完成，可直接手工重试。' -ForegroundColor Red
            exit 1
        }
        Write-Host ('GitHub Release {0} 已发布：https://github.com/{1}/releases/tag/{2}' -f $Tag, $RepoSlug, $Tag) -ForegroundColor Green
    } finally {
        $ErrorActionPreference = $PrevEap
    }
}
exit 0
