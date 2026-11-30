using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Statistics;

/// <summary>章节统计表行 VM：包装 <see cref="ChapterStatDto"/> 并派生展示字段（Modules/08 §6 列规格）。</summary>
public sealed class ChapterStatRowVm
{
    /// <param name="dto">章节统计数据行。</param>
    public ChapterStatRowVm(ChapterStatDto dto) => Dto = dto;

    /// <summary>原始数据行。</summary>
    public ChapterStatDto Dto { get; }

    /// <summary>章节主键（跳正文用）。</summary>
    public long ChapterId => Dto.ChapterId;

    /// <summary>卷标题（未分卷固定"未分卷"）。</summary>
    public string VolumeDisplay => string.IsNullOrWhiteSpace(Dto.VolumeTitle) ? "未分卷" : Dto.VolumeTitle!;

    /// <summary>章节标题。</summary>
    public string Title => Dto.Title;

    /// <summary>字数（非空白字符口径 AD-007，直读缓存列）。</summary>
    public string WordCountText => $"{Dto.WordCount:N0} 字";

    /// <summary>状态中文（草稿/写作中/已完成/锁定）。</summary>
    public string StatusText => Dto.Status switch
    {
        ChapterStatus.Draft => "草稿",
        ChapterStatus.Writing => "写作中",
        ChapterStatus.Completed => "已完成",
        ChapterStatus.Locked => "锁定",
        _ => Dto.Status.ToString(),
    };

    /// <summary>最近更新时间（本地展示）。</summary>
    public string UpdatedText => Dto.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>卷级统计行 VM。</summary>
public sealed record VolumeStatRowVm(long? VolumeId, string Title, long Words, int ChapterCount)
{
    /// <summary>卷字数展示文本。</summary>
    public string WordsText => FormatWords(Words);

    /// <summary>卷摘要文本（章数）。</summary>
    public string Summary => $"{ChapterCount} 章";

    /// <summary>字数口径统一展示（万位折算）。</summary>
    public static string FormatWords(long words)
        => words >= 10_000
            ? (words / 10_000.0).ToString("0.#", CultureInfo.InvariantCulture) + " 万"
            : words.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>
/// 统计与进度页 VM（所属 Mojing.App/Modules/Statistics，M8 一级导航真实页，Modules/08 全量；
/// UI/UX 重构专项：四统计卡 + 今日本周新增 + 近 7 天折线 + 近 14 天柱状 + 章节字数分布 + 目标环形进度）。
/// 职责：目标卡（GetGoal/SaveGoal 单行 upsert）、进度环（GetProgress 净口径）、统计卡组、
/// 自绘折线/柱状/横条图（无第三方图表库——轻量红线）、章节统计表（各卷/各章）与跳章。
/// 口径纪律：固定展示"字数净变化≠新增创作"（AD-041/Product §4 注 4，本页第一设计约束）。
/// 订阅 StatsChangedMessage 局部刷新；无定时轮询（Modules/08 §7 刷新策略）。
/// 数据真实性纪律：全部图表数字均来自 IWritingStatsService 真实聚合，禁止任何虚构/补插数据；
/// 全空数据时以简洁空态替代图表区（不渲染假轴、假柱）。
/// </summary>
public partial class StatisticsViewModel : ObservableObject, IRecipient<StatsChangedMessage>
{
    private readonly IWritingStatsService _stats;   // 写作统计服务（Mojing.Data）
    private readonly IDialogService _dialogs;       // 对话框服务（保留口径：目标大改确认）
    private readonly ILogWriter _log;               // 应用日志
    private MainWindowViewModel? _shell;            // 壳层引用（Toast/跳章）
    private bool _hooked;                           // 消息订阅护栏
    private WritingGoalDto _goal = new(0, 0, null, DateTime.UtcNow); // 当前目标（编辑回填基准）

    /// <summary>章节字数分布的原始行缓存（折叠/展开切换时重切前 20 章，避免重新取数）。</summary>
    private List<ChapterDistRowVm> _distAllRows = new();

    /// <param name="stats">写作统计服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public StatisticsViewModel(IWritingStatsService stats, IDialogService dialogs, ILogWriter log)
    {
        _stats = stats;
        _dialogs = dialogs;
        _log = log;
    }

