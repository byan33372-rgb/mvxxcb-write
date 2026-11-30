using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Timeline;

/// <summary>
/// 时间线事件行 VM：包装 <see cref="TimelineEventDto"/> 并派生列表/节点展示字段。
/// 展示口径（Modules/06 §3.2 红线）：时间恒显示 story_time_raw 原文，绝不把模糊时间渲染成伪精确值；
/// 精度仅以徽标文字表达；key=0（AD-026 哨兵）进入待定区置灰置顶。
/// </summary>
public sealed class TimelineEventRowVm
{
    /// <param name="dto">事件数据行。</param>
    /// <param name="participants">参与人物词条名（联表读现值；空 = 无）。</param>
    /// <param name="locations">发生地点词条名（联表读现值；空 = 无）。</param>
    public TimelineEventRowVm(TimelineEventDto dto, IReadOnlyList<string> participants, IReadOnlyList<string> locations)
    {
        Dto = dto;
        ParticipantsText = participants.Count == 0 ? "—" : string.Join("、", participants);
        LocationsText = locations.Count == 0 ? "—" : string.Join("、", locations);
    }

    /// <summary>原始数据行（编辑保存后由页面重建行集合）。</summary>
    public TimelineEventDto Dto { get; }

    /// <summary>事件主键。</summary>
    public long Id => Dto.Id;

    /// <summary>事件标题。</summary>
    public string Title => string.IsNullOrWhiteSpace(Dto.Title) ? "（未命名）" : Dto.Title;

    /// <summary>事件梗概（截断两行预览）。</summary>
    public string Description => Dto.Description;

    /// <summary>时间原文（AD-013：原样保留原样显示，永不改写）。</summary>
    public string StoryTimeRaw => Dto.StoryTimeRaw;

    /// <summary>时间展示文本：待定区哨兵固定文案；空白原文（仅先后关系）给固定徽标文案；其余显示原文。</summary>
    public string TimeDisplay
        => Dto.StorySortKey == 0
            ? "待定（未锚定）"
            : string.IsNullOrWhiteSpace(Dto.StoryTimeRaw) ? "（仅先后）" : Dto.StoryTimeRaw;

    /// <summary>精度徽标文字（Exact=精确 / Month=到月 / Fuzzy=模糊 / OrderOnly=仅排序）。</summary>
    public string PrecisionText => Dto.TimePrecision switch
    {
        TimePrecision.Exact => "精确",
        TimePrecision.Month => "到月",
        TimePrecision.OrderOnly => "仅排序",
        _ => "模糊",
    };

    /// <summary>是否待定区事件（key=0 哨兵，AD-026：置灰置顶、不参与轴定位）。</summary>
    public bool IsPending => Dto.StorySortKey == TimeKeyResolver.UnanchoredKey;

    /// <summary>是否模糊精度节点（浅色色带渲染，Modules/06 §3.2）。</summary>
    public bool IsFuzzyBand => Dto.TimePrecision is TimePrecision.Fuzzy or TimePrecision.OrderOnly && !IsPending;

    /// <summary>泳道故事线名（null = 未分组）。</summary>
    public string ArcDisplay => string.IsNullOrWhiteSpace(Dto.ArcName) ? "未分组" : Dto.ArcName;

    /// <summary>挂载章节标题（null = 纯规划事件）。</summary>
    public string ChapterDisplay => string.IsNullOrWhiteSpace(Dto.ChapterTitle) ? "未挂载" : Dto.ChapterTitle;

    /// <summary>挂载章节 id（跳正文用；null = 无）。</summary>
    public long? ChapterId => Dto.NarrativeChapterId;

    /// <summary>参与人物列（TimelineEventLink role=Participant 联表现值）。</summary>
    public string ParticipantsText { get; }

    /// <summary>发生地点列（role=Location 联表现值）。</summary>
    public string LocationsText { get; }

    /// <summary>关联词条数徽标（编辑面板再展开明细）。</summary>
    public int LinkCount { get; set; }
}

/// <summary>
/// 时间线泳道/纪元分段带 VM：线性视图（纪元分段带 + 待定区带）与分组视图（按故事线/按人物泳道）共用。
/// </summary>
public sealed class TimelineLaneVm
{
    /// <param name="title">带/泳道标题（纪元名 / 故事线名 / 人物名 / "待定区"）。</param>
    /// <param name="isPending">是否待定区带（置灰渲染，AD-026）。</param>
    /// <param name="isGroupLane">是否分组视图泳道（影响标头配色）。</param>
    public TimelineLaneVm(string title, bool isPending, bool isGroupLane = false)
    {
        Title = title;
        IsPending = isPending;
        IsGroupLane = isGroupLane;
    }

    /// <summary>带/泳道标题。</summary>
    public string Title { get; }

    /// <summary>是否待定区带（置灰置顶）。</summary>
    public bool IsPending { get; }

    /// <summary>是否分组泳道（按故事线/按人物）。</summary>
    public bool IsGroupLane { get; }

    /// <summary>带内/泳道内事件（按 story_sort_key → id 升序，服务层已排）。</summary>
    public ObservableCollection<TimelineEventRowVm> Events { get; } = new();
}

/// <summary>
/// 关联词条行 VM（编辑面板）：包装 <see cref="EntryBriefDto"/>，支持解除关联与跳设定库。
/// </summary>
public sealed class TimelineLinkRowVm
{
    /// <param name="brief">关联词条摘要（词条内容恒联表读现值，AD-012）。</param>
    public TimelineLinkRowVm(EntryBriefDto brief) => Brief = brief;

    /// <summary>摘要数据。</summary>
    public EntryBriefDto Brief { get; }

