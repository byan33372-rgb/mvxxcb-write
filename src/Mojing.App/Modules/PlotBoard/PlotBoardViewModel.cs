using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Messages;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.PlotBoard;

/// <summary>关联条目 Chip（卡片↔章节 / 卡片↔事件 / 伏笔↔词条共用展示）：id + 展示标题。</summary>
public sealed record LinkedChipVm(long Id, string Title);

/// <summary>
/// 剧情卡看板行 VM：包装 <see cref="PlotCardDto"/> 并派生展示字段。
/// 左侧色条 = 故事线色（AD-035）；关联章节/事件以 Chip 呈现（标题联表读现值）。
/// </summary>
public sealed partial class PlotCardItemVm : ObservableObject
{
    /// <param name="dto">剧情卡数据行。</param>
    /// <param name="arcColor">故事线色块 HEX（看板泳道色条）。</param>
    /// <param name="chapterChips">关联章节 Chip（标题经卷章树解析）。</param>
    /// <param name="eventChips">关联时间轴事件 Chip（标题经时间线事件解析）。</param>
    public PlotCardItemVm(PlotCardDto dto, string arcColor, IReadOnlyList<LinkedChipVm> chapterChips, IReadOnlyList<LinkedChipVm> eventChips)
    {
        Dto = dto;
        ArcColor = arcColor;
        ChapterChips = chapterChips;
        EventChips = eventChips;
    }

    /// <summary>原始数据行。</summary>
    public PlotCardDto Dto { get; }

    /// <summary>卡片主键。</summary>
    public long Id => Dto.Id;

    /// <summary>卡片标题。</summary>
    public string Title => string.IsNullOrWhiteSpace(Dto.Title) ? "（未命名）" : Dto.Title;

    /// <summary>卡片梗概（两行预览截断）。</summary>
    public string ContentPreview
    {
        get
        {
            var text = Dto.Content?.ReplaceLineEndings(" ") ?? "";
            return text.Length <= 80 ? text : text[..80] + "…";
        }
    }

    /// <summary>所属故事线 id。</summary>
    public long ArcId => Dto.ArcId;

    /// <summary>所属故事线名。</summary>
    public string ArcName => Dto.ArcName;

    /// <summary>故事线色块 HEX（看板左色条）。</summary>
    public string ArcColor { get; }

    /// <summary>完成状态（AD-010 四态）。</summary>
    public PlotCardStatus Status => Dto.Status;

    /// <summary>列内顺序。</summary>
    public int SortOrder => Dto.SortOrder;

    /// <summary>关联章节 Chip（CardLink；点击跳正文，P-03）。</summary>
    public IReadOnlyList<LinkedChipVm> ChapterChips { get; }

    /// <summary>关联事件 Chip（PlotCardEventLink，AD-061）。</summary>
    public IReadOnlyList<LinkedChipVm> EventChips { get; }

    /// <summary>是否已满足"已定稿"前置（至少关联 1 章，P-03）——用于拖拽前 UI 提示与右键菜单徽标。</summary>
    public bool CanGoFinal => Dto.ChapterIds.Count > 0;

    /// <summary>Chip 区可见性（无关联时隐藏，避免空占位）。</summary>
    public bool HasChips => ChapterChips.Count > 0 || EventChips.Count > 0;

    /// <summary>是否为跳转定位目标（JumpToPlotCardMessage 到达时唯一置真，看板描边高亮，Modules/11 §4）。</summary>
    [ObservableProperty]
    private bool _isJumpTarget;
}

/// <summary>看板列内"故事线泳道"分组：同列内按故事线聚合卡片（色条 = 故事线色，Modules/07 §6.1）。</summary>
public sealed class PlotLaneGroupVm
{
    /// <param name="arcId">故事线 id（0 = 未归属兜底组）。</param>
    /// <param name="arcName">故事线名。</param>
    /// <param name="arcColor">故事线色。</param>
    public PlotLaneGroupVm(long arcId, string arcName, string arcColor)
    {
        ArcId = arcId;
        ArcName = arcName;
        ArcColor = arcColor;
    }

    /// <summary>故事线 id。</summary>
    public long ArcId { get; }

    /// <summary>泳道标题（故事线名）。</summary>
    public string ArcName { get; }

    /// <summary>泳道色（HEX）。</summary>
    public string ArcColor { get; }

    /// <summary>该泳道在该列下的卡片。</summary>
    public ObservableCollection<PlotCardItemVm> Cards { get; } = new();
}

/// <summary>看板列 VM：一列 = 一个状态（构思/已写/已定稿/弃置），列内按故事线泳道分组。</summary>
public sealed class PlotColumnVm
{
    /// <param name="status">列状态。</param>
    /// <param name="displayName">列中文名。</param>
    /// <param name="lanes">列内泳道（按故事线）。</param>
    public PlotColumnVm(PlotCardStatus status, string displayName, ObservableCollection<PlotLaneGroupVm> lanes)
    {
        Status = status;
        DisplayName = displayName;
        Lanes = lanes;
    }

    /// <summary>列状态。</summary>
    public PlotCardStatus Status { get; }

    /// <summary>是否弃置列（列头红色态与容器显隐触发器依据）。</summary>
    public bool IsDiscarded => Status == PlotCardStatus.Discarded;

    /// <summary>列中文名。</summary>
    public string DisplayName { get; }

    /// <summary>列内泳道分组。</summary>
    public ObservableCollection<PlotLaneGroupVm> Lanes { get; }

    /// <summary>列内卡片总数（列头徽标）。</summary>
    public int CardCount => Lanes.Sum(l => l.Cards.Count);
}

/// <summary>
/// 伏笔行 VM：包装 <see cref="ForeshadowDto"/> 并派生五态展示（AD-046：色点 + 中文态名）。
/// </summary>
public sealed class ForeshadowRowVm
{
    /// <param name="dto">伏笔数据行。</param>
    public ForeshadowRowVm(ForeshadowDto dto) => Dto = dto;

    /// <summary>原始数据行（流转后由页面重建）。</summary>
    public ForeshadowDto Dto { get; }

    /// <summary>伏笔主键。</summary>
    public long Id => Dto.Id;

    /// <summary>伏笔名称。</summary>
    public string Title => Dto.Title;

    /// <summary>伏笔内容设计。</summary>
    public string Description => Dto.Description;

    /// <summary>当前状态（五态枚举）。</summary>
    public ForeshadowStatus Status => Dto.Status;

    /// <summary>状态中文名（AD-046：未埋设/已埋设/待回收/已回收/已废弃）。</summary>
    public string StatusText => Dto.Status switch
    {
        ForeshadowStatus.Planned => "未埋设",
        ForeshadowStatus.Planted => "已埋设",
        ForeshadowStatus.PendingPayoff => "待回收",
        ForeshadowStatus.PaidOff => "已回收",
        ForeshadowStatus.Abandoned => "已废弃",
        _ => Dto.Status.ToString(),
    };