    /// <summary>壳层回填（组装根一次性调用）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ==================== 页面状态 ====================

    /// <summary>是否已打开项目。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>是否加载中（骨架态）。</summary>
    [ObservableProperty]
    private bool _isLoading;

    /// <summary>错误态：统计装载失败时呈现 L3 错误横幅 + 重试（AD-044 八态之错误态，UX/06 §2.3）。</summary>
    [ObservableProperty]
    private bool _isError;

    /// <summary>错误横幅文案（MojingException.UserMessage 或通用话术）。</summary>
    [ObservableProperty]
    private string _errorMessage = "";

    /// <summary>全空态：已打开项目但无任何写作记录与章节（"暂无写作记录——开始你的第一章"）。</summary>
    [ObservableProperty]
    private bool _showWorkspaceEmpty;

    /// <summary>正常态：非加载、非全空、非错误——统计卡与各图表区呈现。</summary>
    [ObservableProperty]
    private bool _showNormalContent;

    /// <summary>口径说明（固定展示，AD-041 硬性要求——章节字数净变化不全部等于新增创作）。</summary>
    public string CaliberNote
        => "字数净变化≠新增创作：本页「新增/删除」按与上一次保存的正文对比计算，修改同时计入新增与删除；"
           + "今日字数变化 = 新增 − 删除，可能与「写了多少」不一致。进度条与目标达成采用净口径。";

    // ---- 顶部四统计卡（全部真实聚合，UI/UX 重构专项） ----

    /// <summary>总字数卡（Σ Chapter.word_count 非删除章，GetChapterStatsAsync.TotalWords）。</summary>
    [ObservableProperty]
    private string _totalWordsText = "0";

    /// <summary>总章节数卡（非删除章节数，GetChapterStatsAsync.Chapters.Count）。</summary>
    [ObservableProperty]
    private string _chapterCountText = "0";

    /// <summary>已完成章节数卡（status=Completed，四态分布计数）。</summary>
    [ObservableProperty]
    private string _completedChaptersText = "0";

    /// <summary>连续写作天数卡（chapters_touched>0 即写作日，AD-062；GetDailyAsync.WritingStreakDays）。</summary>
    [ObservableProperty]
    private string _streakText = "0 天";

    // ---- 今日/本周新增卡 ----

    /// <summary>今日新增卡（words_added 净正增量累计）。</summary>
    [ObservableProperty]
    private string _todayAddedText = "0 字";

    /// <summary>本周新增卡（近 7 天含今日的 words_added 汇总，GetDailyAsync 聚合）。</summary>
    [ObservableProperty]
    private string _weekAddedText = "0 字";

    // ---- 目标卡 ----

    /// <summary>目标展示：全书目标字数文本（0 = 未设置）。</summary>
    [ObservableProperty]
    private string _goalTotalText = "未设置目标";

    /// <summary>目标展示：每日目标字数文本。</summary>
    [ObservableProperty]
    private string _goalDailyText = "未设置";

    /// <summary>目标展示：计划完成日期与剩余天数文本。</summary>
    [ObservableProperty]
    private string _goalDueText = "未设置计划完成日期";

    /// <summary>目标编辑面板是否展开。</summary>
    [ObservableProperty]
    private bool _isGoalEditorOpen;

    /// <summary>编辑中：全书目标字数（字符串输入，保存时校验）。</summary>
    [ObservableProperty]
    private string _goalTotalEdit = "";

    /// <summary>编辑中：每日目标字数。</summary>
    [ObservableProperty]
    private string _goalDailyEdit = "";

    /// <summary>编辑中：计划完成日期（WPF DatePicker 绑定 DateTime?）。</summary>
    [ObservableProperty]
    private DateTime? _goalDueEdit;

    // ---- 进度（环形） ----

    /// <summary>进度百分比（0..100；目标未设置恒 0）。</summary>
    [ObservableProperty]
    private double _progressPercent;

    /// <summary>进度文本（当前/目标，万位折算）。</summary>
    [ObservableProperty]
    private string _progressText = "0 字 / 未设置目标";

