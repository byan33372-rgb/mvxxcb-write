using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Messages;
using Mojing.App.Modules.Materials;
using Mojing.App.Modules.PlotBoard;
using Mojing.App.Modules.Search;
using Mojing.App.Modules.Settings;
using Mojing.App.Modules.Statistics;
using Mojing.App.Modules.Timeline;
using Mojing.App.Modules.Worldview;
using Mojing.App.Modules.WritingDesk;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.ViewModels;

/// <summary>Toast 级别（UX/06 §2.3）：Info=accent 左条 / Warning=warning 左条 / Error=error 左条。</summary>
public enum ToastLevel
{
    /// <summary>常规反馈（成功提示等）。</summary>
    Info,

    /// <summary>提醒（删除完成、可自愈告警）。</summary>
    Warning,

    /// <summary>失败（操作失败，需用户决策）。</summary>
    Error,
}

/// <summary>
/// 一级导航条目（UX/01 §2 固定 8 项，顺序即导航序；Title 同时作为面包屑二级）。
/// Glyph = Segoe MDL2 Assets 图标字形（v2 视觉基座：左侧导航统一矢量线性图标；
/// 全部取本机默认安装的 MDL2 常用字形，缺失字形会渲染为方框，故不取冷门码位）。
/// </summary>
public sealed record NavItemViewModel(string Title, string Glyph, string PageDescription);

/// <summary>
/// 面包屑条目（UX/01 §6）：末级纯文本不可点击，其余各级可点击（点击 = 重新进入该层级）。
/// </summary>
public sealed class BreadcrumbItemViewModel
{
    /// <param name="title">显示文本。</param>
    /// <param name="isLink">是否可点击（可点击项渲染为链接样式按钮）。</param>
    /// <param name="isLast">是否末级（末级无分隔符）。</param>
    /// <param name="clickCommand">点击命令（由壳层注入，如返回工作台）。</param>
    public BreadcrumbItemViewModel(string title, bool isLink, bool isLast, System.Windows.Input.ICommand? clickCommand = null)
    {
        Title = title;
        IsLink = isLink;
        IsLast = isLast;
        ClickCommand = clickCommand;
    }

    /// <summary>显示文本。</summary>
    public string Title { get; }

    /// <summary>是否可点击。</summary>
    public bool IsLink { get; }

    /// <summary>是否末级。</summary>
    public bool IsLast { get; }

    /// <summary>点击命令（仅 IsLink=true 时有效）。</summary>
    public System.Windows.Input.ICommand? ClickCommand { get; }

    /// <summary>不可点击项渲染为纯文本。</summary>
    public bool IsPlainText => !IsLink;

    /// <summary>分隔符"/"仅出现在非末级条目之后（UX/01 §6）。</summary>
    public bool ShowSeparator => !IsLast;
}

/// <summary>
/// "模块建设中"占位页 VM：仅承载展示文案，无业务状态；是未交付模块真实导航行为的落点页。
/// </summary>
public sealed class PlaceholderViewModel : ObservableObject
{
    /// <param name="title">一级功能名（页面标题/面包屑末级）。</param>
    /// <param name="description">模块定位说明（取自 UX/01 §2 各模块定位）。</param>
    public PlaceholderViewModel(string title, string description)
    {
        Title = title;
        Description = description;
    }

    /// <summary>一级功能名。</summary>
    public string Title { get; }

    /// <summary>模块定位说明。</summary>
    public string Description { get; }

    /// <summary>占位页性质说明（固定文案，不属于任何业务状态）。</summary>
    public string Note => "该模块正在建设中，当前版本提供导航占位；请先在『工作台』打开或新建项目。";
}

