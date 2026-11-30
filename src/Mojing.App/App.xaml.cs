using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Mojing.App.Modules.Materials;
using Mojing.App.Modules.Search;
using Mojing.App.Modules.PlotBoard;
using Mojing.App.Modules.Settings;
using Mojing.App.Modules.Statistics;
using Mojing.App.Modules.Timeline;
using Mojing.App.Modules.Worldview;
using Mojing.App.Bridge;
using Mojing.App.Modules.WritingDesk;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;
using Mojing.Data.Services;
using Mojing.Data.Storage;

namespace Mojing.App;

/// <summary>
/// 应用组装根（所属 Mojing.App，Architecture/02 §1）。
/// 主要职责：DI 容器装配（数据根/日志/数据层服务/VM/主窗口）、启动诊断行写日志、UI 线程全局异常兜底。
/// 与 Mojing.Data 的关系：全部数据服务按其真实公共构造函数注册，业务只经接口/实现类构造注入。
/// </summary>
public partial class App : Application
{
    /// <summary>全局服务容器（少量非构造注入场景使用；业务依赖一律走构造注入，不在页面取静态容器）。</summary>
    public static IServiceProvider Services => _services ?? throw new InvalidOperationException("应用尚未完成启动装配。");

    private static ServiceProvider? _services;

    /// <summary>启动：装配 DI → 写启动诊断行 → 显示主窗口 → 挂接 UI 线程异常兜底。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();

        // ---- 启动诊断行（Architecture/01 §5：版本/数据根/便携模式判定结果，落数据根 logs/app-*.log）----
        var paths = _services.GetRequiredService<AppPaths>();
        var log = _services.GetRequiredService<ILogWriter>();
        log.Info("App", $"应用启动：版本 v{GetAppVersion()}，数据根={paths.DataRoot}，数据根判定={DescribeRootMode()}");

        // ---- 主题装载（UX/02 §5：ui.theme = light/dark，主窗口创建前换令牌字典避免首帧闪色）----
        // ui.theme 改存数据根 settings.json 全局键（AppPaths.GetGlobalSetting）：项目库未打开时同样可读，
        // 修复原先随项目库 Preference 存储、启动阶段必读失败回退浅色的缺陷（遗留待办·GUI 验收轮）。
        // ThemeManager.Apply 在此消费全局值完成启动换肤；运行期热切换见设置页（ApplyWithWindowRefresh）。
        try
        {
            var theme = AppPaths.GetGlobalSetting("ui.theme"); // 全局键读取（失败/缺失返回 null，不阻断启动）
            ThemeManager.Apply(theme ?? ThemeManager.Light);
            log.Info("App", $"主题装载完成：{ThemeManager.CurrentTheme}");
        }
        catch (Exception ex)
        {
            ThemeManager.Apply(ThemeManager.Light); // 全局设置不可读（防御兜底）：回退浅色，不阻断启动
            log.Info("App", "启动读取主题偏好失败（按浅色处理）：" + ex.Message);
        }

        // ---- 主窗口：v0.6.0 默认走 WebView2 宿主 HostWindow（AD-076）；启动参数 --legacy 回退旧版 MainWindow ----
        var useLegacy = HasLegacyArg(e.Args);
        var mainWindow = useLegacy
            ? (Window)_services.GetRequiredService<MainWindow>()
            : (Window)_services.GetRequiredService<HostWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
        log.Info("App", useLegacy
            ? "启动模式：旧版 WPF 壳（--legacy 回退）"
            : "启动模式：WebView2 宿主（React 前端 + JS Bridge）");