    /// <summary>剩余字数文本。</summary>
    [ObservableProperty]
    private string _remainingText = "—";

    /// <summary>每日应写目标（按剩余天数倒推；未设置日期为"不倒推"）。</summary>
    [ObservableProperty]
    private string _suggestedDailyText = "—";

    /// <summary>目标完成率环形前景弧（自绘 PathGeometry；null=不渲染弧线，仅剩背景圆环）。</summary>
    [ObservableProperty]
    private Geometry? _goalRingGeometry;

    /// <summary>环形中心百分比文本（目标未设置时显示"未设置"）。</summary>
    [ObservableProperty]
    private string _ringPercentText = "未设置";

    /// <summary>今日每日目标达成标记。</summary>
    [ObservableProperty]
    private string _todayTargetText = "";

    // ---- 近 7 天折线 ----

    /// <summary>近 7 天净变化折线点集（自绘 Polyline；oldest→newest 左→右；720×160 画布）。</summary>
    [ObservableProperty]
    private PointCollection _chartPoints = new();

    /// <summary>折线是否无数据（无数据日整卡隐藏，不渲染假轴）。</summary>
    [ObservableProperty]
    private bool _hasDailyData;

    /// <summary>折线峰值说明（含日期区间与峰值字数，口径即时可读）。</summary>
    [ObservableProperty]
    private string _chartPeakText = "";

    /// <summary>折线数值标注点（Canvas 绝对定位；空数据时不渲染）。</summary>
    public ObservableCollection<ChartLabelVm> ChartLabels { get; } = new();

    // ---- 近 14 天柱状 ----

    /// <summary>近 14 天每日写作量柱（新增字数等比柱高；悬浮提示含三分口径明细）。</summary>
    public ObservableCollection<DailyBarRowVm> BarRows { get; } = new();

    // ---- 章节字数分布 ----

    /// <summary>章节字数分布横条行（折叠=前 20 章；展开=全部；按字数倒序）。</summary>
    public ObservableCollection<ChapterDistRowVm> DistRows { get; } = new();

    /// <summary>分布是否处于折叠态（true=前 20 章 + 溢出汇总行）。</summary>
    [ObservableProperty]
    private bool _isDistExpanded;

    /// <summary>是否存在溢出章节（>20 章；控制折叠/展开按钮显隐——无溢出时切换无意义）。</summary>
    [ObservableProperty]
    private bool _hasDistOverflow;

    /// <summary>溢出折叠汇总文本（"其余 N 章 · 合计 X 字"；无溢出时为空不渲染）。</summary>
    [ObservableProperty]
    private string _distOverflowText = "";

    /// <summary>章节分布最大条宽常量（与 ChapterDistRowVm.MaxBarWidth 一致，供视图宽度换算）。</summary>
    public const double DistMaxBarWidth = ChapterDistRowVm.MaxBarWidth;

    // ---- 章节统计 ----

    /// <summary>章节统计表行（默认按 updated_at 倒序，M8 §6）。</summary>
    public ObservableCollection<ChapterStatRowVm> ChapterRows { get; } = new();

    /// <summary>各卷汇总行。</summary>
    public ObservableCollection<VolumeStatRowVm> VolumeRows { get; } = new();

    /// <summary>章节状态分布文本（四段计数）。</summary>
    [ObservableProperty]
    private string _statusCountsText = "";

    /// <summary>平均章长 / 已完成章平均文本。</summary>
    [ObservableProperty]
    private string _averageText = "";

    /// <summary>章节表区是否有数据（控制分布卡/表格卡显隐：无章节不渲染空表与假条）。</summary>
    public bool HasChapters => ChapterRows.Count > 0;

    /// <summary>全书汇总文本（总字数/章节数）。</summary>
    [ObservableProperty]
    private string _totalText = "";

    // ==================== 生命周期 ====================

    /// <summary>页面激活（壳层导航 + 视图 Loaded）：装载项目态与数据；注册消息订阅。</summary>
    public void Activate()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        HookMessages();
        // 未打开项目 → 清空工作区进入引导态；已打开项目 → 先复位上一次展示数据再装载
        // （避免切换项目时加载骨架下方残留上一项目图表，八态互斥纪律）
        ClearWorkspace();
        if (!opened)
        {
            return;
        }
        _ = LoadAsync();
    }