    /// <summary>状态色点资源键（次级文字=未埋设 / accent=已埋设 / warning=待回收 / accent强=已回收 / error=已废弃）。</summary>
    public string StatusColorKey => Dto.Status switch
    {
        ForeshadowStatus.Planned => "TextSecondaryBrush",
        ForeshadowStatus.Planted => "AccentBrush",
        ForeshadowStatus.PendingPayoff => "WarningBrush",
        ForeshadowStatus.PaidOff => "TextSecondaryStrongBrush",
        ForeshadowStatus.Abandoned => "ErrorBrush",
        _ => "TextSecondaryBrush",
    };

    /// <summary>埋设章节展示（未登记时占位）。</summary>
    public string PlantChapterDisplay => string.IsNullOrWhiteSpace(Dto.PlantChapterTitle) ? "未登记" : Dto.PlantChapterTitle!;

    /// <summary>预计回收章节展示。</summary>
    public string ExpectedPayoffDisplay => Dto.ExpectedPayoffChapterId is null ? "未计划" : "已计划";

    /// <summary>预计回收章节 id（跳正文用）。</summary>
    public long? ExpectedPayoffChapterId => Dto.ExpectedPayoffChapterId;

    /// <summary>实际回收章节展示（仅已回收态有值）。</summary>
    public string PayoffChapterDisplay => string.IsNullOrWhiteSpace(Dto.PayoffChapterTitle) ? "—" : Dto.PayoffChapterTitle!;

    /// <summary>实际回收章节 id。</summary>
    public long? PayoffChapterId => Dto.PayoffChapterId;

    /// <summary>埋设章节 id（跳正文用）。</summary>
    public long? PlantChapterId => Dto.PlantChapterId;

    /// <summary>备注/审计（追加写）。</summary>
    public string Note => Dto.Note;

    /// <summary>关联词条 id 集（名称经词条服务解析）。</summary>
    public IReadOnlyList<long> EntryIds => Dto.EntryIds;
}

/// <summary>伏笔状态筛选项（null = 全部）。</summary>
public sealed record ForeshadowFilterOptionVm(ForeshadowStatus? Status, string Name);