        // UI 线程未处理异常兜底：先写日志再中文提示（MojingException 展示 UserMessage），保持会话可用
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        // 后台任务未观察异常兜底：Task 内抛出且无人 await 的异常在此收口（Architecture/06 §3 三件套之二）
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        // 非 UI 线程未处理异常兜底：最后防线，记录后尽力优雅退出（Architecture/06 §3 三件套之三）
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
    }

    /// <summary>
    /// DI 装配表：全部按 Mojing.Data 真实公共构造函数注册（Architecture/03 §3 跨模块只经契约）。
    /// </summary>
    private static void ConfigureServices(IServiceCollection services)
    {
        // 数据根：无参构造 = 按优先级解析（settings.json 显式 > 便携 exe 旁 data/ > 默认根），构造即创建目录骨架
        services.AddSingleton<AppPaths>();

        // 诊断件：FileLogWriter/FilePerfProbe 的真实构造函数只收日志目录（Mojing.Core.Diagnostics）
        services.AddSingleton<ILogWriter>(sp => new FileLogWriter(sp.GetRequiredService<AppPaths>().LogsRoot));
        services.AddSingleton<IPerfProbe>(sp => new FilePerfProbe(sp.GetRequiredService<AppPaths>().LogsRoot));

        // 项目生命周期服务：ProjectService(AppPaths, ILogWriter)；同时充当 IProjectDbProvider/IProjectSessionController（数据层内部契约）
        services.AddSingleton<ProjectService>();

        // 数据层内部契约映射：卷章/章节文档服务按真实构造函数经 IProjectDbProvider 取当前库（未打开时服务自身转译异常）
        services.AddSingleton<IProjectDbProvider>(sp => sp.GetRequiredService<ProjectService>());

        // 契约映射：跨模块只经接口（Architecture/03 §3）——VM 消费 IProjectService；
        // 随身三服务同样按其 Core 契约暴露，供后续模块构造注入（与实现类同一单例实例）
        services.AddSingleton<IProjectService>(sp => sp.GetRequiredService<ProjectService>());
        services.AddSingleton<IPreferenceService>(sp => sp.GetRequiredService<PreferenceService>());
        services.AddSingleton<IBackupService>(sp => sp.GetRequiredService<BackupService>());
        services.AddSingleton<IOperationLogService>(sp => sp.GetRequiredService<OperationLogService>());

        // ProjectService 随身子服务按真实构造函数登记：均以 ProjectService 作为 IProjectDbProvider，
        // 与 ProjectService 内部自建的实例共享同一数据库门面（两份实例同源同库，语义等价）
        services.AddSingleton<PreferenceService>(sp =>
            new PreferenceService(sp.GetRequiredService<ProjectService>()));
        services.AddSingleton<OperationLogService>(sp =>
            new OperationLogService(sp.GetRequiredService<ProjectService>(), sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<BackupService>(sp => new BackupService(
            sp.GetRequiredService<ProjectService>(),       // IProjectDbProvider（当前项目库）
            sp.GetRequiredService<AppPaths>(),             // 数据根（tmp/ 定位）
            sp.GetRequiredService<OperationLogService>(),  // 操作日志
            sp.GetRequiredService<ILogWriter>(),
            sp.GetRequiredService<ProjectService>()));     // IProjectSessionController（覆盖恢复前释放句柄）

        // 对话框服务（窗口开合编排收敛口，VM 只依赖接口）
        services.AddSingleton<IDialogService, DialogService>();

        // 写作台数据服务（Mojing.Data 真实构造函数：IProjectDbProvider + 操作日志 + 应用日志）
        services.AddSingleton<IChapterTreeService>(sp => new ChapterTreeService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<IChapterDocumentService>(sp => new ChapterDocumentService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<ILogWriter>()));
        // 稿件导出（M3 收尾）：ExportService(IProjectDbProvider, IOperationLogService)，写作台导出对话框消费
        services.AddSingleton<IExportService>(sp => new ExportService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>()));

        // 素材域服务（M3）：解析注册表 + 素材库/导入队列/摘录服务（均按 Mojing.Data 真实构造函数注册，
        // 以 IProjectDbProvider 取当前库；WPF 剪贴板 STA 取值实现由 App 层提供——Core/Data 禁引 WPF）
        services.AddSingleton<IParserRegistry, Mojing.Parsing.ParserRegistry>();
        services.AddSingleton<IClipboardSource, WpfClipboardSource>();
        services.AddSingleton<IMaterialService>(sp => new MaterialService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IParserRegistry>()));
        services.AddSingleton<IMaterialImportService>(sp => new MaterialImportService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IMaterialService>(),
            sp.GetRequiredService<IParserRegistry>(),
            sp.GetRequiredService<IClipboardSource>()));
        services.AddSingleton<IMaterialExcerptService>(sp => new MaterialExcerptService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IMaterialService>(),
            sp.GetRequiredService<IClipboardSource>()));

        // 时间线/剧情规划/伏笔/写作统计（M6/M7/M8）：Mojing.Data 真实构造函数——
        // Timeline/PlotBoard/Foreshadow = (IProjectDbProvider, IOperationLogService, ILogWriter)；
        // WritingStats = (IProjectDbProvider, ILogWriter)；词条域（AssetService 供 EntryService 依赖）
        services.AddSingleton<IAssetService>(sp => new AssetService(sp.GetRequiredService<IProjectDbProvider>()));
        services.AddSingleton<IEntryService>(sp => new EntryService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<IAssetService>()));
        services.AddSingleton<ITimelineService>(sp => new TimelineService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<IPlotBoardService>(sp => new PlotBoardService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<IForeshadowService>(sp => new ForeshadowService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>(),
            sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<IWritingStatsService>(sp => new WritingStatsService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<ILogWriter>()));

        // 全局搜索聚合（M11）与批注五级修复（Modules/02 §6）：Mojing.Data 真实构造函数——
        // GlobalSearchService = (IProjectDbProvider, IMaterialService)；
        // AnnotationRepairService = (IProjectDbProvider, IOperationLogService)
        services.AddSingleton<IGlobalSearchService>(sp => new Mojing.Data.Search.GlobalSearchService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IMaterialService>()));
        services.AddSingleton<IAnnotationRepairService>(sp => new AnnotationRepairService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IOperationLogService>()));

        // 设定库域服务（M4，Agent06）：Aho-Corasick 匹配器 + 提及扫描 + 词条一致性检查（Mojing.Data 真实构造函数；
        // MentionScanService 构造即注册 ChapterSaved/EntriesChanged 订阅，弱引用信使）
        services.AddSingleton<IMentionMatcher, Mojing.Data.Services.MentionMatcher>();
        services.AddSingleton<IMentionScanService>(sp => new MentionScanService(
            sp.GetRequiredService<IProjectDbProvider>(),
            sp.GetRequiredService<IMentionMatcher>(),
            sp.GetRequiredService<ILogWriter>()));
        services.AddSingleton<IEntryConsistencyService>(sp => new EntryConsistencyService(
            sp.GetRequiredService<IProjectDbProvider>()));

        // 视图模型与主窗口：需要壳层引用的 VM 在壳层构造时回填，避免 DI 循环
        services.AddSingleton<WorkbenchViewModel>();
        services.AddSingleton<WritingDeskViewModel>();
        services.AddSingleton<VersionHistoryViewModel>();
        services.AddSingleton<MaterialsViewModel>();
        services.AddSingleton<WorldviewViewModel>();
        services.AddSingleton<RelationshipGraphViewModel>();
        services.AddSingleton<ConsistencyPanelViewModel>();
        services.AddSingleton<EntryQuickPanelViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<DataManagementViewModel>();
        services.AddSingleton<TimelineViewModel>();
        services.AddSingleton<PlotBoardViewModel>();
        services.AddSingleton<StatisticsViewModel>();
        services.AddSingleton<GlobalSearchViewModel>();
        services.AddSingleton<MainWindowViewModel>(sp =>
        {
            var workbench = sp.GetRequiredService<WorkbenchViewModel>();
            var shell = new MainWindowViewModel(
                workbench,
                sp.GetRequiredService<WritingDeskViewModel>(),
                sp.GetRequiredService<VersionHistoryViewModel>(),
                sp.GetRequiredService<MaterialsViewModel>(),
                sp.GetRequiredService<WorldviewViewModel>(),
                sp.GetRequiredService<SettingsViewModel>(),
                sp.GetRequiredService<DataManagementViewModel>(),
                sp.GetRequiredService<TimelineViewModel>(),
                sp.GetRequiredService<PlotBoardViewModel>(),
                sp.GetRequiredService<StatisticsViewModel>(),
                sp.GetRequiredService<GlobalSearchViewModel>(),
                sp.GetRequiredService<IWritingStatsService>(), // v2 状态栏"写作目标进度"取数（构造注入，与统计页同先例）
                sp.GetRequiredService<IPreferenceService>(),   // v2 壳层布局记忆（ui.nav_collapsed / ui.right_panel_expanded）
                sp.GetRequiredService<ILogWriter>());
            workbench.SetShell(shell); // 组装根一次性建立壳↔各功能页关联
            shell.AttachPageShells();  // 素材中心/设定库/数据管理/时间线/剧情板/统计页回填壳层引用（Toast/项目上下文依赖）
            // 写作台右面板"人物"页签（Agent06 M4，Modules/04 §8.2）：速查面板回填 + 壳层引用（Toast/跳设定库依赖）
            var quickPanel = sp.GetRequiredService<EntryQuickPanelViewModel>();
            quickPanel.SetShell(shell);
            sp.GetRequiredService<WritingDeskViewModel>().AttachEntryPanel(quickPanel);
            return shell;
        });
        services.AddSingleton<MainWindow>(); // 构造函数注入 MainWindowViewModel

        // ---- v0.6.0 JS Bridge（AD-076/078）：白名单门面 + WebMessage 分发器 + WebView2 宿主初始化器 ----
        // BridgeApi：九域白名单方法实现（转发 Core 服务）；BridgeDispatcher：{id,method,params} 分发与异常转译；
        // BridgeHost：虚拟主机映射/导航管控/WebMessage 回路；HostWindow：WebView2 宿主窗口（默认主窗口）。
        services.AddSingleton<IBridgeApi, BridgeApi>();
        services.AddSingleton<BridgeDispatcher>();
        services.AddSingleton<BridgeHost>();
        // 事件推送桥（批次 2）：订阅 Core 既有 WeakReferenceMessenger 广播 → PushEvent 推 React（事件通道）
        services.AddSingleton<BridgeEventPusher>();
        // 写作台视图 DI 单例（批次 2 路由级混合架构）：HostWindow 原生层挂载；
        // DataContext 由 HostWindow 指派 WritingDeskViewModel 单例（legacy MainWindow 的 DataTemplate 不受影响）
        services.AddSingleton<WritingDeskView>();
        services.AddSingleton<HostWindow>();
    }

    /// <summary>识别旧版回退启动参数：任一参数等于 --legacy（忽略大小写）即走旧 MainWindow。</summary>
    private static bool HasLegacyArg(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--legacy", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>取展示用版本号（Directory.Build.props 单一来源，前三段）。</summary>
    private static string GetAppVersion()
        => typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// 复述数据根判定结果（仅诊断展示；判定逻辑唯一权威在 AppPaths.ResolveDefaultRoot，此处只读不写）。
    /// </summary>
    private static string DescribeRootMode()
    {
        var resolved = AppPaths.ResolveDefaultRoot();
        var portable = Path.Combine(AppContext.BaseDirectory, "data");
        var defaultRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaJian");
        if (string.Equals(resolved, portable, StringComparison.OrdinalIgnoreCase))
        {
            return "便携模式（exe 旁 data/）";
        }
        if (string.Equals(resolved, defaultRoot, StringComparison.OrdinalIgnoreCase))
        {
            return "默认根";
        }
        return "用户显式设置（settings.json dataRoot）";
    }

    /// <summary>
    /// UI 线程未处理异常兜底（Architecture/06）：完整异常链写日志 → 中文提示。
    /// MojingException 展示 UserMessage；其余异常给通用话术并指路日志。
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            // 全部未处理异常先落日志（FileLogWriter 展开内层异常链），供 D 审查与用户反馈排查
            _services?.GetService<ILogWriter>()?.Error("App", "UI 线程未处理异常", e.Exception);

            var message = e.Exception is MojingException moj
                ? moj.UserMessage // 业务异常：直接展示中文用户话术（UserMessage 契约）
                : "发生未预期的错误，本次操作已取消。详情已写入数据目录 logs/ 下的应用日志。";
            MessageBox.Show(message, "茶间", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true; // 阻断崩溃，保持会话可用
        }
        catch
        {
            e.Handled = false; // 兜底本身失败则交还系统默认处理
        }
    }

    /// <summary>后台任务未观察异常兜底：只记日志（进程此时通常仍健康；终结器触发时机不定，不弹窗打扰）。</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _services?.GetService<ILogWriter>()?.Error("App", "后台任务未观察异常", e.Exception);
        e.SetObserved(); // 标记已观察，避免按未处理异常升级进程崩溃
    }

    /// <summary>非 UI 线程未处理异常兜底：这是进程级最后防线，只做日志留证（e.IsTerminating 时无法阻止退出）。</summary>
    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        _services?.GetService<ILogWriter>()?.Error("App",
            $"非 UI 线程未处理异常（IsTerminating={e.IsTerminating}）", e.ExceptionObject as Exception);
    }

    /// <summary>退出前关闭当前项目连接（释放 -wal/-shm 句柄）；清理失败不阻断进程结束。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _services?.GetRequiredService<ProjectService>()
                .CloseAsync(CancellationToken.None).GetAwaiter().GetResult(); // 同步等待释放，确保句柄落地
        }
        catch (Exception ex)
        {
            // 退出清理失败不阻断退出，但必须留证（F-7 修复：原静默 catch 违反 Architecture/06 禁止静默吞异常）
            try { _services?.GetService<ILogWriter>()?.Warn("App", "退出时关闭项目连接失败", ex); } catch { /* 日志系统自身失败只能放弃 */ }
        }
        _services?.Dispose();
        base.OnExit(e);
    }
}