    /// <summary>页面卸载（视图 Unloaded）：退订消息（防泄漏纪律）。</summary>
    public void Deactivate()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _hooked = false;
    }

    /// <summary>注册变更广播订阅（护栏防重复注册）。</summary>
    private void HookMessages()
    {
        if (_hooked)
        {
            return;
        }
        WeakReferenceMessenger.Default.RegisterAll(this);
        _hooked = true;
    }

    /// <summary>清空工作区（未打开项目态）：全部展示态复位，不遗留上次项目数据。</summary>
    private void ClearWorkspace()
    {
        ChapterRows.Clear();
        VolumeRows.Clear();
        DistRows.Clear();
        BarRows.Clear();
        ChartLabels.Clear();
        ChartPoints.Clear();
        ChartIsEmptyFlagsReset();
        _distAllRows = new List<ChapterDistRowVm>();
        ProgressPercent = 0;
        RebuildGoalRing(); // 环形复位为空弧
        TotalWordsText = "0";
        ChapterCountText = "0";
        CompletedChaptersText = "0";
        TotalText = "";
        StreakText = "0 天";
        TodayAddedText = "0 字";
        WeekAddedText = "0 字";
        IsError = false;
        ErrorMessage = "";
        ShowWorkspaceEmpty = false;
        ShowNormalContent = false;
        IsDistExpanded = false;
        HasDistOverflow = false;
        DistOverflowText = "";
        RaiseHasChapters();
    }

    /// <summary>折线空态辅助复位（ChartPoints/标注清空后的旗标复位）。</summary>
    private void ChartIsEmptyFlagsReset()
    {
        HasDailyData = false;
        ChartPeakText = "";
    }

    /// <summary>章节行集合变更后广播派生只读属性（HasChapters 在 XAML 经集合 Count 转换器绑定，无需通知）。</summary>
    private void RaiseHasChapters()
    {
        // HasChapters 供 VM 内部判定全空态使用；视图侧用 CountZeroToVis/BoolToVis 直接绑定集合计数
        OnPropertyChanged(nameof(HasChapters));
    }

    /// <summary>整页装载：目标 + 进度 + 近 14 天统计 + 章节统计（各区块独立取数，互不阻塞）。</summary>
    private async Task LoadAsync()
    {
        IsLoading = true;
        IsError = false;
        ErrorMessage = "";
        try
        {
            // 目标 + 进度 + 章节统计 + 14 日统计并行取数（一次聚合查询由服务层保证，M8 §6 口径统一；
            // 14 日窗口同时供今日卡/本周卡/折线/柱状四区使用，避免重复查询）
            var goalTask = _stats.GetGoalAsync(CancellationToken.None);
            var progressTask = _stats.GetProgressAsync(CancellationToken.None);
            var chapterTask = _stats.GetChapterStatsAsync(CancellationToken.None);
            var dailyTask = _stats.GetDailyAsync(Last14Range(), CancellationToken.None);
            await Task.WhenAll(goalTask, progressTask, chapterTask, dailyTask);

            _goal = goalTask.Result;
            ApplyGoal(_goal);
            ApplyProgress(progressTask.Result);
            ApplyDaily(dailyTask.Result);
            ApplyChapterStats(chapterTask.Result);
            RefreshPanelStates();
        }
        catch (MojingException ex)
        {
            // 业务异常：错误横幅（AD-044 错误态）+ 日志留痕；保留上次成功数据供重试前参考
            SetError(ex.UserMessage);
            _log.Error("Statistics", "统计装载失败", ex);
        }
        catch (Exception ex)
        {
            SetError("统计装载失败，请点击重试。");
            _log.Error("Statistics", "统计装载异常", ex);
        }
        finally
        {
            IsLoading = false;
            RefreshPanelStates();
        }
    }

    /// <summary>近 14 天范围（两端含；柱状 14 点 + 折线 7 点 + 今日本周卡共用一个查询窗口）。</summary>
    private static DateRange Last14Range()
        => new(DateOnly.FromDateTime(DateTime.Today).AddDays(-13), DateOnly.FromDateTime(DateTime.Today));