/// <summary>
/// 剧情规划页 VM（所属 Mojing.App/Modules/PlotBoard，M7 一级导航真实页，Modules/07 全量）。
/// 职责：卡片看板三列（构思/已写/已定稿）+ 弃置折叠列、列内故事线泳道、拖拽/右键等价流转（MoveCardAsync 单事务落库，
/// 失败 Toast 回弹原位）、卡片编辑（标题/内容/关联章节 Chip/关联事件 Chip）、伏笔页签（五态列表 + 流转按钮 +
/// 未回收盘点 + 词条关联）、卡↔章双向跳转。
/// 数据红线：看板全部读真实数据库，任何流转必须落库后 UI 才呈现（Modules/07 §6.2）。
/// 订阅 CardStatusChangedMessage / ForeshadowChangedMessage；页面 Unloaded 必须 Deactivate 退订。
/// </summary>
public partial class PlotBoardViewModel : ObservableObject,
    IRecipient<CardStatusChangedMessage>, IRecipient<ForeshadowChangedMessage>,
    IRecipient<JumpToPlotCardMessage>, IRecipient<JumpToForeshadowMessage>
{
    private readonly IPlotBoardService _plots;          // 剧情规划服务（Mojing.Data）
    private readonly IForeshadowService _foreshadows;   // 伏笔台账服务
    private readonly ITimelineService _timeline;        // 时间线服务（关联事件标题/下拉数据源）
    private readonly IChapterTreeService _chapters;     // 卷章树服务（关联章节下拉/标题解析）
    private readonly IEntryService _entries;            // 词条服务（伏笔关联词条选择器）
    private readonly IDialogService _dialogs;           // 对话框服务（新建故事线/确认弹窗）
    private readonly ILogWriter _log;                   // 应用日志
    private MainWindowViewModel? _shell;                // 壳层引用（Toast/跳正文）
    private bool _hooked;                               // 消息订阅护栏
    private List<StoryArcDto> _arcsCache = new();       // 故事线缓存（色块/名解析）
    private Dictionary<long, string> _chapterTitles = new(); // 章节 id → 标题映射（Chip 展示）
    private Dictionary<long, string> _eventTitles = new();   // 事件 id → 标题映射（Chip 展示）
    private Dictionary<long, string> _entryNames = new();    // 词条 id → 名称映射（伏笔词条 Chip 展示）
    private long _editingCardId;                        // 卡片编辑器当前 id；0 = 新建卡
    private long _editingForeshadowId;                  // 伏笔编辑器当前 id；0 = 新建伏笔
    private bool _suppressFilterReload;                 // 程序性回填筛选时抑制重复装载

    /// <param name="plots">剧情规划服务。</param>
    /// <param name="foreshadows">伏笔服务。</param>
    /// <param name="timeline">时间线服务。</param>
    /// <param name="chapters">卷章树服务。</param>
    /// <param name="entries">词条服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public PlotBoardViewModel(
        IPlotBoardService plots,
        IForeshadowService foreshadows,
        ITimelineService timeline,
        IChapterTreeService chapters,
        IEntryService entries,
        IDialogService dialogs,
        ILogWriter log)
    {
        _plots = plots;
        _foreshadows = foreshadows;
        _timeline = timeline;
        _chapters = chapters;
        _entries = entries;
        _dialogs = dialogs;
        _log = log;

        // 看板四列（AD-010）：构思/已写/已定稿 + 弃置（默认折叠，AD-010 常驻特殊区）
        IdeaColumn = new PlotColumnVm(PlotCardStatus.Idea, "构思", new ObservableCollection<PlotLaneGroupVm>());
        DraftedColumn = new PlotColumnVm(PlotCardStatus.Drafted, "已写", new ObservableCollection<PlotLaneGroupVm>());
        FinalColumn = new PlotColumnVm(PlotCardStatus.Final, "已定稿", new ObservableCollection<PlotLaneGroupVm>());
        DiscardedColumn = new PlotColumnVm(PlotCardStatus.Discarded, "弃置", new ObservableCollection<PlotLaneGroupVm>());
        Columns.Add(IdeaColumn);
        Columns.Add(DraftedColumn);
        Columns.Add(FinalColumn);
        Columns.Add(DiscardedColumn);
    }

    /// <summary>壳层回填（组装根一次性调用）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ==================== 页面状态 ====================

    /// <summary>是否已打开项目。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>是否加载中。</summary>
    [ObservableProperty]
    private bool _isLoading;

    /// <summary>页签：0=卡片看板 / 1=伏笔管理（UX/03 §11 并入本页）。</summary>
    [ObservableProperty]
    private int _selectedTabIndex;

    /// <summary>故事线筛选（null = 全部故事线；影响看板与伏笔无关）。</summary>
    [ObservableProperty]
    private ArcFilterOptionVm? _selectedArcFilter;

    /// <summary>弃置列是否展开（默认折叠，AD-010）。</summary>
    [ObservableProperty]
    private bool _isDiscardedExpanded;

    /// <summary>看板列：构思 / 已写 / 已定稿 / 弃置。</summary>
    public PlotColumnVm IdeaColumn { get; }
    public PlotColumnVm DraftedColumn { get; }
    public PlotColumnVm FinalColumn { get; }
    public PlotColumnVm DiscardedColumn { get; }

    /// <summary>看板列集合（顺序 = 列序；弃置列展开态由视图层显隐控制）。</summary>
    public ObservableCollection<PlotColumnVm> Columns { get; } = new();

    /// <summary>看板统计条（Modules/07 §6.1：卡片总数·已定稿率）。</summary>
    [ObservableProperty]
    private string _boardSummaryText = "";

    /// <summary>故事线筛选下拉（含"全部故事线"）。</summary>
    public ObservableCollection<ArcFilterOptionVm> ArcFilterOptions { get; } = new();

    /// <summary>卡片编辑器故事线下拉（不含"全部"）。</summary>
    public ObservableCollection<ArcFilterOptionVm> EditArcOptions { get; } = new();

    // ==================== 卡片编辑器 ====================

    /// <summary>卡片编辑面板是否展开（新建卡浮层复用）。</summary>
    [ObservableProperty]
    private bool _isCardEditorOpen;

    /// <summary>卡片编辑器标题（新建剧情卡 / 编辑剧情卡）。</summary>
    [ObservableProperty]
    private string _cardEditorTitle = "新建剧情卡";

    /// <summary>编辑中：卡片标题（必填）。</summary>
    [ObservableProperty]
    private string _editCardTitle = "";

    /// <summary>编辑中：卡片梗概。</summary>
    [ObservableProperty]
    private string _editCardContent = "";

    /// <summary>编辑中：所属故事线 id。</summary>
    [ObservableProperty]
    private long _editCardArcId;

    /// <summary>编辑中：待添加章节下拉选中 id。</summary>
    [ObservableProperty]
    private long _editCardChapterId;

    /// <summary>编辑中：待添加事件下拉选中 id。</summary>
    [ObservableProperty]
    private long _editCardEventId;

    /// <summary>编辑卡的关联章节 Chip。</summary>
    public ObservableCollection<LinkedChipVm> EditCardChapterChips { get; } = new();

    /// <summary>编辑卡的关联事件 Chip。</summary>
    public ObservableCollection<LinkedChipVm> EditCardEventChips { get; } = new();

    /// <summary>章节添加下拉（卷章树全部章）。</summary>
    public ObservableCollection<LinkedChipVm> ChapterPickOptions { get; } = new();

    /// <summary>事件添加下拉（全量时间线事件）。</summary>
    public ObservableCollection<LinkedChipVm> EventPickOptions { get; } = new();

    /// <summary>当前编辑卡是否已有卡片（决定保存走 Update / Create）。</summary>
    public bool IsEditingCardExisting => _editingCardId > 0;

    /// <summary>右键菜单"移到…"的目标卡（右键按下时由视图转发）。</summary>
    public PlotCardItemVm? ContextCard { get; set; }

    // ==================== 伏笔页签 ====================

    /// <summary>伏笔状态筛选（null = 全部）。</summary>
    [ObservableProperty]
    private ForeshadowFilterOptionVm? _selectedForeshadowFilter;

    /// <summary>伏笔筛选下拉。</summary>
    public ObservableCollection<ForeshadowFilterOptionVm> ForeshadowFilterOptions { get; } = new()
    {
        new(null, "全部状态"),
        new(ForeshadowStatus.Planned, "未埋设"),
        new(ForeshadowStatus.Planted, "已埋设"),
        new(ForeshadowStatus.PendingPayoff, "待回收"),
        new(ForeshadowStatus.PaidOff, "已回收"),
        new(ForeshadowStatus.Abandoned, "已废弃"),
    };

    /// <summary>伏笔列表行。</summary>
    public ObservableCollection<ForeshadowRowVm> ForeshadowRows { get; } = new();

    /// <summary>未回收伏笔盘点（P-05 被动检查；打开页签时即时计算）。</summary>
    public ObservableCollection<ForeshadowRowVm> UnpaidReminders { get; } = new();

    /// <summary>盘点横条文本（无提醒时隐藏）。</summary>
    [ObservableProperty]
    private string _reminderText = "";

    // ---- 伏笔编辑器 ----

    /// <summary>伏笔编辑面板是否展开。</summary>
    [ObservableProperty]
    private bool _isForeshadowEditorOpen;

    /// <summary>伏笔编辑器标题。</summary>
    [ObservableProperty]
    private string _foreshadowEditorTitle = "新建伏笔";

    /// <summary>编辑中：伏笔名称（必填）。</summary>
    [ObservableProperty]
    private string _editForeshadowTitle = "";

    /// <summary>编辑中：伏笔内容设计。</summary>
    [ObservableProperty]
    private string _editForeshadowDescription = "";

    /// <summary>编辑中：埋设章 id（新建必填，服务层校验）。</summary>
    [ObservableProperty]
    private long _editPlantChapterId;

    /// <summary>编辑中：预计回收章 id（可空）。</summary>
    [ObservableProperty]
    private long _editExpectedPayoffChapterId;

    /// <summary>标记已回收所用：回收章 id（PaidOff 必填）。</summary>
    [ObservableProperty]
    private long _payoffChapterPickId;

    /// <summary>备注/废弃原因/回退审计输入。</summary>
    [ObservableProperty]
    private string _editForeshadowNote = "";

    /// <summary>选中伏笔的当前状态（驱动流转按钮可见性）。</summary>
    [ObservableProperty]
    private ForeshadowStatus _selectedForeshadowStatus = ForeshadowStatus.Planned;

    /// <summary>选中伏笔 id（0 = 未选中）。</summary>
    public bool IsForeshadowSelected => _editingForeshadowId > 0;

    /// <summary>选中伏笔的状态中文名（编辑器标题旁徽标）。</summary>
    public string SelectedForeshadowStatusText => SelectedForeshadowStatus switch
    {
        ForeshadowStatus.Planned => "未埋设",
        ForeshadowStatus.Planted => "已埋设",
        ForeshadowStatus.PendingPayoff => "待回收",
        ForeshadowStatus.PaidOff => "已回收",
        ForeshadowStatus.Abandoned => "已废弃",
        _ => SelectedForeshadowStatus.ToString(),
    };

    /// <summary>伏笔关联词条 Chip。</summary>
    public ObservableCollection<LinkedChipVm> EditForeshadowEntryChips { get; } = new();

    /// <summary>伏笔词条搜索候选。</summary>
    public ObservableCollection<LinkedChipVm> EntryPickOptions { get; } = new();

    /// <summary>词条搜索词。</summary>
    [ObservableProperty]
    private string _entrySearchText = "";

    /// <summary>伏笔词条选择器是否展开。</summary>
    [ObservableProperty]
    private bool _isEntryPickerOpen;

    // ---- 复用下拉 ----

    /// <summary>章节下拉（伏笔编辑器埋设/预计/回收共用 + 卡片添加章共用同一数据）。</summary>
    public ObservableCollection<LinkedChipVm> ChapterOptions { get; } = new();

    // ==================== 视图派生属性 ====================

    /// <summary>看板页签可见。</summary>
    public bool IsBoardVisible => SelectedTabIndex == 0;

    /// <summary>伏笔页签可见。</summary>
    public bool IsForeshadowVisible => SelectedTabIndex == 1;

    /// <summary>伏笔当前状态允许"标记已埋设"（Planned→Planted；PendingPayoff/Abandoned→救回）。</summary>
    public bool CanMarkPlanted => SelectedForeshadowStatus is ForeshadowStatus.Planned or ForeshadowStatus.PendingPayoff or ForeshadowStatus.Abandoned;

    /// <summary>允许"标记待回收"（Planted→PendingPayoff；PaidOff/Abandoned→回退/救回）。</summary>
    public bool CanMarkPendingPayoff => SelectedForeshadowStatus is ForeshadowStatus.Planted or ForeshadowStatus.PaidOff or ForeshadowStatus.Abandoned;

    /// <summary>允许"标记已回收"（Planted/PendingPayoff→PaidOff；回收章必选）。</summary>
    public bool CanMarkPaid => SelectedForeshadowStatus is ForeshadowStatus.Planted or ForeshadowStatus.PendingPayoff;

    /// <summary>允许"废弃"（Planted/PendingPayoff→Abandoned；note 必填）。</summary>
    public bool CanMarkDropped => SelectedForeshadowStatus is ForeshadowStatus.Planted or ForeshadowStatus.PendingPayoff;

    /// <summary>伏笔空态文案。</summary>
    public string ForeshadowEmptyText => "还没有登记伏笔 — 埋设伏笔后在此记账。";

    /// <summary>页签切换 → 同步可见性。</summary>
    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsBoardVisible));
        OnPropertyChanged(nameof(IsForeshadowVisible));
    }

    /// <summary>选中伏笔状态变化 → 刷新流转按钮可见性与状态徽标。</summary>
    partial void OnSelectedForeshadowStatusChanged(ForeshadowStatus value)
    {
        OnPropertyChanged(nameof(CanMarkPlanted));
        OnPropertyChanged(nameof(CanMarkPendingPayoff));
        OnPropertyChanged(nameof(CanMarkPaid));
        OnPropertyChanged(nameof(CanMarkDropped));
        OnPropertyChanged(nameof(SelectedForeshadowStatusText));
    }

    /// <summary>故事线筛选变化 → 重载看板（下推 GetCardsAsync(arcId)）。</summary>
    partial void OnSelectedArcFilterChanged(ArcFilterOptionVm? value)
    {
        if (!_suppressFilterReload && HasProject)
        {
            _ = LoadBoardAsync();
        }
    }

    // ==================== 生命周期 ====================

    /// <summary>页面激活（壳层导航 + 视图 Loaded）：装载项目态与数据；注册消息订阅。</summary>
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

    // ==================== 跨页跳转定位（Modules/11 §4 JumpToPlotCard / JumpToForeshadow） ====================

    /// <summary>
    /// 跳转剧情卡定位（发作者：全局搜索/壳层 JumpToPlotCardAsync，看板已装载）：
    /// 切看板页签 → 展开弃置列（目标可能在弃置）→ 唯一置跳转高亮 → Toast 反馈。
    /// </summary>
    public void Receive(JumpToPlotCardMessage message)
    {
        SelectedTabIndex = 0;
        IsDiscardedExpanded = true; // 弃置列默认折叠：目标落在弃置时先展开保证可见（AD-010）
        PlotCardItemVm? target = null;
        foreach (var column in Columns)
        {
            foreach (var lane in column.Lanes)
            {
                foreach (var card in lane.Cards)
                {
                    var hit = card.Id == message.CardId;
                    card.IsJumpTarget = hit; // 先清后置：其余卡一律摘除高亮
                    if (hit)
                    {
                        target = card;
                    }
                }
            }
        }
        if (target is null)
        {
            _shell?.ShowToast("未在看板中找到该剧情卡（可能已被删除）。", ToastLevel.Warning);
            return;
        }
        _shell?.ShowToast($"已定位剧情卡「{target.Title}」（{target.ArcName}）。");
    }

    /// <summary>
    /// 跳转伏笔定位（发作者：全局搜索/壳层 JumpToForeshadowAsync，伏笔列表已装载）：
    /// 切伏笔页签 → 复用既有行点击逻辑打开编辑面板即定位（Modules/07 §5 行交互）。
    /// </summary>
    public void Receive(JumpToForeshadowMessage message)
    {
        SelectedTabIndex = 1;
        var row = ForeshadowRows.FirstOrDefault(r => r.Id == message.ForeshadowId);
        if (row is null)
        {
            _shell?.ShowToast("未找到该伏笔（可能已被删除）。", ToastLevel.Warning);
            return;
        }
        SelectForeshadowCommand.Execute(row); // 复用行点击：打开编辑面板呈现完整信息即"定位"
        _shell?.ShowToast($"已定位伏笔「{row.Title}」。");
    }

    /// <summary>清空工作区（未打开项目态）。</summary>
    private void ClearWorkspace()
    {
        foreach (var column in new[] { IdeaColumn, DraftedColumn, FinalColumn, DiscardedColumn })
        {
            column.Lanes.Clear();
        }
        ForeshadowRows.Clear();
        UnpaidReminders.Clear();
        BoardSummaryText = "";
    }

    /// <summary>整页装载：基础数据（故事线/章节/事件/词条）→ 看板 + 伏笔。</summary>
    private async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            // 基础数据并行拉取：故事线 / 卷章树 / 全量事件 / 全量词条（名称映射，限 200 条）
            var arcsTask = _plots.GetArcsAsync(CancellationToken.None);
            var treeTask = _chapters.GetTreeAsync(CancellationToken.None);
            var eventsTask = _timeline.GetEventsAsync(new TimelineFilter(), CancellationToken.None);
            var entriesTask = _entries.SearchAsync("", null, CancellationToken.None);
            await Task.WhenAll(arcsTask, treeTask, eventsTask, entriesTask);

            _arcsCache = arcsTask.Result.ToList();
            _chapterTitles = treeTask.Result.Where(n => n.Kind == ChapterNodeKind.Chapter)
                .ToDictionary(n => (long)n.Id, n => n.Title);
            _eventTitles = eventsTask.Result.ToDictionary(e => e.Id, e => e.Title);
            _entryNames = entriesTask.Result.ToDictionary(e => (long)e.Id, e => e.Name);

            RebuildArcFilterOptions();
            RebuildChapterOptions();
            RebuildEventOptions();
            await LoadBoardAsync();
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _log.Error("PlotBoard", "剧情规划装载失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("PlotBoard", "剧情规划装载异常", ex);
            _shell?.ShowToast("剧情规划装载失败，请重试。", ToastLevel.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>重建故事线筛选下拉（含"全部故事线"首项；回填期间抑制重触发）。</summary>
    private void RebuildArcFilterOptions()
    {
        _suppressFilterReload = true;
        try
        {
            var keepId = SelectedArcFilter?.Id;
            ArcFilterOptions.Clear();
            ArcFilterOptions.Add(new ArcFilterOptionVm(0, "全部故事线"));
            EditArcOptions.Clear();
            foreach (var arc in _arcsCache.OrderBy(a => a.Id))
            {
                ArcFilterOptions.Add(new ArcFilterOptionVm(arc.Id, arc.Name));
                EditArcOptions.Add(new ArcFilterOptionVm(arc.Id, arc.Name));
            }
            SelectedArcFilter = ArcFilterOptions.FirstOrDefault(o => o.Id == keepId) ?? ArcFilterOptions[0];
            if (EditArcOptions.All(o => o.Id != EditCardArcId))
            {
                EditCardArcId = EditArcOptions.FirstOrDefault()?.Id ?? 0;
            }
        }
        finally
        {
            _suppressFilterReload = false;
        }
    }

    /// <summary>重建章节下拉（卷章树全部章，标题带卷前缀的平铺序）。</summary>
    private void RebuildChapterOptions()
    {
        ChapterOptions.Clear();
        ChapterPickOptions.Clear();
        foreach (var (id, title) in _chapterTitles)
        {
            ChapterOptions.Add(new LinkedChipVm(id, title));
            ChapterPickOptions.Add(new LinkedChipVm(id, title));
        }
    }

    /// <summary>重建事件下拉（全量时间线事件按 id 升序）。</summary>
    private void RebuildEventOptions()
    {
        EventPickOptions.Clear();
        foreach (var (id, title) in _eventTitles.OrderBy(kv => kv.Key))
        {
            EventPickOptions.Add(new LinkedChipVm(id, title));
        }
    }

    // ==================== 看板装载 ====================

    /// <summary>装载看板：按筛选拉卡 → 按列/泳道分组重建（全部读真实数据库，Modules/07 §6.2 数据红线）。</summary>
    private async Task LoadBoardAsync()
    {
        try
        {
            // 故事线筛选下推（0 = 全书）
            var cards = await _plots.GetCardsAsync(
                SelectedArcFilter is { Id: > 0 } ? SelectedArcFilter.Id : null,
                CancellationToken.None);

            FillColumn(IdeaColumn, cards, PlotCardStatus.Idea);
            FillColumn(DraftedColumn, cards, PlotCardStatus.Drafted);
            FillColumn(FinalColumn, cards, PlotCardStatus.Final);
            FillColumn(DiscardedColumn, cards, PlotCardStatus.Discarded);

            var total = cards.Count;
            var finalCount = cards.Count(c => c.Status == PlotCardStatus.Final);
            BoardSummaryText = total == 0
                ? "暂无剧情卡"
                : $"卡片 {total} 张 · 已定稿率 {(total == 0 ? 0 : finalCount * 100 / total)}%";
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>把某状态卡片填入对应列（列内按故事线泳道分组，组内按 sort_order）。</summary>
    private void FillColumn(PlotColumnVm column, IReadOnlyList<PlotCardDto> allCards, PlotCardStatus status)
    {
        column.Lanes.Clear();
        var columnCards = allCards.Where(c => c.Status == status).ToList();
        // 泳道顺序按故事线 id 稳定排序；色块取故事线缓存，缺失时中性灰
        foreach (var group in columnCards.GroupBy(c => c.ArcId).OrderBy(g => g.Key))
        {
            var arc = _arcsCache.FirstOrDefault(a => a.Id == group.Key);
            var lane = new PlotLaneGroupVm(group.Key, arc?.Name ?? $"故事线 #{group.Key}", arc?.Color ?? "#8A8A8A");
            foreach (var dto in group.OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
            {
                lane.Cards.Add(MakeCardVm(dto));
            }
            column.Lanes.Add(lane);
        }
        OnPropertyChanged(nameof(column.CardCount));
    }

    /// <summary>构造卡片行 VM（Chip 标题经 id→名称映射解析）。</summary>
    private PlotCardItemVm MakeCardVm(PlotCardDto dto)
        => new(
            dto,
            _arcsCache.FirstOrDefault(a => a.Id == dto.ArcId)?.Color ?? "#8A8A8A",
            dto.ChapterIds.Select(id => new LinkedChipVm(id, _chapterTitles.GetValueOrDefault(id, $"章节 #{id}"))).ToList(),
            dto.EventIds.Select(id => new LinkedChipVm(id, _eventTitles.GetValueOrDefault(id, $"事件 #{id}"))).ToList());

    // ==================== 故事线管理 ====================

    /// <summary>＋新故事线：类型预设模板选择（kind 仅预填不落库，AD-035）→ 命名 → CreateArcAsync。</summary>
    [RelayCommand]
    private async Task NewArcAsync()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再新建故事线。", ToastLevel.Warning);
            return;
        }
        // 类型选择（预设模板：主线/支线/人物成长线/感情线/势力冲突线/自定义）
        var kindIndex = _dialogs.ShowChoice("新建故事线", "选择故事线类型（仅作预设模板，可随后改名改色）：", danger: false,
            "主线", "支线", "人物成长线", "感情线", "势力冲突线", "自定义");
        if (kindIndex < 0)
        {
            return;
        }
        var nameResult = _dialogs.ShowPrompt("新建故事线", "故事线名称");
        if (!nameResult.Confirmed || string.IsNullOrWhiteSpace(nameResult.Value))
        {
            return;
        }
        try
        {
            var kind = kindIndex switch
            {
                0 => StoryArcKind.Main,
                1 => StoryArcKind.Sub,
                2 => StoryArcKind.Growth,
                3 => StoryArcKind.Romance,
                4 => StoryArcKind.Conflict,
                _ => StoryArcKind.Custom,
            };
            await _plots.CreateArcAsync(nameResult.Value.Trim(), null, kind, CancellationToken.None); // 色块 null = 服务按 kind 推荐预设色
            _log.Info("PlotBoard", $"新建故事线：{nameResult.Value}（{kind}）");
            _shell?.ShowToast("故事线已创建。", ToastLevel.Info);
            await LoadAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    // ==================== 卡片 CRUD ====================

    /// <summary>＋新卡：编辑面板切换新建模式（默认 Idea 态由服务端保证）。</summary>
    [RelayCommand]
    private void NewCard()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再新建剧情卡。", ToastLevel.Warning);
            return;
        }
        if (EditArcOptions.Count == 0)
        {
            _shell?.ShowToast("请先创建故事线，再添加剧情卡。", ToastLevel.Warning);
            return;
        }
        _editingCardId = 0;
        CardEditorTitle = "新建剧情卡";
        EditCardTitle = "";
        EditCardContent = "";
        EditCardArcId = SelectedArcFilter is { Id: > 0 } ? SelectedArcFilter.Id : EditArcOptions[0].Id;
        EditCardChapterId = 0;
        EditCardEventId = 0;
        EditCardChapterChips.Clear();
        EditCardEventChips.Clear();
        IsCardEditorOpen = true;
        OnPropertyChanged(nameof(IsEditingCardExisting));
    }

    /// <summary>点击卡片 → 打开行内编辑面板（标题/内容/关联编辑）。</summary>
    [RelayCommand]
    private void SelectCard(object? parameter)
    {
        if (parameter is not PlotCardItemVm card)
        {
            return;
        }
        _editingCardId = card.Id;
        CardEditorTitle = "编辑剧情卡";
        EditCardTitle = card.Dto.Title;
        EditCardContent = card.Dto.Content;
        EditCardArcId = card.Dto.ArcId;
        EditCardChapterId = 0;
        EditCardEventId = 0;
        EditCardChapterChips.Clear();
        foreach (var chip in card.ChapterChips)
        {
            EditCardChapterChips.Add(chip);
        }
        EditCardEventChips.Clear();
        foreach (var chip in card.EventChips)
        {
            EditCardEventChips.Add(chip);
        }
        IsCardEditorOpen = true;
        OnPropertyChanged(nameof(IsEditingCardExisting));
    }

    /// <summary>保存卡片（新建 Create / 已有 Update；状态不经此方法变更——只走 MoveCard）。</summary>
    [RelayCommand]
    private async Task SaveCardAsync()
    {
        if (!HasProject)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(EditCardTitle))
        {
            _shell?.ShowToast("请填写卡片标题。", ToastLevel.Warning);
            return;
        }
        if (EditCardArcId <= 0)
        {
            _shell?.ShowToast("请选择所属故事线。", ToastLevel.Warning);
            return;
        }
        var edit = new PlotCardEditDto(
            ArcId: EditCardArcId,
            Title: EditCardTitle.Trim(),
            Content: EditCardContent,
            SortOrder: null); // 列内顺序不在此变更（拖拽/流转走 MoveCardAsync）
        try
        {
            if (_editingCardId > 0)
            {
                await _plots.UpdateCardAsync(_editingCardId, edit, CancellationToken.None);
                _log.Info("PlotBoard", $"更新剧情卡 #{_editingCardId}：{edit.Title}");
            }
            else
            {
                var created = await _plots.CreateCardAsync(edit, CancellationToken.None);
                _log.Info("PlotBoard", $"新建剧情卡 #{created.Id}：{edit.Title}");
            }
            _shell?.ShowToast("剧情卡已保存。", ToastLevel.Info);
            IsCardEditorOpen = false;
            await LoadBoardAsync();
        }
        catch (MojingException ex)
        {
            _log.Error("PlotBoard", "保存剧情卡失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>关闭卡片编辑面板。</summary>
    [RelayCommand]
    private void CloseCardEditor() => IsCardEditorOpen = false;

    // ==================== 卡片状态流转（拖拽 + 右键等价） ====================

    /// <summary>
    /// 拖拽/右键流转入口：MoveCardAsync 单事务落库（拖入 Final 校验至少 1 章，P-03）；
    /// 失败时整体重载看板 → 卡片回弹原位 + Toast 错误话术（Modules/07 §6.2）。
    /// </summary>
    public async Task MoveCardToStatusAsync(long cardId, PlotCardStatus newStatus)
    {
        try
        {
            // 拖入弃置先确认（危险级语义等价，Modules/07 §6.2 弃置需确认）
            if (newStatus == PlotCardStatus.Discarded
                && !_dialogs.Confirm("弃置剧情卡", "确认将该剧情卡移入「弃置」列？弃置的卡可随时移回其他列。", "弃置", danger: true))
            {
                return;
            }
            // newSortOrder 传 0 = 追加到目标列末尾（服务端语义：调用方不指定时排末尾）
            await _plots.MoveCardAsync(cardId, newStatus, 0, CancellationToken.None);
            _log.Info("PlotBoard", $"剧情卡 #{cardId} 流转 → {newStatus}");
            await LoadBoardAsync(); // 落库成功后重建看板（真实数据呈现）
        }
        catch (MojingException ex)
        {
            _log.Error("PlotBoard", $"剧情卡 #{cardId} 流转失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            await LoadBoardAsync(); // 失败回弹原位（以库中真实状态为准重绘）
        }
    }

    /// <summary>右键菜单"移到…"等价操作（点击 = 拖拽等价，AD-045 可达性兜底）：目标状态经 x:Static 传入。</summary>
    [RelayCommand]
    private Task MoveSelectedTo(PlotCardStatus status)
    {
        var card = ContextCard;
        ContextCard = null;
        return card is null ? Task.CompletedTask : MoveCardToStatusAsync(card.Id, status);
    }

    // ==================== 卡片关联（章节/事件） ====================

    /// <summary>添加章节关联（CardLink；重复挂载幂等跳过）。</summary>
    [RelayCommand]
    private async Task LinkChapterToCardAsync()
    {
        if (_editingCardId <= 0 || EditCardChapterId <= 0)
        {
            _shell?.ShowToast("请先保存卡片，并从下拉选择章节。", ToastLevel.Info);
            return;
        }
        try
        {
            await _plots.LinkChapterAsync(_editingCardId, EditCardChapterId, CancellationToken.None);
            _log.Info("PlotBoard", $"剧情卡 #{_editingCardId} 挂载章节 #{EditCardChapterId}");
            EditCardChapterChips.Add(new LinkedChipVm(EditCardChapterId, _chapterTitles.GetValueOrDefault(EditCardChapterId, $"章节 #{EditCardChapterId}")));
            await LoadBoardAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>解除章节关联（未挂载幂等跳过）。</summary>
    [RelayCommand]
    private async Task UnlinkChapterFromCardAsync(object? parameter)
    {
        if (parameter is not LinkedChipVm chip || _editingCardId <= 0)
        {
            return;
        }
        try
        {
            await _plots.UnlinkChapterAsync(_editingCardId, chip.Id, CancellationToken.None);
            _log.Info("PlotBoard", $"剧情卡 #{_editingCardId} 解除章节 #{chip.Id}");
            EditCardChapterChips.Remove(chip);
            await LoadBoardAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>添加事件关联（PlotCardEventLink，AD-061；重复关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task LinkEventToCardAsync()
    {
        if (_editingCardId <= 0 || EditCardEventId <= 0)
        {
            _shell?.ShowToast("请先保存卡片，并从下拉选择时间线事件。", ToastLevel.Info);
            return;
        }
        try
        {
            await _plots.LinkEventAsync(_editingCardId, EditCardEventId, CancellationToken.None);
            _log.Info("PlotBoard", $"剧情卡 #{_editingCardId} 关联事件 #{EditCardEventId}");
            EditCardEventChips.Add(new LinkedChipVm(EditCardEventId, _eventTitles.GetValueOrDefault(EditCardEventId, $"事件 #{EditCardEventId}")));
            await LoadBoardAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>解除事件关联（未关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task UnlinkEventFromCardAsync(object? parameter)
    {
        if (parameter is not LinkedChipVm chip || _editingCardId <= 0)
        {
            return;
        }
        try
        {
            await _plots.UnlinkEventAsync(_editingCardId, chip.Id, CancellationToken.None);
            _log.Info("PlotBoard", $"剧情卡 #{_editingCardId} 解除事件 #{chip.Id}");
            EditCardEventChips.Remove(chip);
            await LoadBoardAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>章节 Chip 点击 → 跳正文（JumpToChapter；卡↔章双向打开的正向，Modules/07 §6.2）。</summary>
    [RelayCommand]
    private async Task JumpToChapterAsync(object? parameter)
    {
        var chapterId = parameter switch
        {
            LinkedChipVm chip => chip.Id,
            PlotCardItemVm card => card.Dto.ChapterIds.FirstOrDefault(),
            long id => id,
            int id => id,
            _ => 0L,
        };
        if (chapterId <= 0)
        {
            _shell?.ShowToast("该卡片尚未关联章节。", ToastLevel.Info);
            return;
        }
        var shell = _shell;
        if (shell is null)
        {
            return;
        }
        await shell.JumpToChapterAsync(chapterId);
    }

    // ==================== 伏笔页签 ====================

    /// <summary>伏笔筛选变化 → 重载列表。</summary>
    partial void OnSelectedForeshadowFilterChanged(ForeshadowFilterOptionVm? value)
    {
        if (!_suppressFilterReload && HasProject)
        {
            _ = LoadForeshadowsAsync();
        }
    }

    /// <summary>装载伏笔列表 + 未回收盘点（P-05：被动检查不弹窗，Modules/07 §5.3）。</summary>
    private async Task LoadForeshadowsAsync()
    {
        try
        {
            var rows = await _foreshadows.GetListAsync(SelectedForeshadowFilter?.Status, CancellationToken.None);
            ForeshadowRows.Clear();
            foreach (var row in rows)
            {
                ForeshadowRows.Add(new ForeshadowRowVm(row));
            }

            // 未回收盘点：Planted/PendingPayoff 且叙事已推进 ≥10 章（阈值默认 10，P-05）
            var reminders = await _foreshadows.GetUnpaidRemindersAsync(10, CancellationToken.None);
            UnpaidReminders.Clear();
            foreach (var row in reminders)
            {
                UnpaidReminders.Add(new ForeshadowRowVm(row));
            }
            ReminderText = reminders.Count == 0 ? "" : $"伏笔盘点：{reminders.Count} 条已埋设伏笔待回收 — 点击定位";
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>点击伏笔行 → 打开编辑面板（按当前态给出合法流转按钮）。</summary>
    [RelayCommand]
    private void SelectForeshadow(object? parameter)
    {
        if (parameter is not ForeshadowRowVm row)
        {
            return;
        }
        _editingForeshadowId = row.Id;
        ForeshadowEditorTitle = "编辑伏笔";
        EditForeshadowTitle = row.Dto.Title;
        EditForeshadowDescription = row.Dto.Description;
        EditPlantChapterId = row.Dto.PlantChapterId ?? 0;
        EditExpectedPayoffChapterId = row.Dto.ExpectedPayoffChapterId ?? 0;
        PayoffChapterPickId = row.Dto.PayoffChapterId ?? 0;
        EditForeshadowNote = row.Dto.Note;
        SelectedForeshadowStatus = row.Status;
        IsForeshadowEditorOpen = true;
        OnPropertyChanged(nameof(IsForeshadowSelected));
        _ = ReloadForeshadowEntriesAsync();
    }

    /// <summary>盘点横条点击提醒项 → 选中该伏笔打开编辑。</summary>
    [RelayCommand]
    private void SelectReminder(object? parameter)
        => SelectForeshadow(parameter);

    /// <summary>＋新建伏笔（起步 Planned；埋设章必填，服务层校验章节存在）。</summary>
    [RelayCommand]
    private void NewForeshadow()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再登记伏笔。", ToastLevel.Warning);
            return;
        }
        _editingForeshadowId = 0;
        ForeshadowEditorTitle = "新建伏笔";
        EditForeshadowTitle = "";
        EditForeshadowDescription = "";
        EditPlantChapterId = 0;
        EditExpectedPayoffChapterId = 0;
        PayoffChapterPickId = 0;
        EditForeshadowNote = "";
        SelectedForeshadowStatus = ForeshadowStatus.Planned;
        EditForeshadowEntryChips.Clear();
        IsForeshadowEditorOpen = true;
        OnPropertyChanged(nameof(IsForeshadowSelected));
    }

    /// <summary>保存伏笔基本信息（新建 Create；已有仅更名/内容/预计回收章——状态走流转按钮）。</summary>
    [RelayCommand]
    private async Task SaveForeshadowAsync()
    {
        if (!HasProject)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(EditForeshadowTitle))
        {
            _shell?.ShowToast("请填写伏笔名称。", ToastLevel.Warning);
            return;
        }
        if (_editingForeshadowId <= 0 && EditPlantChapterId <= 0)
        {
            _shell?.ShowToast("新建伏笔必须登记埋设章节（服务层强制，Modules/07 §5.1）。", ToastLevel.Warning);
            return;
        }
        try
        {
            if (_editingForeshadowId > 0)
            {
                // 已有伏笔：服务契约无 Update 方法，基本信息以 Create 之外的合法途径维护——
                // 现行 IForeshadowService 仅支持 Create + 流转 + 关联，故此处仅新建可用保存；
                // 已有伏笔请使用流转按钮与关联操作（开放问题：接口缺 Update，见最终汇报）。
                _shell?.ShowToast("当前服务契约不含伏笔信息更新；请使用状态流转按钮维护该伏笔。", ToastLevel.Info);
            }
            else
            {
                var created = await _foreshadows.CreateAsync(new ForeshadowEditDto(
                    Title: EditForeshadowTitle.Trim(),
                    Description: EditForeshadowDescription,
                    PlantChapterId: EditPlantChapterId > 0 ? EditPlantChapterId : null,
                    ExpectedPayoffChapterId: EditExpectedPayoffChapterId > 0 ? EditExpectedPayoffChapterId : null,
                    Note: string.IsNullOrWhiteSpace(EditForeshadowNote) ? null : EditForeshadowNote), CancellationToken.None);
                _log.Info("PlotBoard", $"新建伏笔 #{created.Id}：{created.Title}");
                _editingForeshadowId = created.Id;
                SelectedForeshadowStatus = created.Status;
                OnPropertyChanged(nameof(IsForeshadowSelected));
            }
            _shell?.ShowToast("伏笔已保存。", ToastLevel.Info);
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _log.Error("PlotBoard", "保存伏笔失败", ex);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>关闭伏笔编辑面板。</summary>
    [RelayCommand]
    private void CloseForeshadowEditor() => IsForeshadowEditorOpen = false;

    // ---- 伏笔状态流转（按当前态给出合法动作，AD-046 状态机；跳级由服务层拒绝） ----

    /// <summary>标记已埋设（Planned→Planted 正向；PendingPayoff/Abandoned 回退/救回，note 留审计）。</summary>
    [RelayCommand]
    private async Task MarkPlantedAsync()
    {
        if (_editingForeshadowId <= 0)
        {
            return;
        }
        try
        {
            await _foreshadows.MarkPlantedAsync(_editingForeshadowId, AuditNoteOrEmpty(), CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} → Planted");
            SelectedForeshadowStatus = ForeshadowStatus.Planted;
            _shell?.ShowToast("伏笔已标记为「已埋设」。", ToastLevel.Info);
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>标记待回收（Planted→PendingPayoff 正向；PaidOff 回退/Abandoned 救回留审计）。</summary>
    [RelayCommand]
    private async Task MarkPendingPayoffAsync()
    {
        if (_editingForeshadowId <= 0)
        {
            return;
        }
        try
        {
            await _foreshadows.MarkPendingPayoffAsync(_editingForeshadowId, AuditNoteOrEmpty(), CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} → PendingPayoff");
            SelectedForeshadowStatus = ForeshadowStatus.PendingPayoff;
            _shell?.ShowToast("伏笔已标记为「待回收」。", ToastLevel.Info);
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>标记已回收（PaidOff；回收章必选同事务落库；Planned 直接标记 = 跳级被服务拒绝）。</summary>
    [RelayCommand]
    private async Task MarkPaidAsync()
    {
        if (_editingForeshadowId <= 0)
        {
            return;
        }
        if (PayoffChapterPickId <= 0)
        {
            _shell?.ShowToast("标记「已回收」必须选择实际回收章节。", ToastLevel.Warning);
            return;
        }
        try
        {
            await _foreshadows.MarkPaidAsync(_editingForeshadowId, PayoffChapterPickId, CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} → PaidOff（回收章 #{PayoffChapterPickId}）");
            SelectedForeshadowStatus = ForeshadowStatus.PaidOff;
            _shell?.ShowToast("伏笔已标记为「已回收」。", ToastLevel.Info);
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>废弃伏笔（note 必填说明原因，空串拒绝；时间戳审计由服务追加）。</summary>
    [RelayCommand]
    private async Task MarkDroppedAsync()
    {
        if (_editingForeshadowId <= 0)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(EditForeshadowNote))
        {
            _shell?.ShowToast("废弃伏笔必须填写原因说明（备注栏）。", ToastLevel.Warning);
            return;
        }
        try
        {
            await _foreshadows.MarkDroppedAsync(_editingForeshadowId, EditForeshadowNote.Trim(), CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} → Abandoned");
            SelectedForeshadowStatus = ForeshadowStatus.Abandoned;
            _shell?.ShowToast("伏笔已废弃（原因已写入备注审计）。", ToastLevel.Info);
            await LoadForeshadowsAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>审计备注归一：空白给 null（正向流转允许空；回退由服务自动补时间戳行）。</summary>
    private string? AuditNoteOrEmpty()
        => string.IsNullOrWhiteSpace(EditForeshadowNote) ? null : EditForeshadowNote.Trim();

    /// <summary>伏笔章节跳转（埋设/回收/预计章点击 → 跳正文）。</summary>
    [RelayCommand]
    private async Task JumpForeshadowChapterAsync(object? parameter)
    {
        var chapterId = parameter switch
        {
            ForeshadowRowVm row => row.PlantChapterId ?? 0,
            LinkedChipVm chip => chip.Id,
            long id => id,
            int id => id,
            _ => 0L,
        };
        if (chapterId <= 0)
        {
            _shell?.ShowToast("该伏笔尚未登记章节。", ToastLevel.Info);
            return;
        }
        var shell = _shell;
        if (shell is null)
        {
            return;
        }
        await shell.JumpToChapterAsync(chapterId);
    }

    // ---- 伏笔↔词条关联 ----

    /// <summary>词条搜索 → 候选下拉。</summary>
    [RelayCommand]
    private async Task SearchForeshadowEntriesAsync()
    {
        if (_editingForeshadowId <= 0)
        {
            _shell?.ShowToast("请先保存伏笔，再关联词条。", ToastLevel.Info);
            return;
        }
        try
        {
            var found = await _entries.SearchAsync(EntrySearchText?.Trim() ?? "", null, CancellationToken.None);
            EntryPickOptions.Clear();
            foreach (var entry in found.Take(30))
            {
                EntryPickOptions.Add(new LinkedChipVm(entry.Id, entry.Name));
            }
            IsEntryPickerOpen = EntryPickOptions.Count > 0;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>关闭词条候选下拉。</summary>
    [RelayCommand]
    private void CloseEntryPicker() => IsEntryPickerOpen = false;

    /// <summary>伏笔关联词条（ForeshadowEntryLink，AD-061；重复关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task LinkForeshadowEntryAsync(object? parameter)
    {
        if (parameter is not LinkedChipVm candidate || _editingForeshadowId <= 0)
        {
            return;
        }
        try
        {
            await _foreshadows.LinkEntryAsync(_editingForeshadowId, candidate.Id, CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} 关联词条 #{candidate.Id}");
            IsEntryPickerOpen = false;
            await ReloadForeshadowEntriesAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>解除伏笔词条关联（未关联幂等跳过）。</summary>
    [RelayCommand]
    private async Task UnlinkForeshadowEntryAsync(object? parameter)
    {
        if (parameter is not LinkedChipVm chip || _editingForeshadowId <= 0)
        {
            return;
        }
        try
        {
            await _foreshadows.UnlinkEntryAsync(_editingForeshadowId, chip.Id, CancellationToken.None);
            _log.Info("PlotBoard", $"伏笔 #{_editingForeshadowId} 解除词条 #{chip.Id}");
            await ReloadForeshadowEntriesAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>重载伏笔编辑器的关联词条 Chip（名称经词条映射解析，超出映射范围给 #id 兜底）。</summary>
    private async Task ReloadForeshadowEntriesAsync()
    {
        EditForeshadowEntryChips.Clear();
        if (_editingForeshadowId <= 0)
        {
            return;
        }
        try
        {
            var rows = await _foreshadows.GetListAsync(null, CancellationToken.None);
            var current = rows.FirstOrDefault(r => r.Id == _editingForeshadowId);
            if (current is null)
            {
                return;
            }
            foreach (var entryId in current.EntryIds)
            {
                EditForeshadowEntryChips.Add(new LinkedChipVm(entryId, _entryNames.GetValueOrDefault(entryId, $"词条 #{entryId}")));
            }
            EditPlantChapterId = current.PlantChapterId ?? 0;
            EditExpectedPayoffChapterId = current.ExpectedPayoffChapterId ?? 0;
            PayoffChapterPickId = current.PayoffChapterId ?? 0;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    // ==================== 页签/刷新/回工作台 ====================

    /// <summary>切换到卡片看板页签。</summary>
    [RelayCommand]
    private void ShowBoardTab() => SelectedTabIndex = 0;

    /// <summary>切换到伏笔管理页签（打开时刷新盘点，Modules/07 §5.3）。</summary>
    [RelayCommand]
    private Task ShowForeshadowTabAsync()
    {
        SelectedTabIndex = 1;
        return HasProject ? LoadForeshadowsAsync() : Task.CompletedTask;
    }

    /// <summary>手动刷新整页。</summary>
    [RelayCommand]
    private Task RefreshAsync() => HasProject ? LoadAsync() : Task.CompletedTask;

    /// <summary>回工作台引导按钮（未打开项目态）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();

    // ==================== 消息接收 ====================

    /// <summary>剧情卡状态流转广播（本页/其他页面流转均触发）：重建看板保持真实库态。</summary>
    public void Receive(CardStatusChangedMessage message)
        => RunOnUi(() => { if (HasProject) { _ = LoadBoardAsync(); } });

    /// <summary>伏笔变更广播：重建伏笔列表与盘点。</summary>
    public void Receive(ForeshadowChangedMessage message)
        => RunOnUi(() => { if (HasProject) { _ = LoadForeshadowsAsync(); } });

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

/// <summary>故事线筛选项 VM（null 语义由 Id=0 表达"全部"）。</summary>
public sealed record ArcFilterOptionVm(long Id, string Name);