    /// <summary>词条主键。</summary>
    public long EntryId => Brief.EntryId;

    /// <summary>词条名（现值）。</summary>
    public string Name => Brief.Name;

    /// <summary>关联角色中文（Participant=参与人物 等）。</summary>
    public string RoleText => Brief.Role switch
    {
        TimelineRole.Participant => "参与人物",
        TimelineRole.Location => "地点",
        TimelineRole.Item => "物品",
        TimelineRole.Cause => "起因",
        TimelineRole.Result => "结果",
        _ => "其他",
    };
}

/// <summary>词条搜索候选行（词条选择器下拉用；仅承载 Id 与名称）。</summary>
public sealed record EntryCandidateVm(long EntryId, string TypeName, string Name)
{
    /// <summary>下拉展示文本（[类型] 名称）。</summary>
    public string Display => $"[{TypeName}] {Name}";
}

/// <summary>精度筛选下拉选项 VM（null = 全部精度）。</summary>
public sealed record PrecisionOptionVm(TimePrecision? Precision, string Name);

/// <summary>
/// 时间线页 VM（所属 Mojing.App/Modules/Timeline，M6 时间线一级导航真实页，Modules/06 全量）。
/// 职责：三视图切换（线性纪元带/事件列表/泳道分组）、过滤（纪元下推 SQL + 故事线下推 + 精度客户端过滤）、
/// 事件 CRUD（新建浮层复用右侧编辑面板）、排序键解析预览、事件↔词条关联（TimelineEventLink）、
/// 待定区哨兵（key=0 置灰置顶）、跳正文/跳设定库；订阅 TimelineChangedMessage / EntriesChangedMessage，
/// 页面 Unloaded 必须 Deactivate 退订（防泄漏纪律）。
/// 边界：数据全部经 ITimelineService / IChapterTreeService / IEntryService；Toast 经壳层；禁直连数据库。
/// </summary>
public partial class TimelineViewModel : ObservableObject,
    IRecipient<TimelineChangedMessage>, IRecipient<EntriesChangedMessage>
{
    private readonly ITimelineService _timeline;       // 时间线服务（Mojing.Data）
    private readonly IChapterTreeService _chapters;    // 卷章树服务（挂载章节下拉数据源）
    private readonly IEntryService _entries;           // 设定库词条服务（关联词条选择器数据源）
    private readonly IDialogService _dialogs;          // 对话框服务（删除确认/新建纪元命名）
    private readonly ILogWriter _log;                  // 应用日志
    private MainWindowViewModel? _shell;               // 壳层引用（组装根回填；Toast/跳转依赖）
    private bool _hooked;                              // 消息订阅护栏（Activate/Deactivate 配对，重复注册会抛异常）
    private List<StoryEraDto> _erasCache = new();      // 纪元缓存（排序带与编辑下拉共用）
    private List<TimelineEventDto> _allEventsCache = new(); // 全量事件缓存（锚点下拉/事件总数，不受视图过滤影响）
    private long _editingEventId;                      // 编辑器当前事件 id；0 = 新建模式

    /// <param name="timeline">时间线服务。</param>
    /// <param name="chapters">卷章树服务。</param>
    /// <param name="entries">词条服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public TimelineViewModel(
        ITimelineService timeline,
        IChapterTreeService chapters,
        IEntryService entries,
        IDialogService dialogs,
        ILogWriter log)
    {
        _timeline = timeline;
        _chapters = chapters;
        _entries = entries;
        _dialogs = dialogs;
        _log = log;
    }

    /// <summary>壳层回填（组装根一次性调用）：Toast 与跨页跳转依赖。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ==================== 页面状态 ====================

    /// <summary>是否已打开项目（未打开时整页引导回工作台）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>是否加载中（骨架态；局部刷新不置位）。</summary>
    [ObservableProperty]
    private bool _isLoading;

    /// <summary>当前视图：0=线性时间轴 / 1=事件列表 / 2=分组泳道（切换不丢过滤状态）。</summary>
    [ObservableProperty]
    private int _selectedViewIndex;

    /// <summary>分组视图二级切换：0=按故事线 / 1=按人物（Modules/06 §4 视图③）。</summary>
    [ObservableProperty]
    private int _groupModeIndex;

    /// <summary>纪元筛选下拉（null = 全部纪元；选择下推 SQL）。</summary>
    [ObservableProperty]
    private EraOptionVm? _selectedEra;

    /// <summary>故事线筛选（null = 全部故事线；下推 SQL）。</summary>
    [ObservableProperty]
    private ArcOptionVm? _selectedArc;

    /// <summary>精度筛选（null = 全部；仅客户端过滤展示，不下推）。</summary>
    [ObservableProperty]
    private PrecisionOptionVm? _selectedPrecision;

    /// <summary>仅看待定区事件（key=0 哨兵，AD-026 批量盘点入口）。</summary>
    [ObservableProperty]
    private bool _onlyPending;

    /// <summary>过滤结果计数（含待定区提示）。</summary>
    [ObservableProperty]
    private string _filterSummaryText = "";

    /// <summary>过滤结果是否非空（空态文案显隐）。</summary>
    [ObservableProperty]
    private bool _hasAnyRow;

    /// <summary>程序性回填筛选下拉时抑制重复过滤（护栏）。</summary>
    private bool _suppressFilterReload;

    /// <summary>精度筛选下拉选项（含"全部精度"首项）。</summary>
    public ObservableCollection<PrecisionOptionVm> PrecisionOptions { get; } = new()
    {
        new(null, "全部精度"),
        new(TimePrecision.Exact, "精确"),
        new(TimePrecision.Month, "到月"),
        new(TimePrecision.Fuzzy, "模糊"),
    };

    // ---- 集合 ----

    /// <summary>纪元下拉选项（含"全部纪元"首项）。</summary>
    public ObservableCollection<EraOptionVm> EraOptions { get; } = new();

    /// <summary>故事线下拉选项（含"全部故事线"首项）。</summary>
    public ObservableCollection<ArcOptionVm> ArcOptions { get; } = new();

    /// <summary>线性视图：待定区带（置顶）+ 各纪元分段带。</summary>
    public ObservableCollection<TimelineLaneVm> LinearLanes { get; } = new();

    /// <summary>列表视图行集合。</summary>
    public ObservableCollection<TimelineEventRowVm> ListRows { get; } = new();

    /// <summary>分组视图泳道（按故事线或按人物）。</summary>
    public ObservableCollection<TimelineLaneVm> GroupLanes { get; } = new();

    // ==================== 编辑面板（新建浮层复用同一面板） ====================

    /// <summary>编辑面板是否展开（点击事件行内编辑 / ＋新建事件浮层共用）。</summary>
    [ObservableProperty]
    private bool _isEditorOpen;

    /// <summary>编辑面板标题（新建事件 / 编辑事件）。</summary>
    [ObservableProperty]
    private string _editorTitle = "新建事件";

    /// <summary>编辑中：事件标题（必填）。</summary>
    [ObservableProperty]
    private string _editTitle = "";

    /// <summary>编辑中：时间原文（原样落库，六类输入任选）。</summary>
    [ObservableProperty]
    private string _editTimeRaw = "";

    /// <summary>编辑中：纪元 id（必选；默认当前纪元筛选）。</summary>
    [ObservableProperty]
    private long _editEraId;

    /// <summary>编辑中：锚点事件 id（相对时间强制锚点 AD-026；0 = 无锚点）。</summary>
    [ObservableProperty]
    private long _editAnchorEventId;

    /// <summary>编辑中：泳道故事线 id（0 = 未分组）。</summary>
    [ObservableProperty]
    private long _editArcId;

    /// <summary>编辑中：挂载章节 id（0 = 纯规划事件）。</summary>
    [ObservableProperty]
    private long _editChapterId;

    /// <summary>编辑中：事件梗概。</summary>
    [ObservableProperty]
    private string _editDescription = "";

    /// <summary>排序键解析预览（不落库，ResolveSortKeyAsync）。</summary>
    [ObservableProperty]
    private string _keyPreviewText = "";

    /// <summary>词条搜索关键词（关联词条选择器）。</summary>
    [ObservableProperty]
    private string _entrySearchText = "";

    /// <summary>词条搜索候选（下拉）。</summary>
    [ObservableProperty]
    private bool _isEntryPickerOpen;

    /// <summary>词条搜索候选集合。</summary>
    public ObservableCollection<EntryCandidateVm> EntryCandidates { get; } = new();

    /// <summary>选中的关联角色（TimelineEventLink.role）。</summary>
    [ObservableProperty]
    private TimelineRole _selectedRole = TimelineRole.Participant;

    /// <summary>关联角色下拉选项。</summary>
    public ObservableCollection<RoleOptionVm> RoleOptions { get; } = new()
    {
        new(TimelineRole.Participant, "参与人物"),
        new(TimelineRole.Location, "地点"),
        new(TimelineRole.Item, "物品"),
        new(TimelineRole.Cause, "起因"),
        new(TimelineRole.Result, "结果"),
        new(TimelineRole.Other, "其他"),
    };

    /// <summary>当前编辑事件的已关联词条（全部 role）。</summary>
    public ObservableCollection<TimelineLinkRowVm> LinkedEntries { get; } = new();

    // ---- 下拉数据源（编辑面板） ----

    /// <summary>编辑面板纪元下拉（不含"全部"）。</summary>
    public ObservableCollection<EraOptionVm> EditEraOptions { get; } = new();

    /// <summary>锚点事件下拉（全量事件；相对时间必需）。</summary>
    public ObservableCollection<AnchorOptionVm> AnchorOptions { get; } = new();

    /// <summary>泳道故事线下拉（含"未分组"首项）。</summary>
    public ObservableCollection<ArcOptionVm> EditArcOptions { get; } = new();

    /// <summary>挂载章节下拉（含"无（纯规划事件）"首项）。</summary>
    public ObservableCollection<ChapterOptionVm> EditChapterOptions { get; } = new();

    // ==================== 视图属性 ====================

    /// <summary>线性视图可见（视图切换）。</summary>
    public bool IsLinearVisible => SelectedViewIndex == 0;

    /// <summary>列表视图可见。</summary>
    public bool IsListVisible => SelectedViewIndex == 1;

    /// <summary>分组视图可见。</summary>
    public bool IsGroupVisible => SelectedViewIndex == 2;

    /// <summary>分组二级切换可见（仅分组视图）。</summary>
    public bool IsGroupModeVisible => SelectedViewIndex == 2;

    /// <summary>当前编辑事件是否为已有事件（决定关联词条区与删除按钮可见）。</summary>
    public bool IsEditingExisting => _editingEventId > 0;

    /// <summary>空态文本（Modules/06 §7 空态文案）。</summary>
    public string EmptyText => HasProject ? "还没有时间线事件 — 点击右上角「＋新建事件」，或从设定库把事件词条接入时间轴。" : "请先在工作台打开项目，再管理时间线。";

    /// <summary>视图切换 → 同步可见性。</summary>
    partial void OnSelectedViewIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsLinearVisible));
        OnPropertyChanged(nameof(IsListVisible));
        OnPropertyChanged(nameof(IsGroupVisible));
        OnPropertyChanged(nameof(IsGroupModeVisible));
    }

    /// <summary>编辑时间原文/锚点变化 → 刷新解析预览（ResolveSortKeyAsync 不落库）。</summary>
    partial void OnEditTimeRawChanged(string value) => _ = RefreshKeyPreviewAsync();
    partial void OnEditAnchorEventIdChanged(long value) => _ = RefreshKeyPreviewAsync();

    /// <summary>纪元/故事线/精度筛选变化 → 重新过滤（程序性回填时由护栏抑制）。</summary>
    partial void OnSelectedEraChanged(EraOptionVm? value) => TriggerFilterReload();
    partial void OnSelectedArcChanged(ArcOptionVm? value) => TriggerFilterReload();
    partial void OnSelectedPrecisionChanged(PrecisionOptionVm? value) => TriggerFilterReload();
    partial void OnOnlyPendingChanged(bool value) => TriggerFilterReload();
    partial void OnGroupModeIndexChanged(int value) => TriggerFilterReload();

    /// <summary>过滤触发（已打开项目且非程序性回填时重查）。</summary>
    private void TriggerFilterReload()
    {
        if (_suppressFilterReload || !HasProject)
        {
            return;
        }
        _ = ApplyFilterAsync();
    }

    // ==================== 生命周期 ====================

    /// <summary>页面激活（壳层导航切入 + 视图 Loaded 双入口）：装载项目态与数据；注册消息订阅。</summary>
    public void Activate()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        HookMessages();
        if (!opened)
        {
            ClearWorkspace();
            return;
        }
        _ = LoadAsync();
    }

    /// <summary>页面卸载（视图 Unloaded）：退订全部消息（防泄漏纪律：订阅页面关闭必须退订）。</summary>
    public void Deactivate()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _hooked = false;
    }

    /// <summary>注册变更广播订阅（护栏防重复注册——WeakReferenceMessenger 重复注册会抛异常）。</summary>
    private void HookMessages()
    {
        if (_hooked)
        {
            return;
        }
        WeakReferenceMessenger.Default.RegisterAll(this);
        _hooked = true;
    }

    /// <summary>清空工作区（未打开项目态）。</summary>
    private void ClearWorkspace()
    {
        LinearLanes.Clear();
        ListRows.Clear();
        GroupLanes.Clear();
        EraOptions.Clear();
        ArcOptions.Clear();
        FilterSummaryText = "";
        IsEditorOpen = false;
    }

    /// <summary>整页装载：纪元/故事线/章节/全量事件 + 应用过滤。失败给页面级提示（过滤失败不阻塞其余视图）。</summary>
    private async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            // 并行拉取四类基础数据：纪元 / 全量事件 / 卷章树 / 故事线（事件服务含故事线名，无需单独查故事线表）
            var erasTask = _timeline.GetErasAsync(CancellationToken.None);
            var eventsTask = _timeline.GetEventsAsync(new TimelineFilter(), CancellationToken.None);
            var treeTask = _chapters.GetTreeAsync(CancellationToken.None);
            await Task.WhenAll(erasTask, eventsTask, treeTask);

            _erasCache = erasTask.Result.ToList();
            _allEventsCache = eventsTask.Result.ToList();
            var chapters = treeTask.Result.Where(n => n.Kind == ChapterNodeKind.Chapter).ToList();

            RebuildEraOptions();
            RebuildArcOptions();
            RebuildChapterOptions(chapters);
            RebuildAnchorOptions();
            await ApplyFilterAsync();
        }
        catch (MojingException ex)
        {
            _log.Error("Timeline", "时间线装载失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Timeline", "时间线装载异常", ex);
            _shell?.ShowToast("时间线装载失败，请重试。", ToastLevel.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>重建纪元下拉（含"全部纪元"首项，保持选中项；程序性回填期间抑制过滤重触发）。</summary>
    private void RebuildEraOptions()
    {
        _suppressFilterReload = true;
        try
        {
            var keepId = SelectedEra?.Id;
            EraOptions.Clear();
            EraOptions.Add(new EraOptionVm(0, "全部纪元"));
            foreach (var era in _erasCache.OrderBy(e => e.SortOrder).ThenBy(e => e.Id))
            {
                EraOptions.Add(new EraOptionVm(era.Id, era.Name));
            }
            SelectedEra = EraOptions.FirstOrDefault(o => o.Id == keepId) ?? EraOptions[0];
            // 编辑面板纪元下拉（不含"全部"）
            var keepEdit = EditEraId;
            EditEraOptions.Clear();
            foreach (var era in _erasCache.OrderBy(e => e.SortOrder).ThenBy(e => e.Id))
            {
                EditEraOptions.Add(new EraOptionVm(era.Id, era.Name));
            }
            if (EditEraOptions.Any(o => o.Id == keepEdit))
            {
                EditEraId = keepEdit;
            }
        }
        finally
        {
            _suppressFilterReload = false;
        }
    }

    /// <summary>重建故事线筛选下拉（从事件行的 ArcId/ArcName 汇总去重；回填期间抑制过滤重触发）。</summary>
    private void RebuildArcOptions()
    {
        _suppressFilterReload = true;
        try
        {
            var keepId = SelectedArc?.Id;
            ArcOptions.Clear();
            ArcOptions.Add(new ArcOptionVm(0, "全部故事线"));
            foreach (var arc in _allEventsCache
                         .Where(e => e.ArcId is > 0)
                         .GroupBy(e => (e.ArcId!.Value, e.ArcName ?? ""))
                         .OrderBy(g => g.Key.Item1))
            {
                ArcOptions.Add(new ArcOptionVm(arc.Key.Item1, arc.Key.Item2));
            }
            SelectedArc = ArcOptions.FirstOrDefault(o => o.Id == keepId) ?? ArcOptions[0];
            // 编辑面板泳道下拉（含"未分组"）
            var keepEdit = EditArcId;
            EditArcOptions.Clear();
            EditArcOptions.Add(new ArcOptionVm(0, "未分组"));
            foreach (var arc in ArcOptions.Where(o => o.Id > 0))
            {
                EditArcOptions.Add(arc);
            }
            if (EditArcOptions.Any(o => o.Id == keepEdit))
            {
                EditArcId = keepEdit;
            }
        }
        finally
        {
            _suppressFilterReload = false;
        }
    }

    /// <summary>重建挂载章节下拉（含"无（纯规划事件）"首项；卷章树平铺章）。</summary>
    private void RebuildChapterOptions(List<ChapterNodeDto> chapters)
    {
        var keepId = EditChapterId;
        EditChapterOptions.Clear();
        EditChapterOptions.Add(new ChapterOptionVm(0, "无（纯规划事件）"));
        foreach (var chapter in chapters)
        {
            EditChapterOptions.Add(new ChapterOptionVm(chapter.Id, chapter.Title));
        }
        if (EditChapterOptions.Any(o => o.Id == keepId))
        {
            EditChapterId = keepId;
        }
    }

    /// <summary>重建锚点事件下拉（全量事件按排序键升序；相对时间解析依赖锚点，AD-026）。</summary>
    private void RebuildAnchorOptions()
    {
        var keepId = EditAnchorEventId;
        AnchorOptions.Clear();
        AnchorOptions.Add(new AnchorOptionVm(0, "（无锚点）"));
        foreach (var ev in _allEventsCache.OrderBy(e => e.StorySortKey).ThenBy(e => e.Id))
        {
            AnchorOptions.Add(new AnchorOptionVm(ev.Id, $"{ev.Title}（{(string.IsNullOrWhiteSpace(ev.StoryTimeRaw) ? "仅先后" : ev.StoryTimeRaw)}）"));
        }
        if (AnchorOptions.Any(o => o.Id == keepId))
        {
            EditAnchorEventId = keepId;
        }
    }

    /// <summary>
    /// 应用过滤并重建三视图数据：纪元/故事线下推 SQL（M6 §2 禁全量内存过滤——主要过滤条件已下推，
    /// 精度与"仅看待定"为展示级辅助过滤，在已下推结果上执行），随后并行拉取可见事件的关联词条。
    /// </summary>
    private async Task ApplyFilterAsync()
    {
        // 组装下推过滤条件（era/arc 下推 SQL；空集合 = 不过滤）
        var filter = new TimelineFilter(
            EraIds: SelectedEra is { Id: > 0 } ? new List<long> { SelectedEra.Id } : null,
            ArcIds: SelectedArc is { Id: > 0 } ? new List<long> { SelectedArc.Id } : null);

        IReadOnlyList<TimelineEventDto> events;
        try
        {
            events = await _timeline.GetEventsAsync(filter, CancellationToken.None);
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            return;
        }

        // 展示级过滤：精度 / 仅看待定（辅助筛选，不下推）
        var visible = events.AsEnumerable();
        if (SelectedPrecision?.Precision is { } precision)
        {
            visible = visible.Where(e => e.TimePrecision == precision);
        }
        if (OnlyPending)
        {
            visible = visible.Where(e => e.StorySortKey == 0);
        }
        var visibleList = visible.ToList();
        HasAnyRow = visibleList.Count > 0;

        // 并行拉取可见事件关联词条（联表读现值；限并发 8，防大批量事件拖垮 UI 线程池）
        var linkMap = await FetchLinkMapAsync(_timeline, visibleList);

        RebuildListRows(visibleList, linkMap);
        RebuildLinearLanes(visibleList, linkMap);
        RebuildGroupLanes(visibleList, linkMap);

        var pendingCount = visibleList.Count(e => e.StorySortKey == 0);
        FilterSummaryText = visibleList.Count == 0
            ? "无符合条件的事件"
            : $"共 {visibleList.Count} 个事件" + (pendingCount > 0 ? $"，其中待定区 {pendingCount} 个" : "");
    }

    /// <summary>并行拉取事件↔词条关联（限并发 8；单个失败不中断整体，该事件词条列显示"—"）。</summary>
    private static async Task<Dictionary<long, List<EntryBriefDto>>> FetchLinkMapAsync(
        ITimelineService timeline, IReadOnlyList<TimelineEventDto> events)
    {
        var map = new Dictionary<long, List<EntryBriefDto>>();
        if (events.Count == 0)
        {
            return map;
        }
        using var gate = new SemaphoreSlim(8);
        var tasks = events.Select(async ev =>
        {
            await gate.WaitAsync();
            try
            {
                var links = await timeline.GetLinkedEntriesAsync(ev.Id, CancellationToken.None);
                lock (map)
                {
                    map[ev.Id] = links.ToList();
                }
            }
            catch
            {
                // 单事件词条读取失败不阻塞视图（词条列降级为空）
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return map;
    }

    /// <summary>重建列表视图行。</summary>
    private void RebuildListRows(List<TimelineEventDto> events, Dictionary<long, List<EntryBriefDto>> linkMap)
    {
        ListRows.Clear();
        foreach (var ev in events) // 服务层已按 story_sort_key → id 升序返回
        {
            var links = linkMap.GetValueOrDefault(ev.Id, new List<EntryBriefDto>());
            var row = new TimelineEventRowVm(
                ev,
                links.Where(l => l.Role == TimelineRole.Participant).Select(l => l.Name).ToList(),
                links.Where(l => l.Role == TimelineRole.Location).Select(l => l.Name).ToList())
            {
                LinkCount = links.Count,
            };
            ListRows.Add(row);
        }
    }

    /// <summary>重建线性视图：待定区带（置顶置灰）+ 纪元分段带（M6 §3.2/§4 视图①）。</summary>
    private void RebuildLinearLanes(List<TimelineEventDto> events, Dictionary<long, List<EntryBriefDto>> linkMap)
    {
        LinearLanes.Clear();

        // 待定区带：key=0 哨兵事件恒置顶、置灰（AD-026），不参与纪元轴定位
        var pending = events.Where(e => e.StorySortKey == 0).ToList();
        if (pending.Count > 0)
        {
            var pendingLane = new TimelineLaneVm($"待定区（{pending.Count}）", isPending: true);
            foreach (var ev in pending)
            {
                pendingLane.Events.Add(MakeRow(ev, linkMap));
            }
            LinearLanes.Add(pendingLane);
        }

        // 纪元分段带：按纪元先后序（sort_order）排列，事件在带内按排序键横排
        var eraOrder = _erasCache.OrderBy(e => e.SortOrder).ThenBy(e => e.Id)
            .Select(e => (e.Id, e.Name)).ToDictionary(x => x.Id, x => x.Name);
        foreach (var group in events.Where(e => e.StorySortKey > 0).GroupBy(e => e.EraId))
        {
            var eraName = eraOrder.GetValueOrDefault(group.Key, $"纪元 #{group.Key}");
            var lane = new TimelineLaneVm($"{eraName}（{group.Count()}）", isPending: false);
            foreach (var ev in group.OrderBy(e => e.StorySortKey).ThenBy(e => e.Id))
            {
                lane.Events.Add(MakeRow(ev, linkMap));
            }
            LinearLanes.Add(lane);
        }
    }

    /// <summary>重建分组视图泳道：按故事线（arc_id，未分组单列）或按人物（Participant 词条，≤8 条）。</summary>
    private void RebuildGroupLanes(List<TimelineEventDto> events, Dictionary<long, List<EntryBriefDto>> linkMap)
    {
        GroupLanes.Clear();
        if (GroupModeIndex == 0)
        {
            // 按故事线：未分组事件归"未分组"泳道（M6 §4 视图③）
            foreach (var group in events
                         .GroupBy(e => (ArcId: e.ArcId ?? 0, ArcName: string.IsNullOrWhiteSpace(e.ArcName) ? "未分组" : e.ArcName!))
                         .OrderBy(g => g.Key.ArcId))
            {
                var lane = new TimelineLaneVm($"{group.Key.ArcName}（{group.Count()}）", isPending: false, isGroupLane: true);
                foreach (var ev in group.OrderBy(e => e.StorySortKey).ThenBy(e => e.Id))
                {
                    lane.Events.Add(MakeRow(ev, linkMap));
                }
                GroupLanes.Add(lane);
            }
        }
        else
        {
            // 按人物：选定人物词条各成一条泳道，事件按 Participant 链接重复出现（≤8 条渲染优化，M6 §4）
            var participants = events
                .SelectMany(e => linkMap.GetValueOrDefault(e.Id, new List<EntryBriefDto>())
                    .Where(l => l.Role == TimelineRole.Participant)
                    .Select(l => (EntryId: l.EntryId, Name: l.Name)))
                .Distinct()
                .OrderBy(p => p.EntryId)
                .Take(8)
                .ToList();
            foreach (var person in participants)
            {
                var lane = new TimelineLaneVm($"{person.Name}（出场 {events.Count(e => linkMap.GetValueOrDefault(e.Id, new List<EntryBriefDto>()).Any(l => l.EntryId == person.EntryId))}）", isPending: false, isGroupLane: true);
                foreach (var ev in events.Where(e => linkMap.GetValueOrDefault(e.Id, new List<EntryBriefDto>()).Any(l => l.EntryId == person.EntryId))
                             .OrderBy(e => e.StorySortKey).ThenBy(e => e.Id))
                {
                    lane.Events.Add(MakeRow(ev, linkMap));
                }
                GroupLanes.Add(lane);
            }
            if (participants.Count == 0)
            {
                GroupLanes.Add(new TimelineLaneVm("暂无人物泳道 — 先为事件关联「参与人物」词条", isPending: false, isGroupLane: true));
            }
        }
    }

    /// <summary>构造行 VM（带词条计数）。</summary>
    private static TimelineEventRowVm MakeRow(TimelineEventDto ev, Dictionary<long, List<EntryBriefDto>> linkMap)
    {
        var links = linkMap.GetValueOrDefault(ev.Id, new List<EntryBriefDto>());
        return new TimelineEventRowVm(
            ev,
            links.Where(l => l.Role == TimelineRole.Participant).Select(l => l.Name).ToList(),
            links.Where(l => l.Role == TimelineRole.Location).Select(l => l.Name).ToList())
        {
            LinkCount = links.Count,
        };
    }

    // ==================== 过滤命令 ====================

    /// <summary>手动刷新。</summary>
    [RelayCommand]
    private Task RefreshAsync() => HasProject ? LoadAsync() : Task.CompletedTask;

    /// <summary>回工作台引导按钮（未打开项目态）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();

    // ==================== 事件选择与跳转 ====================

    /// <summary>点击事件行/节点 → 选中并打开行内编辑面板（M6 §5.1"详情面板行内编辑"）。</summary>
    [RelayCommand]
    private async Task SelectEvent(object? parameter)
    {
        if (parameter is not TimelineEventRowVm row)
        {
            return;
        }
        _editingEventId = row.Id;
        EditorTitle = "编辑事件";
        EditTitle = row.Dto.Title;
        EditTimeRaw = row.Dto.StoryTimeRaw;
        EditEraId = row.Dto.EraId;
        EditAnchorEventId = 0; // 锚点仅为相对时间解析输入，不随事件持久化回显
        EditArcId = row.Dto.ArcId ?? 0;
        EditChapterId = row.Dto.NarrativeChapterId ?? 0;
        EditDescription = row.Dto.Description;
        IsEditorOpen = true;
        await ReloadLinkedEntriesAsync();
    }

    /// <summary>跳正文：挂载章节点击 → 壳层切写作台定位该章（JumpToChapter）。</summary>
    [RelayCommand]
    private async Task JumpToChapterAsync(object? parameter)
    {
        // 参数语义：列表行/编辑面板"跳转到挂载章节正文"按钮（无参数 = 取编辑中事件的挂载章）
        long? chapterId = parameter switch
        {
            TimelineEventRowVm row => row.ChapterId,
            long id => id,
            int id => id,
            _ => EditChapterId > 0 ? EditChapterId : null,
        };
        if (chapterId is not > 0)
        {
            _shell?.ShowToast("该事件未挂载章节（纯规划事件）。", ToastLevel.Info);
            return;
        }
        var shell = _shell;
        if (shell is null)
        {
            return;
        }
        await shell.JumpToChapterAsync(chapterId.Value);
    }

    /// <summary>打开事件词条：关联词条点击 → 跳设定库（JumpToEntry；A06 未交付前落占位页并提示）。</summary>
    [RelayCommand]
    private void OpenEntry(object? parameter)
    {
        var entryId = parameter switch
        {
            TimelineLinkRowVm link => link.EntryId,
            long id => id,
            int id => id,
            _ => 0L,
        };
        if (entryId <= 0)
        {
            return;
        }
        _shell?.OpenEntry(entryId);
    }

    // ==================== 新建/保存/删除 ====================

    /// <summary>＋新建事件：编辑面板切换为新建模式（浮层；era 默认当前纪元筛选）。</summary>
    [RelayCommand]
    private void NewEvent()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再新建事件。", ToastLevel.Warning);
            return;
        }
        _editingEventId = 0;
        EditorTitle = "新建事件";
        EditTitle = "";
        EditTimeRaw = "";
        EditEraId = SelectedEra is { Id: > 0 } ? SelectedEra.Id : EditEraOptions.FirstOrDefault()?.Id ?? 0;
        EditAnchorEventId = 0;
        EditArcId = 0;
        EditChapterId = 0;
        EditDescription = "";
        LinkedEntries.Clear();
        IsEditorOpen = true;
        OnPropertyChanged(nameof(IsEditingExisting));
        _ = RefreshKeyPreviewAsync();
    }

    /// <summary>保存事件（新建走 Create、已有走 Update；时间原文变更即由服务重解析排序键）。</summary>
    [RelayCommand]
    private async Task SaveEventAsync()
    {
        if (!HasProject)
        {
            return;
        }
        // 前置校验：标题必填 / 纪元必选（服务层同样校验，此处先拦减少弹错往返）
        if (string.IsNullOrWhiteSpace(EditTitle))
        {
            _shell?.ShowToast("请填写事件名称。", ToastLevel.Warning);
            return;
        }
        if (EditEraId <= 0)
        {
            _shell?.ShowToast("请选择所属纪元。", ToastLevel.Warning);
            return;
        }
        var edit = new TimelineEventEditDto(
            EraId: EditEraId,
            Title: EditTitle.Trim(),
            Description: EditDescription,
            StoryTimeRaw: string.IsNullOrWhiteSpace(EditTimeRaw) ? null : EditTimeRaw,
            AnchorEventId: EditAnchorEventId > 0 ? EditAnchorEventId : null,
            ArcId: EditArcId > 0 ? EditArcId : null,
            NarrativeChapterId: EditChapterId > 0 ? EditChapterId : null);
        try
        {
            if (_editingEventId > 0)
            {
                await _timeline.UpdateEventAsync(_editingEventId, edit, CancellationToken.None); // 原文变更即重解析 key
                _log.Info("Timeline", $"更新时间线事件 #{_editingEventId}：{edit.Title}");
            }
            else
            {
                var created = await _timeline.CreateEventAsync(edit, CancellationToken.None);
                _log.Info("Timeline", $"新建时间线事件 #{created.Id}：{edit.Title}");
            }
            _shell?.ShowToast("事件已保存。", ToastLevel.Info);
            IsEditorOpen = false;
            await LoadAsync(); // 保存后整体刷新（key 变化影响三视图排序）
        }
        catch (MojingException ex)
        {
            _log.Error("Timeline", "保存事件失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>删除事件（确认弹窗：级联清关联；挂载章保留仅解除挂载，M6 §5.1）。</summary>
    [RelayCommand]
    private async Task DeleteEventAsync()
    {
        if (_editingEventId <= 0)
        {
            return;
        }
        if (!_dialogs.Confirm("删除事件", $"确认删除事件「{EditTitle}」？\n其关联词条记录将一并清除；挂载章节保留，仅解除挂载。", "删除", danger: true))
        {
            return;
        }
        try
        {
            await _timeline.DeleteEventAsync(_editingEventId, CancellationToken.None);
            _log.Info("Timeline", $"删除时间线事件 #{_editingEventId}");
            _shell?.ShowToast("事件已删除。", ToastLevel.Info);
            IsEditorOpen = false;
            await LoadAsync();
        }
        catch (MojingException ex)
        {
            _log.Error("Timeline", "删除事件失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>关闭编辑面板。</summary>
    [RelayCommand]
    private void CloseEditor() => IsEditorOpen = false;

    // ==================== 纪元管理 ====================

    /// <summary>＋新建纪元（sortOrder ≤ 0 自动追加到末尾；服务端单事务并重算受影响事件 key）。</summary>
    [RelayCommand]
    private async Task NewEraAsync()
    {
        if (!HasProject || _dialogs is null)
        {
            return;
        }
        var result = _dialogs.ShowPrompt("新建纪元", "纪元名（如：永昌）");
        if (!result.Confirmed || string.IsNullOrWhiteSpace(result.Value))
        {
            return;
        }
        try
        {
            await _timeline.CreateEraAsync(result.Value.Trim(), 0, CancellationToken.None);
            _shell?.ShowToast("纪元已创建。", ToastLevel.Info);
            await LoadAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    // ==================== 关联词条 ====================

    /// <summary>词条搜索输入/按钮 → 候选下拉（SearchAsync 限 200 条；空白关键词给全部）。</summary>
    [RelayCommand]
    private async Task SearchEntriesAsync()
    {
        if (!IsEditingExisting)
        {
            _shell?.ShowToast("请先保存事件，再关联词条。", ToastLevel.Info);
            return;
        }
        try
        {
            var found = await _entries.SearchAsync(EntrySearchText?.Trim() ?? "", null, CancellationToken.None);
            EntryCandidates.Clear();
            foreach (var entry in found.Take(30))
            {
                EntryCandidates.Add(new EntryCandidateVm(entry.Id, TranslateEntryType(entry.Type), entry.Name));
            }
            IsEntryPickerOpen = EntryCandidates.Count > 0;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>关闭词条候选下拉。</summary>
    [RelayCommand]
    private void CloseEntryPicker() => IsEntryPickerOpen = false;

    /// <summary>关联词条（TimelineEventLink；重复关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task LinkEntryAsync(object? parameter)
    {
        if (parameter is not EntryCandidateVm candidate || _editingEventId <= 0)
        {
            return;
        }
        try
        {
            await _timeline.LinkEntryAsync(_editingEventId, candidate.EntryId, SelectedRole, CancellationToken.None);
            _log.Info("Timeline", $"事件 #{_editingEventId} 关联词条 #{candidate.EntryId}（{SelectedRole}）");
            IsEntryPickerOpen = false;
            await ReloadLinkedEntriesAsync();
            await ApplyFilterAsync(); // 人物/地点列随关联刷新
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>解除词条关联（未关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task UnlinkEntryAsync(object? parameter)
    {
        if (parameter is not TimelineLinkRowVm link || _editingEventId <= 0)
        {
            return;
        }
        try
        {
            await _timeline.UnlinkEntryAsync(_editingEventId, link.EntryId, link.Brief.Role, CancellationToken.None);
            _log.Info("Timeline", $"事件 #{_editingEventId} 解除词条 #{link.EntryId}");
            await ReloadLinkedEntriesAsync();
            await ApplyFilterAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>重载编辑面板的关联词条列表（全部 role）。</summary>
    private async Task ReloadLinkedEntriesAsync()
    {
        LinkedEntries.Clear();
        if (_editingEventId <= 0)
        {
            return;
        }
        try
        {
            var links = await _timeline.GetLinkedEntriesAsync(_editingEventId, CancellationToken.None);
            foreach (var link in links)
            {
                LinkedEntries.Add(new TimelineLinkRowVm(link));
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    // ==================== 解析预览 ====================

    /// <summary>刷新排序键解析预览（不落库；失败/未锚定 → 待定区提示，M6 §5.2）。</summary>
    private async Task RefreshKeyPreviewAsync()
    {
        if (!IsEditorOpen)
        {
            return;
        }
        try
        {
            var key = await _timeline.ResolveSortKeyAsync(
                string.IsNullOrWhiteSpace(EditTimeRaw) ? null : EditTimeRaw,
                EditAnchorEventId > 0 ? EditAnchorEventId : null,
                CancellationToken.None);
            KeyPreviewText = key == 0
                ? "解析预览：进入待定区（相对时间需锚点 / 时间原文无法识别）"
                : "解析预览：解析成功，将按时间先后排列。";
        }
        catch
        {
            KeyPreviewText = "解析预览暂不可用（服务异常）。";
        }
    }

    // ==================== 消息接收 ====================

    /// <summary>时间线变更广播（本页自身操作也触发）：整体重载（key 变化影响排序）。</summary>
    public void Receive(TimelineChangedMessage message)
        => RunOnUi(() => { if (HasProject) { _ = LoadAsync(); } });

    /// <summary>词条变更广播：词条名/删除影响关联列现值 → 重载（联表读现值天然一致，M6 §6.3）。</summary>
    public void Receive(EntriesChangedMessage message)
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

    /// <summary>词条类型枚举名 → 中文。</summary>
    private static string TranslateEntryType(string type) => type switch
    {
        "Character" => "人物",
        "Location" => "地点",
        "Organization" => "组织",
        "Item" => "物品",
        "Event" => "事件",
        "Concept" => "概念",
        _ => type,
    };
}

/// <summary>纪元下拉选项 VM。</summary>
public sealed record EraOptionVm(long Id, string Name);

/// <summary>故事线下拉选项 VM。</summary>
public sealed record ArcOptionVm(long Id, string Name);

/// <summary>锚点事件下拉选项 VM。</summary>
public sealed record AnchorOptionVm(long Id, string Display);

/// <summary>章节下拉选项 VM。</summary>
public sealed record ChapterOptionVm(long Id, string Title);

/// <summary>关联角色下拉选项 VM。</summary>
public sealed record RoleOptionVm(TimelineRole Role, string Name);