    /// <summary>进入错误态：横幅文案（内容区保留上次成功数据；重试经 RefreshCommand）。</summary>
    private void SetError(string message)
    {
        ErrorMessage = message;
        IsError = true;
    }

    /// <summary>根据当前数据刷三态面板旗标（加载/全空/正常互斥，AD-044 八态纪律）。</summary>
    private void RefreshPanelStates()
    {
        var hasDaily = HasDailyData;
        ShowWorkspaceEmpty = HasProject && !IsError && ChapterRows.Count == 0 && !hasDaily;
        ShowNormalContent = HasProject && !IsLoading && !ShowWorkspaceEmpty;
    }

    // ==================== 数据应用 ====================

    /// <summary>应用目标到展示卡与编辑面板。</summary>
    private void ApplyGoal(WritingGoalDto goal)
    {
        GoalTotalText = goal.TotalTargetWords > 0 ? VolumeStatRowVm.FormatWords(goal.TotalTargetWords) : "未设置目标";
        GoalDailyText = goal.DailyTargetWords > 0 ? $"{goal.DailyTargetWords:N0} 字 / 日" : "未设置";
        GoalDueText = goal.PlanDueDate is { } due
            ? $"计划完成 {due:yyyy-MM-dd}"
            : "未设置计划完成日期";
        GoalTotalEdit = goal.TotalTargetWords > 0 ? goal.TotalTargetWords.ToString(CultureInfo.InvariantCulture) : "";
        GoalDailyEdit = goal.DailyTargetWords > 0 ? goal.DailyTargetWords.ToString(CultureInfo.InvariantCulture) : "";
        GoalDueEdit = goal.PlanDueDate?.ToDateTime(TimeOnly.MinValue);
    }

    /// <summary>应用进度（净口径，Product/02 §4 注 4）：进度百分比驱动环形弧重算。</summary>
    private void ApplyProgress(WritingProgressDto progress)
    {
        ProgressPercent = progress.ProgressPercent;
        RebuildGoalRing(); // 百分比变更后立即重算环形前景弧（含"未设置目标"空弧态）
        ProgressText = progress.TargetWords > 0
            ? $"{VolumeStatRowVm.FormatWords(progress.CurrentWords)} / {VolumeStatRowVm.FormatWords(progress.TargetWords)}"
            : $"{VolumeStatRowVm.FormatWords(progress.CurrentWords)} / 未设置目标";
        RemainingText = progress.TargetWords > 0 ? $"剩余 {VolumeStatRowVm.FormatWords(progress.RemainingWords)}" : "—";
        SuggestedDailyText = progress.SuggestedDailyWords is { } daily
            ? $"按剩余天数倒推每日应写 {daily:N0} 字"
            : progress.PlanDueDate is not null && progress.DaysRemaining is <= 0
                ? "计划日期已逾期，不倒推每日目标"
                : "未设置计划完成日期，不倒推每日目标";
        TodayTargetText = progress.TodayTargetMet ? "今日每日目标已达成 ✓" : "";
    }

    /// <summary>
    /// 目标完成率环形前景弧重建（自绘 PathGeometry，无第三方库）：
    /// 88×88 画布、圆心 (44,44)、环半径 40；从 12 点钟方向顺时针画 pct/100×360° 弧；
    /// ≥100% 用整圆、≤0% 不渲染（仅剩背景环），杜绝假进度。
    /// </summary>
    private void RebuildGoalRing()
    {
        var goalSet = _goal.TotalTargetWords > 0;
        RingPercentText = goalSet ? $"{Math.Clamp(ProgressPercent, 0, 100):0}%" : "未设置";
        var pct = Math.Clamp(ProgressPercent, 0, 100);
        if (!goalSet || pct <= 0)
        {
            GoalRingGeometry = null; // 目标未设置或零进度：不渲染前景弧（背景环仍显示，属"空环"而非假进度）
            return;
        }
        if (pct >= 100)
        {
            GoalRingGeometry = new EllipseGeometry(new Point(44, 44), 40, 40); // 满进度：整圆
            return;
        }
        // 部分进度：12 点起点 (44,4) → 终点按角度顺时针换算（IsLargeArc 过半圆时取大弧）
        var angle = pct / 100.0 * 2 * Math.PI;
        var end = new Point(44 + 40 * Math.Sin(angle), 44 - 40 * Math.Cos(angle));
        var figure = new PathFigure(
            new Point(44, 4),
            new[] { new ArcSegment(end, new Size(40, 40), 0, pct > 50, SweepDirection.Clockwise, true) },
            closed: false);
        GoalRingGeometry = new PathGeometry(new[] { figure });
    }