/// <summary>
/// 主窗口壳 VM（所属 Mojing.App，A03 壳归属）。
/// 职责：一级导航切换与页面装配、面包屑装配、项目上下文（顶栏/状态栏）持有、右辅助面板折叠、Toast 呈现。
/// 边界：不含项目生命周期等业务逻辑——全部经 IProjectService（Mojing.Data）由 WorkbenchViewModel 编排；
/// 壳层 VM 与工作台 VM 的关联由组装根（App.xaml.cs）回填，避免 DI 循环。
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    /// <summary>Toast 自动消退时长（UX/06 Toast 3s 无操作淡出精神；呈现层计时，非业务逻辑）。</summary>
    private static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(3);

    private readonly WorkbenchViewModel _workbench;             // 工作台单例页：导航切回不重建，保留列表加载状态
    private readonly WritingDeskViewModel _writingDesk;         // 写作台单例页：编辑器/树/自动保存状态跨导航保留
    private readonly VersionHistoryViewModel _versionHistory;   // 版本历史子页（从写作台工具条进入）
    private readonly MaterialsViewModel _materials;             // 素材中心单例页（M3 素材参考一级导航真实页）
    private readonly WorldviewViewModel _worldview;             // 设定库单例页（M4 设定库一级导航真实页，Agent06）
    private readonly SettingsViewModel _settings;               // 软件设置单例页（顶栏独立承载区，UX/01 §3）
    private readonly DataManagementViewModel _dataManagement;   // 项目数据管理单例页（顶栏独立承载区入口）
    private readonly TimelineViewModel _timeline;               // 时间线单例页（M6 时间线一级导航真实页）
    private readonly PlotBoardViewModel _plotBoard;             // 剧情规划单例页（M7 剧情板一级导航真实页）
    private readonly StatisticsViewModel _statistics;           // 统计与进度单例页（M8 统计一级导航真实页）
    private readonly GlobalSearchViewModel _globalSearch;       // 全局搜索单例页（M11：Ctrl+Shift+F/顶栏入口，跳转不销毁，Modules/11 §4）
    private readonly IWritingStatsService _stats;               // 写作统计服务（状态栏"写作目标进度"取数；v2 视觉基座新增）
    private readonly IPreferenceService _preferences;           // 项目偏好（壳层布局记忆 ui.* 键；未打开项目时读写会被契约拒绝，静默降级）
    private readonly DispatcherTimer _toastTimer;               // Toast 消退计时器（UI 线程）

    /// <summary>壳层布局记忆键：左导航折叠（true=折叠为图标条；沿 ui.* 键规范）。</summary>
    private const string PrefKeyNavCollapsed = "ui.nav_collapsed";

    /// <summary>壳层布局记忆键：右辅助面板展开（true=展开；与写作台页内部面板的 ui.right_collapsed 键互不相干）。</summary>
    private const string PrefKeyRightExpanded = "ui.right_panel_expanded";

    /// <summary>响应断点：窗口宽度 ≥1280 三栏全显；低于此值右面板自动折叠（AD-071 任务四）。</summary>
    public const double RightPanelBreakpoint = 1280;

    /// <summary>响应断点：窗口宽度 ≥1100 左导航保持文字档；低于此值折叠为图标条（AD-071 任务四）。</summary>
    public const double NavBreakpoint = 1100;

    /// <param name="workbench">工作台页 VM（单例）。</param>
    /// <param name="writingDesk">写作台页 VM（单例）。</param>
    /// <param name="versionHistory">版本历史页 VM（单例）。</param>
    /// <param name="materials">素材中心页 VM（单例）。</param>
    /// <param name="worldview">设定库页 VM（单例）。</param>
    /// <param name="settings">软件设置页 VM（单例）。</param>
    /// <param name="dataManagement">项目数据管理页 VM（单例）。</param>
    /// <param name="timeline">时间线页 VM（单例）。</param>
    /// <param name="plotBoard">剧情规划页 VM（单例）。</param>
    /// <param name="statistics">统计与进度页 VM（单例）。</param>
    /// <param name="globalSearch">全局搜索页 VM（单例；跳转不销毁，返回恢复查询状态，Modules/11 §4）。</param>
    /// <param name="stats">写作统计服务（状态栏写作目标进度取数；构造注入先例与统计页同法）。</param>
    /// <param name="preferences">项目偏好服务（壳层布局记忆；未打开项目时静默降级）。</param>
    /// <param name="log">应用日志器（导航等关键动作留痕）。</param>
    public MainWindowViewModel(
        WorkbenchViewModel workbench,
        WritingDeskViewModel writingDesk,
        VersionHistoryViewModel versionHistory,
        MaterialsViewModel materials,
        WorldviewViewModel worldview,
        SettingsViewModel settings,
        DataManagementViewModel dataManagement,
        TimelineViewModel timeline,
        PlotBoardViewModel plotBoard,
        StatisticsViewModel statistics,
        GlobalSearchViewModel globalSearch,
        IWritingStatsService stats,
        IPreferenceService preferences,
        ILogWriter log)
    {
        _workbench = workbench;
        _writingDesk = writingDesk;
        _versionHistory = versionHistory;
        _materials = materials;
        _worldview = worldview;
        _settings = settings;
        _dataManagement = dataManagement;
        _timeline = timeline;
        _plotBoard = plotBoard;
        _statistics = statistics;
        _globalSearch = globalSearch;
        _stats = stats;
        _preferences = preferences;
        _log = log;

        // 组装关联：写作台/版本历史挂接壳层（状态栏/Toast/导航依赖）；恢复前置钩子由写作台回填
        _writingDesk.SetShell(this);
        _versionHistory.SetShell(this);
        _writingDesk.ConfigureVersionHistory(_versionHistory);
        _globalSearch.SetShell(this); // 全局搜索页回填壳层（跳转路由/项目上下文跟随，Modules/11 §4）

        // v2 状态栏：章节标题/光标行列由写作台 VM 持有（Modules/ 不动），壳层经 PropertyChanged 转发到状态栏
        _writingDesk.PropertyChanged += OnWritingDeskPropertyChanged;

        // v2 写作目标进度：保存事务 COMMIT 后广播 StatsChangedMessage → 状态栏重取当日进度（无定时轮询，与统计页同策略）；
        // 广播线程不保证是 UI 线程（保存事务可能经后台任务触发），统一切回 UI 线程再动可观察属性
        WeakReferenceMessenger.Default.Register<StatsChangedMessage>(this, static (recipient, message) =>
        {
            var vm = (MainWindowViewModel)recipient; // message 只传统计日，进度统一重取
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _ = vm.RefreshGoalProgressAsync();
            }
            else
            {
                app.Dispatcher.BeginInvoke(() => _ = vm.RefreshGoalProgressAsync());
            }
        });

        // UX/01 §2：一级导航固定 8 项；PageDescription 为模块定位文案（占位页复用，禁止另写一套）；
        // 导航视觉锚点=标题首字（AD-074：PUA 图标字体本机渲染为缺字方框，弃用字形方案）
        NavItems = new ObservableCollection<NavItemViewModel>
        {
            new("工作台", "\uE80F", "项目入口与总览：新建、打开、最近项目与项目删除。"),   // E80F Home（项目入口）
            new("写作台", "\uE70F", "正文创作主战场：纸张基调编辑区与章节管理。"),         // E70F Edit（正文编辑）
            new("批注", "\uE90B", "批注全量管理与回收：全部 / 未解决 / 已解决筛选。"),     // E90B Comment（批注留言）
            new("素材参考", "\uE8B7", "素材、摘录与导入管理。"),                            // E8B7 Folder（素材库）
            new("设定库", "\uE716", "六类词条与关系图管理。"),                              // E716 People（人物/世界设定）
            new("时间线", "\uE787", "事件与故事线泳道。"),                                  // E787 Calendar（时序）
            new("剧情规划", "\uE71D", "卡片看板与伏笔管理。"),                              // E71D AllApps（看板瓦片）
            new("统计与进度", "\uE9D2", "写作统计、写作目标与一致性检查。"),                // E9D2 AreaChart（统计图）
        };
        Breadcrumbs = new ObservableCollection<BreadcrumbItemViewModel>();

        _toastTimer = new DispatcherTimer { Interval = ToastDuration };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastVisible = false; // 计时到点隐藏 Toast
        };

        SelectedNav = NavItems[0]; // 启动默认进入工作台（项目向导承载页，UX/03 §2 初始态）

        // 壳层布局记忆异步恢复（Preference 属项目库表，未打开项目时读取被契约拒绝 → 静默沿用默认）
        _ = LoadShellLayoutPreferenceAsync();
    }

    /// <summary>应用日志器（导航/上下文变化留痕）。</summary>
    private readonly ILogWriter _log;

    /// <summary>一级导航 8 项（固定顺序）。</summary>
    public ObservableCollection<NavItemViewModel> NavItems { get; }

    /// <summary>面包屑集合（每次导航重建，UX/01 §6）。</summary>
    public ObservableCollection<BreadcrumbItemViewModel> Breadcrumbs { get; }

    /// <summary>当前选中的一级导航（与左侧 ListBox 双向同步）。</summary>
    [ObservableProperty]
    private NavItemViewModel? _selectedNav;

    /// <summary>中央工作区当前页（VM 实例，经隐式 DataTemplate 装配为视图）。</summary>
    [ObservableProperty]
    private ObservableObject? _currentPage;

    /// <summary>当前项目名（未打开时显示占位文案；顶栏/状态栏/面包屑共用）。</summary>
    [ObservableProperty]
    private string _currentProjectName = "未打开项目";

    /// <summary>保存状态（写作台保存状态机回填；未打开项目为"—"）。</summary>
    [ObservableProperty]
    private string _saveStatusText = "—";

    /// <summary>字数（写作台统计接入后更新，未打开项目为"—"）。</summary>
    [ObservableProperty]
    private string _wordCountText = "—";

    /// <summary>状态栏当前章节标题（写作台 CurrentChapterTitle 经 PropertyChanged 转发；v2 新增）。</summary>
    [ObservableProperty]
    private string _currentChapterText = "—";

    /// <summary>状态栏光标行列（写作台 CursorInfoText 经 PropertyChanged 转发；v2 新增）。</summary>
    [ObservableProperty]
    private string _cursorInfoText = "—";

    /// <summary>状态栏写作目标进度百分比 0..100（当日净字数 ÷ 每日目标；未设置每日目标时回退全书进度；v2 新增）。</summary>
    [ObservableProperty]
    private double _goalProgressPercent;

    /// <summary>状态栏写作目标进度文案（"今日 X / 每日 Y 字"或回退说明；v2 新增）。</summary>
    [ObservableProperty]
    private string _goalProgressText = "未设置";

    /// <summary>左导航是否展开（false = 折叠为 64px 图标条；响应断点与用户开关共同决定，v2 新增）。</summary>
    [ObservableProperty]
    private bool _isNavExpanded = true;

    /// <summary>左导航列宽（展开 200px / 收起 64px，v2 新增）。</summary>
    [ObservableProperty]
    private System.Windows.GridLength _navColumnWidth = new(200);

    /// <summary>右侧辅助面板展开宽度（展开 280px / 折叠 0，UX/01 §11）。</summary>
    [ObservableProperty]
    private System.Windows.GridLength _rightPanelWidth = new(0);

    /// <summary>右侧辅助面板是否展开（默认折叠，UX/01 §1）。</summary>
    [ObservableProperty]
    private bool _rightPanelExpanded;

    /// <summary>右侧辅助面板说明文字（随页面变化；本阶段为占位说明）。</summary>
    [ObservableProperty]
    private string _rightPanelText = "辅助面板内容随页面变化；对应模块交付后在此展示。";

    /// <summary>折叠开关条箭头（MDL2 ChevronLeft/ChevronRight，随展开态翻转）。</summary>
    [ObservableProperty]
    private string _rightPanelGlyph = "\uE76B";

    /// <summary>用户期望的左导航展开态（Preference 记忆值；响应断点只做运行期约束不覆盖记忆）。</summary>
    private bool _desiredNavExpanded = true;

    /// <summary>用户期望的右面板展开态（Preference 记忆值；响应断点只做运行期约束不覆盖记忆）。</summary>
    private bool _desiredRightExpanded;

    /// <summary>最近一次应用响应规则时的窗口宽度（首次切换开关前未知断点归属，默认 0 = 视为窄窗）。</summary>
    private double _lastAppliedWidth;

    /// <summary>布局记忆恢复互斥（恢复期间开关面板不回写 Preference，避免把默认值写成记忆值）。</summary>
    private bool _suppressLayoutWrite;

    /// <summary>Toast 文本。</summary>
    [ObservableProperty]
    private string _toastText = "";

    /// <summary>Toast 是否可见（3s 后自动隐藏）。</summary>
    [ObservableProperty]
    private bool _toastVisible;

    /// <summary>Toast 左条颜色（由 ShowToast 按级别查设计令牌画刷）。</summary>
    [ObservableProperty]
    private Brush _toastBrush = Brushes.Transparent;

    /// <summary>顶栏当前项目显示文本（书名号包裹；规避 ContentStringFormat 对字符串内容不生效的坑）。</summary>
    public string CurrentProjectDisplay => $"《{CurrentProjectName}》";

    /// <summary>状态栏右侧版本号（Directory.Build.props 单一来源）。</summary>
    public string AppVersionText
        => "v" + (typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>导航项变化 → 装配对应页面并重建面包屑。</summary>
    partial void OnSelectedNavChanged(NavItemViewModel? value)
    {
        if (value is not null)
        {
            ShowPage(value);
        }
    }

    /// <summary>项目名变化 → 同步顶栏书名号显示。</summary>
    partial void OnCurrentProjectNameChanged(string value) => OnPropertyChanged(nameof(CurrentProjectDisplay));

    /// <summary>
    /// 写作台 VM 属性变化 → 转发章节标题/光标行列到状态栏（v2 状态栏六段规格；Modules/ 不动，壳层单向观察）。
    /// </summary>
    private void OnWritingDeskPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WritingDeskViewModel.CurrentChapterTitle):
                CurrentChapterText = string.IsNullOrEmpty(_writingDesk.CurrentChapterTitle) ? "—" : _writingDesk.CurrentChapterTitle;
                break;
            case nameof(WritingDeskViewModel.CursorInfoText):
                CursorInfoText = string.IsNullOrEmpty(_writingDesk.CursorInfoText) ? "—" : _writingDesk.CursorInfoText;
                break;
        }
    }

    /// <summary>
    /// 刷新状态栏"写作目标进度"（v2 新增）：优先口径 = 当日净字数 ÷ 每日目标（GetGoalAsync + GetDailyAsync 今日区间）；
    /// 每日目标未设置（0）时回退展示全书完成百分比（GetProgressAsync 口径），保证状态栏不空缺。
    /// 未打开项目时数据服务按契约抛 MojingException → 归零不报错（布局记忆/统计非阻断性信息）。
    /// </summary>
    private async Task RefreshGoalProgressAsync()
    {
        try
        {
            var goal = await _stats.GetGoalAsync(CancellationToken.None);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var daily = await _stats.GetDailyAsync(new DateRange(today, today), CancellationToken.None);
            var todayNet = daily.Days.Count > 0 ? daily.Days[0].WordsNet : 0;
            if (goal.DailyTargetWords > 0)
            {
                var percent = Math.Round(todayNet * 100.0 / goal.DailyTargetWords);
                GoalProgressPercent = Math.Clamp(percent, 0, 100);
                GoalProgressText = $"{todayNet:N0} / {goal.DailyTargetWords:N0} 字";
            }
            else
            {
                // 每日目标未设置：回退全书进度（GetProgressAsync），文案注明口径避免误读
                var progress = await _stats.GetProgressAsync(CancellationToken.None);
                GoalProgressPercent = Math.Clamp(Math.Round(progress.ProgressPercent), 0, 100);
                GoalProgressText = $"全书 {progress.ProgressPercent:F0}%（未设每日目标）";
            }
        }
        catch (MojingException)
        {
            GoalProgressPercent = 0;
            GoalProgressText = "未设置"; // 未打开项目：统计服务契约性拒绝，静默归位
        }
        catch (Exception ex)
        {
            _log.Warn("Shell", "刷新写作目标进度失败（状态栏保持原值）", ex);
        }
    }

    /// <summary>
    /// 应用窗口响应规则（AD-071 任务四；MainWindow.xaml.cs 在 SizeChanged/Loaded 时按 ActualWidth 调入）：
    /// 宽 ≥1280 三栏全显；&lt;1280 右面板自动折叠；&lt;1100 左导航折叠为图标条。
    /// 用户期望态（Preference 记忆）只受开关命令改写，断点规则仅作运行期约束——窗口拉回宽后自动还原期望态。
    /// </summary>
    /// <param name="width">当前窗口宽度（DIP）。</param>
    public void ApplyResponsiveLayout(double width)
    {
        _lastAppliedWidth = width;
        ApplyLayoutState();
    }

    /// <summary>导航折叠开关的水平对齐（展开=左对齐，收起=居中；顶栏壳层绑定用）。</summary>
    public System.Windows.HorizontalAlignment NavToggleAlignment
        => IsNavExpanded ? System.Windows.HorizontalAlignment.Left : System.Windows.HorizontalAlignment.Center;

    /// <summary>按"用户期望态 + 当前宽度断点"推导实际布局（推断收敛在单点，开关与响应共用）。</summary>
    private void ApplyLayoutState()
    {
        var navExpanded = _desiredNavExpanded && _lastAppliedWidth >= NavBreakpoint;
        if (IsNavExpanded != navExpanded)
        {
            IsNavExpanded = navExpanded;
            NavColumnWidth = navExpanded ? new System.Windows.GridLength(200) : new System.Windows.GridLength(64);
            OnPropertyChanged(nameof(NavToggleAlignment));
        }
        var rightExpanded = _desiredRightExpanded && _lastAppliedWidth >= RightPanelBreakpoint;
        if (RightPanelExpanded != rightExpanded)
        {
            RightPanelExpanded = rightExpanded;
            RightPanelWidth = rightExpanded ? new System.Windows.GridLength(280) : new System.Windows.GridLength(0);
            RightPanelGlyph = rightExpanded ? "\uE76C" : "\uE76B"; // ChevronRight(展开后朝右收) / ChevronLeft
        }
    }

    /// <summary>恢复壳层布局记忆（ui.nav_collapsed / ui.right_panel_expanded；未打开项目静默沿用默认）。</summary>
    private async Task LoadShellLayoutPreferenceAsync()
    {
        _suppressLayoutWrite = true;
        try
        {
            var navRaw = await _preferences.GetAsync(PrefKeyNavCollapsed, CancellationToken.None);
            if (navRaw is not null)
            {
                _desiredNavExpanded = !string.Equals(navRaw, "true", StringComparison.OrdinalIgnoreCase);
            }
            var rightRaw = await _preferences.GetAsync(PrefKeyRightExpanded, CancellationToken.None);
            if (rightRaw is not null)
            {
                _desiredRightExpanded = string.Equals(rightRaw, "true", StringComparison.OrdinalIgnoreCase);
            }
            ApplyLayoutState();
        }
        catch (Exception ex)
        {
            _log.Warn("Shell", "读取壳层布局记忆失败，沿用默认（导航展开/右面板折叠）", ex); // 布局记忆属体验优化，不阻断启动
        }
        finally
        {
            _suppressLayoutWrite = false;
        }
    }

    /// <summary>写壳层布局记忆（静默降级：未打开项目/库只读时跳过，失败仅日志不打断交互）。</summary>
    private void PersistLayoutPreference(string key, bool value)
    {
        if (_suppressLayoutWrite)
        {
            return; // 记忆恢复期间不回写，避免把默认值覆盖为记忆值
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _preferences.SetAsync(key, value ? "true" : "false", CancellationToken.None);
            }
            catch (MojingException ex)
            {
                _log.Warn("Shell", $"写入布局记忆 {key} 失败：{ex.UserMessage}"); // 未打开项目时静默
            }
            catch (Exception ex)
            {
                _log.Error("Shell", $"写入布局记忆 {key} 失败", ex);
            }
        });
    }

    /// <summary>
    /// 素材中心/数据管理页回填壳层引用（组装根一次性调用；页面激活时依赖 Toast 与项目上下文）。
    /// 写作台/版本历史的 SetShell 在构造函数内完成，这两页随新导航接线在此统一回填。
    /// </summary>
    public void AttachPageShells()
    {
        _materials.SetShell(this);
        _worldview.SetShell(this);      // 设定库页（Toast/跳章依赖，Agent06 M4）
        _dataManagement.SetShell(this);
        _timeline.SetShell(this);       // 时间线页（Toast/跳正文/跳设定库依赖）
        _plotBoard.SetShell(this);      // 剧情规划页
        _statistics.SetShell(this);     // 统计与进度页
    }

    /// <summary>
    /// 页面装配：工作台/写作台/素材参考 → 各自单例 VM；其余项 → "模块建设中"占位页（真实导航行为，
    /// 占位页文案复用 UX/01 §2 定位，不自造状态）。
    /// </summary>
    private void ShowPage(NavItemViewModel nav)
    {
        if (string.Equals(nav.Title, "工作台", StringComparison.Ordinal))
        {
            CurrentPage = _workbench;
            _workbench.Activate(); // 每次切入刷新最近列表（真实重载，保持与 recents.json 一致）
        }
        else if (string.Equals(nav.Title, "写作台", StringComparison.Ordinal))
        {
            CurrentPage = _writingDesk;
            _writingDesk.Activate(); // 每次切入刷新卷章树/项目状态（编辑器与保存状态跨导航保留）
        }
        else if (string.Equals(nav.Title, "素材参考", StringComparison.Ordinal))
        {
            CurrentPage = _materials;
            _materials.Activate(); // 每次切入刷新标签/列表/队列快照（QueueChanged 挂接随 Loaded/Unloaded 配对）
        }
        else if (string.Equals(nav.Title, "设定库", StringComparison.Ordinal))
        {
            CurrentPage = _worldview;
            _worldview.Activate(); // 每次切入按项目状态装载列表并恢复变更广播订阅（Agent06 M4）
        }
        else if (string.Equals(nav.Title, "时间线", StringComparison.Ordinal))
        {
            CurrentPage = _timeline;
            _timeline.Activate(); // 每次切入刷新纪元/事件/泳道（消息订阅随 Loaded/Unloaded 配对）
        }
        else if (string.Equals(nav.Title, "剧情规划", StringComparison.Ordinal))
        {
            CurrentPage = _plotBoard;
            _plotBoard.Activate(); // 每次切入刷新看板与伏笔（全部读真实数据库，Modules/07 §6.2）
        }
        else if (string.Equals(nav.Title, "统计与进度", StringComparison.Ordinal))
        {
            CurrentPage = _statistics;
            _statistics.Activate(); // 每次切入刷新目标/进度/折线/章节统计（无定时轮询，M8 §7）
        }
        else
        {
            CurrentPage = new PlaceholderViewModel(nav.Title, nav.PageDescription);
        }

        RightPanelText = $"{nav.Title} · 辅助面板\n\n上下文辅助内容随页面变化；该模块交付后在此展示（如批注详情、词条速览卡）。";
        RebuildBreadcrumb(nav.Title);
        _log.Info("Shell", $"切换到功能页：{nav.Title}");
    }

    /// <summary>
    /// 进入版本历史子页（写作台工具条入口）：需先在写作台选择章节；
    /// 页面切换不经 SelectedNav（导航条保持"写作台"高亮），面包屑补一级"版本历史"。
    /// </summary>
    public void ShowVersionHistory()
    {
        if (_writingDesk.CurrentChapterId <= 0)
        {
            ShowToast("请先在写作台选择章节，再查看版本历史。", ToastLevel.Warning);
            return;
        }
        CurrentPage = _versionHistory;
        _ = _versionHistory.LoadForChapterAsync(_writingDesk.CurrentChapterId, _writingDesk.CurrentChapterTitle);
        RebuildBreadcrumb("写作台", subLevelName: "版本历史");
        _log.Info("Shell", $"进入版本历史：章节 #{_writingDesk.CurrentChapterId}");
    }

    /// <summary>回到写作台（版本历史页"返回"按钮/面包屑"写作台"级共用）：经 SelectedNav 走标准导航装配。</summary>
    [RelayCommand]
    public void NavigateWritingDesk() => SelectedNav = NavItems[1];

    /// <summary>
    /// 设定库出场记录跳章入口（Agent06 M4，Modules/04 §8.1 点击定位）：切到写作台并装载指定章节。
    /// </summary>
    /// <param name="chapterId">目标章节主键。</param>
    /// <param name="chapterTitle">章标题（Toast 展示）。</param>
    public void JumpToChapter(int chapterId, string? chapterTitle)
    {
        SelectedNav = NavItems[1]; // 标准导航装配到写作台（含卷章树刷新）
        _writingDesk.OpenChapterById(chapterId); // 按主键定位章节点并触发标准切章保护链
        ShowToast($"正在打开章节「{chapterTitle}」。");
    }

    /// <summary>
    /// 跳转设定库词条详情入口（Agent06 M4：写作台速查面板/关系图词条卡共用）：切到设定库并打开指定词条。
    /// </summary>
    /// <param name="entryId">目标词条主键。</param>
    public void OpenEntryInWorldview(int entryId)
    {
        SelectedNav = NavItems[4]; // 设定库（标准导航装配）
        _ = _worldview.OpenEntryAsync(entryId);
    }

    /// <summary>未打开项目时写作台引导"去工作台"（页面初始态，AD-044）。</summary>
    public void OpenWorkbench() => SelectedNav = NavItems[0];

    /// <summary>
    /// 打开全局搜索页（Ctrl+Shift+F / 顶栏入口，AD-033/AD-045）：
    /// 页面为壳级单例——跳转不销毁，返回后恢复查询词、类型筛选与结果状态（Modules/11 §4 返回路径）。
    /// 选中态置空让一级导航的任意一次点击都能重新触发装配（含搜索前所在页）。
    /// </summary>
    [RelayCommand]
    private void OpenGlobalSearch()
    {
        _globalSearch.Activate(); // 同步项目上下文（未打开项目呈现引导态）
        CurrentPage = _globalSearch;
        SelectedNav = null;       // 清空导航条选中（页面切换经面包屑/导航项点击恢复）
        RebuildBreadcrumb("全局搜索");
        _log.Info("Shell", "打开全局搜索");
    }

    /// <summary>
    /// 跳转到指定章节并按偏移定位（JumpToChapter 含 Offset，Modules/11 §4 路由）：
    /// 先走标准跳章装配，待目标章装载完成后设置选区并滚动到命中位置。
    /// </summary>
    /// <param name="chapterId">目标章节主键。</param>
    /// <param name="offset">命中起点偏移（UTF-16 char 0 基；null = 仅开章不定位）。</param>
    /// <param name="length">命中长度（null/0 = 仅落光标）。</param>
    public async Task JumpToChapterWithOffsetAsync(long chapterId, int? offset, int? length)
    {
        await JumpToChapterAsync(chapterId);
        if (offset is not int targetOffset)
        {
            return;
        }
        // 章装载为异步：轮询等待当前章就绪（最多约 4 秒），随后定位偏移；超时仅提示不静默失败
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (_writingDesk.HasCurrentChapter && _writingDesk.CurrentChapterId == chapterId)
            {
                _writingDesk.LocateOffset(targetOffset, length ?? 0);
                return;
            }
            await Task.Delay(100);
        }
        ShowToast("章节已打开，但未能定位到命中位置。", ToastLevel.Warning);
    }

    /// <summary>跳转素材（JumpToMaterial，Modules/11 §4 路由）：切到素材中心并按主键定位详情。</summary>
    public async Task JumpToMaterialAsync(long materialId)
    {
        if (string.Equals(CurrentProjectName, "未打开项目", StringComparison.Ordinal))
        {
            ShowToast("请先打开项目再查看素材。", ToastLevel.Warning);
            return;
        }
        SelectedNav = NavItems[3]; // 素材参考（标准导航装配）
        await _materials.OpenMaterialByIdAsync(materialId);
    }

    /// <summary>
    /// 跳转剧情卡（JumpToPlotCard，Modules/11 §4 路由）：切到剧情规划并广播定位消息
    /// （PlotBoardViewModel 订阅 JumpToPlotCardMessage 切看板页签并高亮目标卡）。
    /// </summary>
    public async Task JumpToPlotCardAsync(long cardId)
    {
        if (string.Equals(CurrentProjectName, "未打开项目", StringComparison.Ordinal))
        {
            ShowToast("请先打开项目再查看剧情卡。", ToastLevel.Warning);
            return;
        }
        SelectedNav = NavItems[6]; // 剧情规划（Activate 触发装载）
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (_plotBoard.HasProject && !_plotBoard.IsLoading)
            {
                break; // 装载完成后再发定位消息，保证看板行已就位
            }
            await Task.Delay(100);
        }
        WeakReferenceMessenger.Default.Send(new JumpToPlotCardMessage(cardId));
    }

    /// <summary>跳转伏笔（JumpToForeshadow，Modules/11 §4 路由）：切到剧情规划伏笔页签并定位目标行。</summary>
    public async Task JumpToForeshadowAsync(long foreshadowId)
    {
        if (string.Equals(CurrentProjectName, "未打开项目", StringComparison.Ordinal))
        {
            ShowToast("请先打开项目再查看伏笔。", ToastLevel.Warning);
            return;
        }
        SelectedNav = NavItems[6]; // 剧情规划
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (_plotBoard.HasProject && !_plotBoard.IsLoading)
            {
                break;
            }
            await Task.Delay(100);
        }
        WeakReferenceMessenger.Default.Send(new JumpToForeshadowMessage(foreshadowId));
    }

    /// <summary>
    /// 跳转到指定章节正文（JumpToChapter；时间线/剧情板/统计页跳章共用入口）：
    /// 切换到写作台一级导航，等待卷章树装载完成后定位并打开该章。
    /// </summary>
    /// <param name="chapterId">目标章节主键。</param>
    public async Task JumpToChapterAsync(long chapterId)
    {
        if (string.Equals(CurrentProjectName, "未打开项目", StringComparison.Ordinal))
        {
            ShowToast("请先打开项目再跳转章节。", ToastLevel.Warning);
            return;
        }
        SelectedNav = NavItems[1]; // 写作台（Activate 触发树装载）
        // 树装载为异步：轮询等待目标章节点出现（最多约 4 秒），超时给出提示不静默失败
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var node = FindChapterNode(chapterId);
            if (node is not null)
            {
                _writingDesk.HandleNodeSelected(node); // 走标准切章保护（脏章先 Flush）
                return;
            }
            await Task.Delay(100);
        }
        ShowToast("未能在卷章树中定位该章节（可能已被删除）。", ToastLevel.Warning);
    }

    /// <summary>在卷章树中递归查找指定章节节点（仅章；卷节点跳过）。</summary>
    private ChapterTreeNodeViewModel? FindChapterNode(long chapterId)
    {
        foreach (var root in _writingDesk.TreeNodes)
        {
            if (FindChapterNodeCore(root, chapterId) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    /// <summary>递归查找实现（ChapterTreeNodeViewModel.Children 遍历）。</summary>
    private static ChapterTreeNodeViewModel? FindChapterNodeCore(ChapterTreeNodeViewModel node, long chapterId)
    {
        if (node.IsChapter && node.Id == chapterId)
        {
            return node;
        }
        foreach (var child in node.Children)
        {
            if (FindChapterNodeCore(child, chapterId) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    /// <summary>
    /// 打开设定库词条（JumpToEntry；时间线"打开事件词条"等入口）：
    /// 与 OpenEntryInWorldview 同一机制（A06 设定库详情页承载），切换到设定库并装载词条详情。
    /// </summary>
    /// <param name="entryId">词条主键（long 承载为对齐全局搜索统一 DTO 口径；词条主键为整型）。</param>
    public void OpenEntry(long entryId) => OpenEntryInWorldview(checked((int)entryId));

    /// <summary>Ctrl+S 快捷键入口（全局拦截）：仅在写作台页生效，委托当前章保存 + Manual 快照。</summary>
    [RelayCommand]
    private async Task SaveShortcutAsync()
    {
        if (!ReferenceEquals(CurrentPage, _writingDesk))
        {
            return; // 非写作台页：快捷键不动作
        }
        await _writingDesk.SaveNowAsync();
    }

    /// <summary>快捷键 Ctrl+1~8 入口：按序号切换一级导航（UX/01 §2.1）。</summary>
    [RelayCommand]
    private void NavigateByIndex(string? indexText)
    {
        if (int.TryParse(indexText, out var index) && index >= 0 && index < NavItems.Count)
        {
            SelectedNav = NavItems[index];
        }
    }

    /// <summary>回到工作台（顶栏项目名/面包屑项目级/占位页返回按钮共用入口）。</summary>
    [RelayCommand]
    private void NavigateHome() => SelectedNav = NavItems[0];

    /// <summary>顶栏"软件设置"入口（UX/01 §3 独立承载区：面包屑首级即功能名，不带项目前缀；M3/M5 交付真实页）。</summary>
    [RelayCommand]
    private async Task OpenSoftwareSettingsAsync()
    {
        CurrentPage = _settings;
        await _settings.ActivateAsync(); // 每次切入读取 editor.* 各键回填选中态
        RebuildBreadcrumb("软件设置", withProject: false);
        _log.Info("Shell", "切换到功能页：软件设置");
    }

    /// <summary>顶栏"数据管理"入口（项目数据安全：备份/恢复/完整性检查，UX/03 §16；未打开项目时页内引导）。</summary>
    [RelayCommand]
    private void OpenDataManagement()
    {
        CurrentPage = _dataManagement;
        _dataManagement.Activate(); // 每次切入按项目状态装载（未打开项目呈现引导态）
        RebuildBreadcrumb("数据管理", withProject: true);
        _log.Info("Shell", "切换到功能页：数据管理");
    }

    /// <summary>展开/折叠右侧辅助面板（280px ↔ 0；用户期望态写回 Preference 记忆 ui.right_panel_expanded）。</summary>
    [RelayCommand]
    private void ToggleRightPanel()
    {
        _desiredRightExpanded = !_desiredRightExpanded;
        ApplyLayoutState();
        PersistLayoutPreference(PrefKeyRightExpanded, _desiredRightExpanded);
    }

    /// <summary>展开/折叠左侧一级导航（200px 文字档 ↔ 64px 图标条；记忆 ui.nav_collapsed）。</summary>
    [RelayCommand]
    private void ToggleNavCollapse()
    {
        _desiredNavExpanded = !_desiredNavExpanded;
        ApplyLayoutState();
        PersistLayoutPreference(PrefKeyNavCollapsed, !_desiredNavExpanded); // 记忆键语义 = 折叠
    }

    /// <summary>
    /// 项目打开/新建成功后由工作台 VM 调用：同步顶栏、状态栏与面包屑的项目上下文，并刷新写作目标进度与布局记忆。
    /// </summary>
    /// <param name="projectName">已打开项目的展示名。</param>
    public void UpdateProjectContext(string projectName)
    {
        CurrentProjectName = projectName;
        RebuildBreadcrumb(SelectedNav?.Title ?? "工作台");
        _ = RefreshGoalProgressAsync();                    // 打开项目后状态栏进度可取数（异步不阻塞打开流程）
        _ = LoadShellLayoutPreferenceAsync();              // 布局记忆属项目库 Preference，打开后才可读，重放一次
    }

    /// <summary>当前项目被删除后复位项目上下文（ProjectService 内部已关闭连接，此处只复位展示）。</summary>
    public void ResetProjectContext()
    {
        CurrentProjectName = "未打开项目";
        SaveStatusText = "—";
        WordCountText = "—";
        CurrentChapterText = "—";
        CursorInfoText = "—";
        GoalProgressPercent = 0;
        GoalProgressText = "未设置";
        RebuildBreadcrumb(SelectedNav?.Title ?? "工作台");
    }

    /// <summary>
    /// Toast 呈现（右下角，UX/02 §13.1：bg-float + 左条级别色）：3s 自动消退，连发时重置计时。
    /// </summary>
    public void ShowToast(string message, ToastLevel level = ToastLevel.Info)
    {
        ToastText = message;
        // 左条颜色按级别取设计令牌画刷（能查到才用，查不到退透明，保证不出未登记色）
        ToastBrush = Application.Current.TryFindResource(level switch
        {
            ToastLevel.Warning => "WarningBrush",
            ToastLevel.Error => "ErrorBrush",
            _ => "AccentBrush",
        }) as Brush ?? Brushes.Transparent;

        ToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start(); // 重启计时避免连发 Toast 相互打断
    }

    /// <summary>
    /// 按 UX/01 §6 重建面包屑：项目名（可点击回工作台）/ 一级功能名 [/ 子页级]；
    /// 未打开项目时仅显示功能名（避免出现"未打开项目/…"的假层级）。
    /// </summary>
    /// <param name="levelName">一级功能名。</param>
    /// <param name="withProject">是否带项目名前缀。</param>
    /// <param name="subLevelName">子页级名（如"版本历史"；非空时一级功能渲染为可点击链接）。</param>
    private void RebuildBreadcrumb(string levelName, bool withProject = true, string? subLevelName = null)
    {
        Breadcrumbs.Clear();
        var hasProject = !string.Equals(CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        if (withProject && hasProject)
        {
            Breadcrumbs.Add(new BreadcrumbItemViewModel(CurrentProjectName, isLink: true, isLast: false, NavigateHomeCommand));
            if (!string.IsNullOrEmpty(subLevelName))
            {
                // 一级功能降为可点击（回写作台），子页级为末级纯文本
                Breadcrumbs.Add(new BreadcrumbItemViewModel(levelName, isLink: true, isLast: false, NavigateWritingDeskCommand));
                Breadcrumbs.Add(new BreadcrumbItemViewModel(subLevelName, isLink: false, isLast: true));
            }
            else
            {
                Breadcrumbs.Add(new BreadcrumbItemViewModel(levelName, isLink: false, isLast: true));
            }
        }
        else
        {
            Breadcrumbs.Add(new BreadcrumbItemViewModel(levelName, isLink: false, isLast: true));
        }
    }
}