    /// <summary>
    /// 应用每日统计（单一 14 日窗口四区共用）：四统计卡之连续天数、今日/本周新增卡、近 7 天折线、近 14 天柱状。
    /// 口径：折线画净变化（延续原 30 日折线口径）；柱状画"新增字数"（写作量，非净变化）；
    /// 无数据日补零行仅为图形定位（柱高 2px 基点 + 明确"无保存记录"提示，非假数据）。
    /// </summary>
    private void ApplyDaily(DailyStatsDto daily)
    {
        StreakText = $"{daily.WritingStreakDays} 天"; // 连续写作天数卡（全表口径，服务层计算 AD-062）

        var today = DateOnly.FromDateTime(DateTime.Today);
        var todayRow = daily.Days.FirstOrDefault(d => d.StatDate == today);
        TodayAddedText = $"{(todayRow?.WordsAdded ?? 0):N0} 字";
        // 本周新增 = 近 7 天（含今日）新增字数合计（口径标注"净变化≠新增创作"由页头固定说明承担）
        var weekAdded = daily.Days.Where(d => d.StatDate >= today.AddDays(-6) && d.StatDate <= today)
            .Sum(d => d.WordsAdded);
        WeekAddedText = $"{weekAdded:N0} 字";

        // 按日零填充 14 天序列（DailyWritingStat 无数据日不落行 → 图形层补零，柱高 2px 诚实基点）
        var byDate = daily.Days.ToDictionary(d => d.StatDate, d => d);
        var window = Enumerable.Range(0, 14)
            .Select(i => today.AddDays(i - 13))
            .ToList();

        BarRows.Clear();
        var maxAdded = window.Select(d => byDate.GetValueOrDefault(d)?.WordsAdded ?? 0).DefaultIfEmpty(0).Max();
        foreach (var date in window)
        {
            var row = byDate.GetValueOrDefault(date);
            BarRows.Add(new DailyBarRowVm(
                date,
                row?.WordsAdded ?? 0,
                row?.WordsDeleted ?? 0,
                row?.WordsNet ?? 0,
                row?.ChaptersTouched ?? 0,
                maxAdded,
                BarAreaHeight));
        }

        // 近 7 天净变化折线（画布 720×160、上下边距 10px；与原 30 日折线同规格，仅窗口缩短）
        const double width = 720;
        const double height = 160;
        const double padding = 10;
        var values = window.TakeLast(7)
            .Select(d => byDate.GetValueOrDefault(d)?.WordsNet ?? 0)
            .ToList();
        var max = values.Count == 0 ? 0 : Math.Max(1, Math.Max(Math.Abs(values.Max()), Math.Abs(values.Min()))); // 峰值下限 1 防除零
        var points = new PointCollection();
        ChartLabels.Clear();
        for (var i = 0; i < values.Count; i++)
        {
            var x = padding + i * (width - 2 * padding) / Math.Max(values.Count - 1, 1);
            var normalized = Math.Clamp(values[i] / (double)max, 0, 1); // 负值钳 0（折线表达非负增量轨迹，与原口径一致）
            var y = height - padding - normalized * (height - 2 * padding);
            points.Add(new Point(x, y));
            // 数值标注点：悬浮在折线点上方 18px，越界时下移到点下方；固定宽 60 居中对齐（ChartLabelVm.Left=中心-30）
            var labelY = y - 20 >= 2 ? y - 20 : Math.Min(y + 8, height - 14);
            ChartLabels.Add(new ChartLabelVm(x, labelY, $"{values[i]:+0;-0;0}"));
        }
        ChartPoints = points;
        HasDailyData = values.Any(v => v != 0) || BarRows.Any(b => b.WordsAdded > 0);
        ChartPeakText = HasDailyData
            ? $"{window[0]:MM-dd} ~ {today:MM-dd} 净变化趋势（窗口峰值 {max:N0} 字）"
            : "";
    }

    /// <summary>柱形可用高度常量（像素；与视图柱形区高度一致——改一处需同步另一处）。</summary>
    public const double BarAreaHeight = 140;

    /// <summary>应用章节统计：汇总条/状态分布/卷汇总/字数分布横条/章节表。</summary>
    private void ApplyChapterStats(ChapterStatsDto stats)
    {
        TotalWordsText = VolumeStatRowVm.FormatWords(stats.TotalWords);        // 四统计卡：总字数（Σ word_count 非删除章）
        ChapterCountText = stats.Chapters.Count.ToString(CultureInfo.InvariantCulture);  // 四统计卡：总章节数
        CompletedChaptersText = stats.StatusCounts
            .Where(s => s.Status == ChapterStatus.Completed)
            .Select(s => s.Count)
            .FirstOrDefault()
            .ToString(CultureInfo.InvariantCulture);                            // 四统计卡：已完成章节数（四态分布计数）
        TotalText = $"总字数 {VolumeStatRowVm.FormatWords(stats.TotalWords)} · 章节 {stats.Chapters.Count}";
        AverageText = $"平均章长 {stats.AverageChapterLength:N0} 字 · 已完成章平均 {stats.AverageCompletedLength:N0} 字";
        StatusCountsText = string.Join(" · ", stats.StatusCounts.Select(s => $"{TranslateStatus(s.Status)} {s.Count}"));

        VolumeRows.Clear();
        foreach (var volume in stats.Volumes)
        {
            VolumeRows.Add(new VolumeStatRowVm(volume.VolumeId, volume.Title, volume.Words, volume.ChapterCount));
        }

        // 章节字数分布：按字数倒序全量缓存（折叠/展开重切，不重复取数）
        ChapterRows.Clear();
        foreach (var chapter in stats.Chapters) // 服务层已按 updated_at 倒序
        {
            ChapterRows.Add(new ChapterStatRowVm(chapter));
        }
        RaiseHasChapters();

        RebuildDistRows();
    }

    /// <summary>重建章节字数分布行（按字数倒序；折叠=前 20 章 + 溢出汇总，展开=全部）。</summary>
    private void RebuildDistRows()
    {
        var ordered = ChapterRows.OrderByDescending(r => r.Dto.WordCount).ToList();
        _distAllRows = ordered
            .Select(r => new ChapterDistRowVm(r.Title, r.Dto.WordCount,
                ordered.FirstOrDefault()?.Dto.WordCount ?? 1))
            .ToList();

        DistRows.Clear();
        const int visibleLimit = 20; // 前 20 章展示上限（溢出折叠）
        var take = IsDistExpanded ? _distAllRows.Count : Math.Min(visibleLimit, _distAllRows.Count);
        foreach (var row in _distAllRows.Take(take))
        {
            DistRows.Add(row);
        }

        // 溢出折叠汇总：折叠态且超出 20 章时展示"其余 N 章 · 合计 X 字"，展开后隐藏；
        // HasDistOverflow 仅在存在溢出章节时为真（按钮显隐依据，无溢出时切换无意义）
        HasDistOverflow = _distAllRows.Count > visibleLimit;
        if (!IsDistExpanded && _distAllRows.Count > visibleLimit)
        {
            var restWords = _distAllRows.Skip(visibleLimit).Sum(r => r.WordCount);
            DistOverflowText = $"其余 {_distAllRows.Count - visibleLimit} 章 · 合计 {restWords:N0} 字";
        }
        else
        {
            DistOverflowText = "";
        }
    }

    /// <summary>章节状态中文映射（与 ChapterStatRowVm 同口径）。</summary>
    private static string TranslateStatus(ChapterStatus status) => status switch
    {
        ChapterStatus.Draft => "草稿",
        ChapterStatus.Writing => "写作中",
        ChapterStatus.Completed => "已完成",
        ChapterStatus.Locked => "锁定",
        _ => status.ToString(),
    };

    // ==================== 命令 ====================

    /// <summary>打开目标编辑面板（行内表单回填当前值）。</summary>
    [RelayCommand]
    private void EditGoal()
    {
        GoalTotalEdit = _goal.TotalTargetWords > 0 ? _goal.TotalTargetWords.ToString(CultureInfo.InvariantCulture) : "";
        GoalDailyEdit = _goal.DailyTargetWords > 0 ? _goal.DailyTargetWords.ToString(CultureInfo.InvariantCulture) : "";
        GoalDueEdit = _goal.PlanDueDate?.ToDateTime(TimeOnly.MinValue);
        IsGoalEditorOpen = true;
    }

    /// <summary>关闭目标编辑面板。</summary>
    [RelayCommand]
    private void CloseGoalEditor() => IsGoalEditorOpen = false;

    /// <summary>保存写作目标（单行 upsert；非负/上限校验由服务层兜底，此处先拦明显非法输入）。</summary>
    [RelayCommand]
    private async Task SaveGoalAsync()
    {
        // 解析三字段（空 = 0 = 未设置；日期空 = 清除计划）
        if (!TryParseWords(GoalTotalEdit, out var total) || !TryParseWords(GoalDailyEdit, out var daily))
        {
            _shell?.ShowToast("目标字数必须是非负整数（全书目标需小于 10 亿防误输入）。", ToastLevel.Warning);
            return;
        }
        if (total >= 1_000_000_000)
        {
            _shell?.ShowToast("全书目标字数需小于 10 亿（防误输入）。", ToastLevel.Warning);
            return;
        }
        try
        {
            var saved = await _stats.SaveGoalAsync(new WritingGoalDto(
                TotalTargetWords: total,
                DailyTargetWords: daily,
                PlanDueDate: GoalDueEdit.HasValue ? DateOnly.FromDateTime(GoalDueEdit.Value) : null,
                UpdatedAtUtc: DateTime.UtcNow), CancellationToken.None);
            _goal = saved;
            _log.Info("Statistics", $"保存写作目标：全书 {total} / 每日 {daily} / 截止 {saved.PlanDueDate:yyyy-MM-dd}");
            _shell?.ShowToast("写作目标已保存。", ToastLevel.Info);
            IsGoalEditorOpen = false;
            ApplyGoal(saved);
            await LoadAsync(); // 目标变更影响进度环与倒推值，整体刷新
        }
        catch (MojingException ex)
        {
            _log.Error("Statistics", "保存写作目标失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>目标字数解析（空白 = 0；非数字/负数失败）。</summary>
    private static bool TryParseWords(string? text, out long value)
    {
        value = 0;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true; // 空白 = 未设置（0）
        }
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    /// <summary>手动刷新（进页加载一次 + 手动刷新 + 消息局部刷新，无定时轮询）；兼作错误横幅"重试"。</summary>
    [RelayCommand]
    private Task RefreshAsync() => HasProject ? LoadAsync() : Task.CompletedTask;

    /// <summary>分布折叠/展开切换（前 20 章 ↔ 全部；重切缓存行，不重新取数）。</summary>
    [RelayCommand]
    private void ToggleDist()
    {
        IsDistExpanded = !IsDistExpanded;
        RebuildDistRows();
    }

    /// <summary>章节表行点击 → 跳编辑器对应章（M8 §6）。</summary>
    [RelayCommand]
    private async Task JumpToChapterAsync(object? parameter)
    {
        if (parameter is not ChapterStatRowVm row)
        {
            return;
        }
        var shell = _shell;
        if (shell is null)
        {
            return;
        }
        await shell.JumpToChapterAsync(row.ChapterId);
    }

    /// <summary>回工作台引导按钮（未打开项目态）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();

    // ==================== 消息接收 ====================

    /// <summary>写作统计变更广播（保存事务提交后发布）：局部刷新当日卡与图表（重新取数避免快照不一致）。</summary>
    public void Receive(StatsChangedMessage message)
        => RunOnUi(() => { if (HasProject) { _ = LoadAsync(); } });

    /// <summary>消息可能来自后台线程 → 统一派发 UI 线程。</summary>
    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }
}
