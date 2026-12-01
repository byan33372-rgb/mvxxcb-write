using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Modules.Materials;
using Mojing.App.Modules.Worldview;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.WritingDesk;

/// <summary>保存三态（Modules/01 §7，E-05）：脏 / 保存中 / 已保存。</summary>
public enum SavePhase
{
    /// <summary>有未保存修改。</summary>
    Dirty,

    /// <summary>正在写库。</summary>
    Saving,

    /// <summary>已保存（含最后保存时间）。</summary>
    Saved,
}

/// <summary>
/// 左树节点行 VM：包装 ChapterNodeDto 并派生展示字段；承载"未分卷"虚拟分组。
/// ContextMenu 位于 XAML 模板内但不在可视树，主 VM 命令须经节点转发（本类 Relay 命令委托回 owner）。
/// </summary>
public sealed partial class ChapterTreeNodeViewModel : ObservableObject
{
    private readonly WritingDeskViewModel _owner; // 所属写作台 VM（菜单命令转发目标）

    /// <param name="owner">写作台主 VM。</param>
    /// <param name="dto">数据层树节点（卷/章）。</param>
    /// <param name="isPseudoGroup">是否为"未分卷"虚拟分组（无数据行）。</param>
    public ChapterTreeNodeViewModel(WritingDeskViewModel owner, ChapterNodeDto dto, bool isPseudoGroup = false)
    {
        _owner = owner;
        _dto = dto;
        IsPseudoGroup = isPseudoGroup;
        _title = isPseudoGroup ? "未分卷" : dto.Title;
        _wordCount = dto.WordCount;
    }

    private ChapterNodeDto _dto; // 原始数据（更新时间等展示字段来源）

    /// <summary>节点主键（虚拟分组恒 0）。</summary>
    public int Id => IsPseudoGroup ? 0 : _dto.Id;

    /// <summary>节点种类。</summary>
    public ChapterNodeKind Kind => _dto.Kind;

    /// <summary>父卷 id（章；null=未分卷）。</summary>
    public int? ParentVolumeId => _dto.ParentVolumeId;

    /// <summary>原始排序值（上移/下移交换时使用）。</summary>
    public int SortOrder => _dto.SortOrder;

    /// <summary>章节状态（章才有值）。</summary>
    public ChapterStatus? Status => _dto.Status;

    /// <summary>最近更新时间（UTC）。</summary>
    public DateTime UpdatedAtUtc => _dto.UpdatedAtUtc;

    /// <summary>是否为"未分卷"虚拟分组（不可重命名/删除/移动）。</summary>
    public bool IsPseudoGroup { get; }

    /// <summary>是否卷节点（含虚拟分组）。</summary>
    public bool IsVolume => Kind == ChapterNodeKind.Volume || IsPseudoGroup;

    /// <summary>是否章节点。</summary>
    public bool IsChapter => Kind == ChapterNodeKind.Chapter;

    /// <summary>父节点引用（上移/下移定位同级兄弟用；根卷为 null）。</summary>
    public ChapterTreeNodeViewModel? ParentNode { get; set; }

    /// <summary>显示标题。</summary>
    [ObservableProperty]
    private string _title;

    /// <summary>字数缓存（保存/载入后由主 VM 局部刷新，避免整树重载）。</summary>
    [ObservableProperty]
    private int _wordCount;

    /// <summary>展开态（搜索命中自动展开）。</summary>
    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>选中态（TreeViewItem IsSelected 双向绑定；切章保护失败时由主 VM 回拨）。</summary>
    [ObservableProperty]
    private bool _isSelected;

    // ---- 拖放指示（UX/02 §10 border-drag：虚线插入位；三个互斥态由主 VM 在 DragOver 时维护） ----

    /// <summary>拖放指示：目标行上方显示虚线插入位（插入到该节点之前）。</summary>
    [ObservableProperty]
    private bool _isDropAbove;

    /// <summary>拖放指示：目标行下方显示虚线插入位（插入到该节点之后）。</summary>
    [ObservableProperty]
    private bool _isDropBelow;

    /// <summary>拖放指示：目标行整行高亮（拖入目标卷 = 追加到卷内末尾）。</summary>
    [ObservableProperty]
    private bool _isDropInto;

    /// <summary>清空本节点的全部拖放指示（DragLeave/换目标时调用）。</summary>
    public void ClearDropIndicator()
    {
        IsDropAbove = false;
        IsDropBelow = false;
        IsDropInto = false;
    }

    /// <summary>子节点全集（过滤不改动本集合；可见子集在 VisibleChildren）。</summary>
    public ObservableCollection<ChapterTreeNodeViewModel> Children { get; } = new();

    /// <summary>可见子节点（搜索过滤后；HierarchicalDataTemplate 绑定此集合）。</summary>
    public ObservableCollection<ChapterTreeNodeViewModel> VisibleChildren { get; } = new();

    /// <summary>字数展示文本（卷不显示）。</summary>
    public string WordCountText => IsChapter ? $"{WordCount:N0} 字" : string.Empty;

    /// <summary>状态文本（状态必配文字，UX/02 §15）。</summary>
    public string StatusText => IsChapter ? WritingDeskViewModel.MapStatusText(Status) : string.Empty;

    /// <summary>悬停 tooltip：完整修改时间（Modules/01 §3.1）。</summary>
    public string UpdatedTooltip => IsChapter ? $"最近修改 {_dto.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}" : string.Empty;

    /// <summary>卷行的章数徽标（虚拟分组同样显示章数）。</summary>
    public string ChapterCountBadge => IsVolume && Children.Count > 0 ? $"{Children.Count}" : string.Empty;

    /// <summary>是否可重命名/删除/移动（虚拟分组不可）。</summary>
    public bool CanManage => !IsPseudoGroup;

    /// <summary>数据刷新：数据层操作成功后回填最新 DTO。</summary>
    public void UpdateFrom(ChapterNodeDto dto)
    {
        _dto = dto;
        Title = dto.Title;
        WordCount = dto.WordCount;
        OnPropertyChanged(nameof(SortOrder));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(UpdatedTooltip));
    }

    /// <summary>被选中 → 转发主 VM 触发切章（卷行仅记录定位用途）。</summary>
    partial void OnIsSelectedChanged(bool value)
    {
        if (value)
        {
            _owner.HandleNodeSelected(this);
        }
    }

    // ---- 右键菜单命令（委托回主 VM，避免 ContextMenu 脱离可视树导致的绑定失效）----

    /// <summary>重命名（卷/章）。</summary>
    [RelayCommand]
    private void Rename() => _ = _owner.RenameNode(this); // 异步编排由主 VM 自管，此处即发即忘

    /// <summary>删除（章→回收站；卷→物理删除）。</summary>
    [RelayCommand]
    private void Delete() => _ = _owner.DeleteNode(this);

    /// <summary>在本卷内新建章（未分卷分组→未分卷区）。</summary>
    [RelayCommand]
    private void NewChapterHere() => _ = _owner.NewChapterAsync(this);

    /// <summary>上移（区内换序，UX/04 §3 拖拽的点击等价方式）。</summary>
    [RelayCommand]
    private void MoveUp() => _ = _owner.MoveNode(this, -1);

    /// <summary>下移（区内换序）。</summary>
    [RelayCommand]
    private void MoveDown() => _ = _owner.MoveNode(this, 1);
}

/// <summary>回收站列表行 VM（ListRecycledAsync 输出的展示包装）。</summary>
public sealed class RecycledChapterItemViewModel
{
    /// <param name="dto">回收站章节条目。</param>
    public RecycledChapterItemViewModel(ChapterDto dto)
    {
        Id = dto.Id;
        Title = dto.Title;
        // 删除时间展示本地时间（库内 ISO-8601 UTC 口径，AD-004）
        DeletedAtText = dto.DeletedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "—";
    }

    /// <summary>章节主键。</summary>
    public int Id { get; }

    /// <summary>章节标题。</summary>
    public string Title { get; }

    /// <summary>删除时间文本。</summary>
    public string DeletedAtText { get; }
}

/// <summary>批注列表卡片 VM：包装 AnnotationDto 并派生展示字段（02_Annotation §5.1 侧栏规格）。</summary>
public sealed partial class AnnotationItemViewModel : ObservableObject
{
    private AnnotationDto _dto; // 原始数据（标记已解决等操作按 Id 更新后整体重放）

    /// <param name="dto">批注数据行。</param>
    public AnnotationItemViewModel(AnnotationDto dto) => _dto = dto;

    /// <summary>当前数据行（操作后重建用）。</summary>
    public AnnotationDto Raw => _dto;

    /// <summary>用最新数据行刷新展示字段。</summary>
    public void Apply(AnnotationDto dto)
    {
        _dto = dto;
        OnPropertyChanged(string.Empty); // 展示字段全部为派生属性，整体通知
    }

    /// <summary>批注主键（新建未落库时为 0）。</summary>
    public int Id => _dto.Id;

    /// <summary>锚点起点偏移。</summary>
    public int StartOffset => _dto.StartOffset;

    /// <summary>锚点长度（EndOffset 含终点 → 长度 = 终点 - 起点 + 1）。</summary>
    public int Length => _dto.EndOffset - _dto.StartOffset + 1;

    /// <summary>类型文本。</summary>
    public string KindText => _dto.Kind switch
    {
        AnnotationKind.Highlight => "高亮",
        AnnotationKind.Question => "疑问",
        AnnotationKind.MaterialRef => "素材",
        _ => "批注",
    };

    /// <summary>状态文本（Open=未解决 / Resolved=已解决）。</summary>
    public string StatusText => _dto.Status == AnchorStatus.Resolved ? "已解决" : "未解决";

    /// <summary>是否已解决（卡片样式切换依据）。</summary>
    public bool IsResolved => _dto.Status == AnchorStatus.Resolved;

    /// <summary>是否未解决（Resolved 按钮文案切换依据）。</summary>
    public bool IsOpen => !IsResolved;

    /// <summary>锚点失配降级标记（显示"位置失效"徽标，AD-038）。</summary>
    public bool IsDegraded => _dto.Degraded;

    /// <summary>批注内容摘要（MaterialRef 为 JSON 快照，展示时截断）。</summary>
    public string NoteText
    {
        get
        {
            var text = _dto.NoteText;
            return text.Length <= 120 ? text : text[..120] + "…";
        }
    }

    /// <summary>选区原文展示（引号包裹，次级色呈现）。</summary>
    public string SelectedTextDisplay
    {
        get
        {
            var text = _dto.SelectedText;
            if (text.Length > 40)
            {
                text = text[..40] + "…";
            }
            return string.IsNullOrEmpty(text) ? string.Empty : $"“{text}”";
        }
    }

    /// <summary>位置描述文本。</summary>
    public string PositionText => $"偏移 {_dto.StartOffset}–{_dto.EndOffset}";
}

/// <summary>
/// 写作台 VM（所属 Mojing.App/Modules/WritingDesk，A03 编辑器 + A04 数据）。
/// 职责：卷章树装载与管理、章节装载与自动保存环（AD-008）、切章保护、字数/光标/保存三态呈现、
/// 当前章查找替换（E-11）、批注面板（E-10 真实数据）、素材抽屉（M3 E-12：搜索+插入，Modules/03 §9）、
/// 沉浸模式（E-06）、版本历史入口。
/// 边界：全部数据操作经 IChapterTreeService / IChapterDocumentService / IMaterialService / IMaterialExcerptService；
/// 弹窗经 IDialogService；状态栏/Toast 经壳层 MainWindowViewModel；禁止直连数据库与视图类型。
/// </summary>
public partial class WritingDeskViewModel : ObservableObject,
    IRecipient<ChapterSavedMessage>,
    IRecipient<MaterialInsertRequestedMessage>,
    IRecipient<ExcerptInsertRequestedMessage>
{
    private readonly IChapterTreeService _tree;             // 卷章树服务（Mojing.Data）
    private readonly IChapterDocumentService _documents;    // 章节文档服务（Mojing.Data）
    private readonly IExportService _export;                // 稿件导出服务（Mojing.Data；导出对话框确认后调用）
    private readonly IMaterialService _materials;           // 素材库服务（Mojing.Data；抽屉搜索与插入载荷）
    private readonly IMaterialExcerptService _excerpts;     // 素材摘录服务（Mojing.Data；抽屉摘录组在前）
    private readonly IAnnotationRepairService _repair;      // 批注五级修复服务（Mojing.Data；候选收集/绑定/标记失效）
    private readonly IPreferenceService _preferences;       // 软件设置 KV（Preference 表）
    private readonly IDialogService _dialogs;               // 对话框编排收敛口
    private readonly ILogWriter _log;                       // 应用日志
    private MainWindowViewModel? _shell;                    // 壳层引用（组装根回填）
    private VersionHistoryViewModel? _historyVm;            // 版本历史内嵌覆盖层 VM（ConfigureVersionHistory 回填，批次 6）

    private readonly AutoSaveScheduler _autoSave;           // 保存 5s 无输入防抖（AD-008；可注入假时钟）
    private readonly DispatcherTimer _wordCountTimer;       // 字数 300ms 防抖计时器（UI 线程）
    private readonly DispatcherTimer _drawerSearchTimer;    // 素材抽屉搜索 300ms 防抖计时器（UI 线程，Modules/03 §9）
    private readonly List<ChapterTreeNodeViewModel> _masterRoots = new();     // 树根主副本（卷 + 未分卷组）
    private readonly List<ChapterTreeNodeViewModel> _masterChapters = new();  // 全部章节点平铺（定位用）
    private readonly List<AnnotationDto> _annotationSource = new();           // 当前章批注数据全集（过滤前）
    private readonly List<(int Start, int Length)> _matches = new();          // 查找匹配缓存
    private Regex? _matchRegex;                                               // 当前查找正则（替换共用）
    private int _matchIndex;                                                  // 当前匹配序号（-1=未定位）
    private string _lastSavedBody = string.Empty;                             // 最近落盘正文（差分基线）
    private int _lastWordCount;                                               // 最近一次统计字数
    private bool _isSaving;                                                   // 落盘进行中（禁切换/防重入）
    private bool _suppressBodyLoop;                                           // 程序性赋值正文时抑制"视为编辑"
    private bool _suppressNodeSelection;                                      // 回拨选中态时抑制切章
    private ChapterTreeNodeViewModel? _visualSelectedNode;                    // 当前视觉选中的树节点（回拨用）
    private bool _autosavePrefLoaded;                                         // Preference 防抖间隔只读一次
    private bool _preImmersiveTypewriter;                                     // 进沉浸前的打字机滚动设置
    private double _immersiveRestoreFontSize = 18.0;                          // 进沉浸前的字号（退出恢复；深夜书房规格 = 基准 +1）
    private double _immersiveRestorePageWidth = 780.0;                        // 进沉浸前的页宽（退出恢复；沉浸版心固定 720）
    private bool _leftCollapsed;                                              // 左面板用户折叠态
    private double _leftWidth = 240;                                          // 左栏宽度（230~280 拖拽可调，UI/UX 重构·写作台批次限幅）
    private double _leftResizeAnchorX;                                        // 左栏拖宽手势锚点（视图坐标）
    private double _leftResizeStartWidth;                                     // 左栏拖宽手势起始宽度
    private double _rightWidth = 300;                                         // 右栏宽度（300~340 拖拽可调，UI/UX 重构·写作台批次限幅）
    private double _rightResizeAnchorX;                                       // 右面板拖宽手势锚点（视图坐标）
    private double _rightResizeStartWidth;                                    // 拖宽手势起始宽度
    private bool _suppressPanelWrite;                                         // 启动回填折叠态时抑制写库

    /// <summary>右面板用户折叠态（ui.right_collapsed；沉浸临时隐藏不写记忆，Modules/01 §6）。</summary>
    [ObservableProperty]
    private bool _rightPanelCollapsed;

    /// <param name="tree">卷章树服务。</param>
    /// <param name="documents">章节文档服务。</param>
    /// <param name="export">稿件导出服务。</param>
    /// <param name="materials">素材库服务（素材抽屉搜索/插入载荷）。</param>
    /// <param name="excerpts">素材摘录服务（抽屉摘录组在前，AD-040）。</param>
    /// <param name="repair">批注五级修复服务（候选收集绝不写库；绑定仅在面板人工确认后调用，AD-056）。</param>
    /// <param name="preferences">设置 KV 服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public WritingDeskViewModel(
        IChapterTreeService tree,
        IChapterDocumentService documents,
        IExportService export,
        IMaterialService materials,
        IMaterialExcerptService excerpts,
        IAnnotationRepairService repair,
        IPreferenceService preferences,
        IDialogService dialogs,
        ILogWriter log)
    {
        _tree = tree;
        _documents = documents;
        _export = export;
        _materials = materials;
        _excerpts = excerpts;
        _repair = repair;
        _preferences = preferences;
        _dialogs = dialogs;
        _log = log;

        // 自动保存防抖默认 5 秒（AD-008）；实际间隔在 Activate 时从 Preference editor.autosave_debounce_ms 读取
        _autoSave = new AutoSaveScheduler(TimeSpan.FromSeconds(5));
        _autoSave.DebounceElapsed += OnAutoSaveDebounceElapsed;

        // 字数统计 300ms 防抖（Modules/01 §10：高频输入路径零同步 I/O）
        _wordCountTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _wordCountTimer.Tick += OnWordCountTimerTick;

        // 素材抽屉搜索 300ms 防抖（Modules/03 §9：搜索框 FTS，防抖强制项）
        _drawerSearchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _drawerSearchTimer.Tick += (_, _) =>
        {
            _drawerSearchTimer.Stop();
            _ = SearchDrawerAsync();
        };

        // 逐消息类型注册（WeakReferenceMessenger 多 IRecipient 实现时无法整体推断，显式登记三类订阅：
        // ChapterSavedMessage 保存广播（AD-021）+ 素材/摘录插入请求（Modules/03 §9.1 消息流））
        WeakReferenceMessenger.Default.Register<ChapterSavedMessage>(this);
        WeakReferenceMessenger.Default.Register<MaterialInsertRequestedMessage>(this);
        WeakReferenceMessenger.Default.Register<ExcerptInsertRequestedMessage>(this);
    }

    /// <summary>组装根建立壳层引用（状态栏/Toast/导航依赖）。</summary>
    public void SetShell(MainWindowViewModel shell)
    {
        _shell = shell;
        _shell.PropertyChanged += OnShellPropertyChanged; // 项目打开/关闭 → 刷新页面状态
    }

    /// <summary>回填版本历史 VM（批次 6：持有引用供内嵌覆盖层绑定；恢复前钩子 = 脏章先落盘再恢复）。</summary>
    public void ConfigureVersionHistory(VersionHistoryViewModel history)
    {
        _historyVm = history;
        history.FlushBeforeRestore = FlushForExternalWriteAsync;
        history.BackRequested = () =>
        {
            IsVersionHistoryOpen = false; // 覆盖层"返回写作台"关闭本层
            return true;                  // 已处理：NavigateBack 不再走壳层切页（防重复装载卷章树）
        };
    }

    /// <summary>版本历史内嵌覆盖层是否打开（批次 6：混合宿主下不再经壳层页面切换）。</summary>
    [ObservableProperty]
    private bool _isVersionHistoryOpen;

    /// <summary>版本历史子页 VM（组装根回填；内嵌 ContentControl 的 Content 源）。</summary>
    public VersionHistoryViewModel? HistoryVm => _historyVm;

    /// <summary>
    /// 跨页跳章入口（Agent06 M4，设定库出场记录"跳转"调用）：按章主键在树主副本定位节点并触发标准切章保护链。
    /// 树被过滤时节点视觉选中可能不可见，但切章逻辑经 VM 属性回调仍然生效。
    /// </summary>
    /// <param name="chapterId">目标章节主键。</param>
    public void OpenChapterById(int chapterId)
    {
        if (!HasProject || chapterId <= 0)
        {
            return; // 未打开项目/无效主键：静默返回（调用方已有 Toast 反馈）
        }
        var node = _masterChapters.FirstOrDefault(n => n.IsChapter && n.Id == chapterId);
        if (node is null)
        {
            _shell?.ShowToast("未找到该章节（可能已被移动或删除）。", ToastLevel.Warning);
            return;
        }
        if (node.Id == CurrentChapterId && HasCurrentChapter)
        {
            return; // 已是当前章：无需切章
        }
        node.IsSelected = false;
        node.IsSelected = true; // 复位再选中：确保 IsSelectedChanged 回调触发标准切章链（含脏章保护）
    }

    /// <summary>外部写库（版本恢复）前的冲刷：不弹三选一（恢复确认弹窗已在先），失败即中止外部操作。</summary>
    public Task<bool> FlushForExternalWriteAsync() => FlushIfDirtyAsync(allowDialog: false);

    // ============ 页面状态与树 ============

    /// <summary>是否已打开项目（未打开时整页呈现引导态）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>项目是否存在章节（空态判定）。</summary>
    [ObservableProperty]
    private bool _hasChapters;

    /// <summary>是否已装载当前章（选择态判定）。</summary>
    [ObservableProperty]
    private bool _hasCurrentChapter;

    /// <summary>页面状态派生属性联动。</summary>
    partial void OnHasProjectChanged(bool value) => NotifyPageStateProps();

    partial void OnHasChaptersChanged(bool value) => NotifyPageStateProps();

    partial void OnHasCurrentChapterChanged(bool value)
    {
        NotifyPageStateProps();
        OnPropertyChanged(nameof(IsSelectionBarVisible));
    }

    /// <summary>重发页面状态派生属性通知。</summary>
    private void NotifyPageStateProps()
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowNoSelection));
    }

    /// <summary>章节载入中（骨架占位）。</summary>
    [ObservableProperty]
    private bool _isLoadingChapter;

    /// <summary>左树搜索词（即输即筛；命中章自动展开其卷）。</summary>
    [ObservableProperty]
    private string _treeSearchText = "";

    /// <summary>可见树根集合（过滤结果；过滤不销毁主副本）。</summary>
    [ObservableProperty]
    private ObservableCollection<ChapterTreeNodeViewModel> _treeNodes = new();

    /// <summary>树搜索是否无匹配（空态文案开关）。</summary>
    [ObservableProperty]
    private bool _treeNoMatch;

    /// <summary>左面板宽度（240 默认 / 折叠或沉浸时 0）。</summary>
    [ObservableProperty]
    private GridLength _leftPanelWidth = new(240);

    /// <summary>右面板宽度（280 默认 / 折叠或沉浸时 0）。</summary>
    [ObservableProperty]
    private GridLength _rightPanelWidth = new(280);

    /// <summary>左树选中节点（XAML TreeView.SelectedItemChanged 通知主 VM，本属性仅用于数据参考）。</summary>
    [ObservableProperty]
    private ChapterTreeNodeViewModel? _selectedTreeNode;

    // ============ 当前章与编辑器 ============

    /// <summary>当前章 id（0 = 未选择）。</summary>
    [ObservableProperty]
    private int _currentChapterId;

    /// <summary>当前章标题（标题条显示）。</summary>
    [ObservableProperty]
    private string _currentChapterTitle = "";

    /// <summary>当前章状态文本（草稿/写作中/已完成/锁定）。</summary>
    [ObservableProperty]
    private string _currentChapterStatusText = "—";

    /// <summary>正文全文（与编辑器双向同步；数据层 AD-006 纯文本直存）。</summary>
    [ObservableProperty]
    private string _bodyText = "";

    /// <summary>光标偏移（编辑器双向回读）。</summary>
    [ObservableProperty]
    private int _caretOffset;

    /// <summary>光标行（1 基）。</summary>
    [ObservableProperty]
    private int _caretLine = 1;

    /// <summary>光标列（1 基）。</summary>
    [ObservableProperty]
    private int _caretColumn = 1;

    /// <summary>选区起点偏移。</summary>
    [ObservableProperty]
    private int _selectionStart;

    /// <summary>选区长度。</summary>
    [ObservableProperty]
    private int _selectionLength;

    /// <summary>IME 组合中（组合期间冻结字数快照回读，Modules/01 §10）。</summary>
    [ObservableProperty]
    private bool _isComposing;

    /// <summary>编辑器只读（章节 Locked 时禁改）。</summary>
    [ObservableProperty]
    private bool _isEditorReadOnly;

    /// <summary>打字机滚动（沉浸模式开启）。</summary>
    [ObservableProperty]
    private bool _typewriterScroll;

    /// <summary>沉浸模式（F11；整窗切换"深夜书房"覆盖层 + 打字机滚动，UI/UX 重构·写作台批次）。</summary>
    [ObservableProperty]
    private bool _isImmersive;

    /// <summary>沉浸顶浮条是否显示章节标题（Preference immersive.showTitle，缺省 true；设置页开关待接入）。</summary>
    [ObservableProperty]
    private bool _immersiveShowTitle = true;

    /// <summary>沉浸顶浮条是否显示实时字数（Preference immersive.showWordCount，缺省 true；设置页开关待接入）。</summary>
    [ObservableProperty]
    private bool _immersiveShowWordCount = true;

    /// <summary>跳转目标偏移（编辑器 ScrollTargetOffset 绑定）。</summary>
    [ObservableProperty]
    private int _scrollTargetOffset;

    /// <summary>跳转请求令牌（自增触发编辑器滚动）。</summary>
    [ObservableProperty]
    private int _scrollTargetToken;

    /// <summary>字数展示文本（非空白字符口径，AD-007）。</summary>
    [ObservableProperty]
    private string _wordCountText = "0 字";

    /// <summary>光标信息文本（第 x 行 · 第 y 列）。</summary>
    [ObservableProperty]
    private string _cursorInfoText = "第 1 行 · 第 1 列";

    /// <summary>选中字数文本（0 字时隐藏）。</summary>
    [ObservableProperty]
    private string _selectionInfoText = "";

    /// <summary>保存三态。</summary>
    [ObservableProperty]
    private SavePhase _savePhase = SavePhase.Saved;

    /// <summary>最后保存时间文本。</summary>
    [ObservableProperty]
    private string _lastSavedTimeText = "—";

    /// <summary>保存状态展示文本（三态 + 时间）。</summary>
    public string SaveStateText => SavePhase switch
    {
        SavePhase.Dirty => "● 未保存",
        SavePhase.Saving => "○ 保存中…",
        _ => "已保存 " + LastSavedTimeText,
    };

    /// <summary>选区操作条可见性（有选区且非沉浸时浮现，UX/04 §1）。</summary>
    public bool IsSelectionBarVisible => HasCurrentChapter && !IsImmersive && SelectionLength > 0;

    /// <summary>空态呈现（项目已打开但没有任何章节，AD-044 页面八态之"空"）。</summary>
    public bool ShowEmptyState => HasProject && !HasChapters;

    /// <summary>选择态呈现（有章节但未选中，AD-044 页面八态之"选择"）。</summary>
    public bool ShowNoSelection => HasProject && HasChapters && !HasCurrentChapter;

    // ============ 批注面板 ============

    /// <summary>本章批注卡片（按过滤条件呈现）。</summary>
    [ObservableProperty]
    private ObservableCollection<AnnotationItemViewModel> _annotations = new();

    /// <summary>批注筛选（0 全部 / 1 未解决 / 2 已解决）。</summary>
    [ObservableProperty]
    private int _annotationFilterIndex;

    /// <summary>批注面板标题（含计数）。</summary>
    [ObservableProperty]
    private string _annotationHeaderText = "批注";

    // ============ 查找替换浮层 ============

    /// <summary>查找浮层是否打开（Ctrl+F/Ctrl+H）。</summary>
    [ObservableProperty]
    private bool _isFindOpen;

    /// <summary>是否显示替换输入行（Ctrl+H）。</summary>
    [ObservableProperty]
    private bool _showReplace;

    /// <summary>查找词。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>替换词。</summary>
    [ObservableProperty]
    private string _replaceText = "";

    /// <summary>正则模式。</summary>
    [ObservableProperty]
    private bool _isRegex;

    /// <summary>区分大小写。</summary>
    [ObservableProperty]
    private bool _isCaseSensitive;

    /// <summary>全词匹配。</summary>
    [ObservableProperty]
    private bool _isWholeWord;

    /// <summary>匹配计数/状态文本（"第 n / m 处" / "无匹配" / "正则表达式无效"）。</summary>
    [ObservableProperty]
    private string _matchSummaryText = "";

    // ============ 回收站浮层 ============

    /// <summary>回收站浮层是否打开。</summary>
    [ObservableProperty]
    private bool _isRecycleOpen;

    /// <summary>回收站章节列表。</summary>
    [ObservableProperty]
    private ObservableCollection<RecycledChapterItemViewModel> _recycledItems = new();

    /// <summary>回收站入口按钮文本（含计数）。</summary>
    [ObservableProperty]
    private string _recycleButtonText = "回收站";

    // ============ 派生属性联动 ============

    /// <summary>正文变化 → 标脏 + 防抖计时（载入章的程序性赋值被护栏抑制）。</summary>
    partial void OnBodyTextChanged(string value)
    {
        if (_suppressBodyLoop || !HasCurrentChapter)
        {
            return;
        }
        if (SavePhase != SavePhase.Dirty)
        {
            SavePhase = SavePhase.Dirty; // 进入脏态（三态呈现 E-05）
        }
        _autoSave.NotifyContentChanged(); // 5s 无输入防抖（AD-008）
        _wordCountTimer.Stop();           // 字数 300ms 防抖重启
        _wordCountTimer.Start();
        RebuildMatches();                 // 查找浮层打开时跟随正文刷新匹配
    }

    /// <summary>保存状态/时间变化 → 联动展示文本。</summary>
    partial void OnSavePhaseChanged(SavePhase value) => OnPropertyChanged(nameof(SaveStateText));

    partial void OnLastSavedTimeTextChanged(string value) => OnPropertyChanged(nameof(SaveStateText));

    /// <summary>选区长度变化 → 操作条与选中信息联动。</summary>
    partial void OnSelectionLengthChanged(int value)
    {
        OnPropertyChanged(nameof(IsSelectionBarVisible));
        SelectionInfoText = value > 0 ? $"选中 {value} 字" : "";
    }

    /// <summary>光标行/列变化 → 状态栏文本联动。</summary>
    partial void OnCaretLineChanged(int value) => UpdateCursorInfoText();

    partial void OnCaretColumnChanged(int value) => UpdateCursorInfoText();

    /// <summary>沉浸/选区变化 → 操作条可见性与右面板显隐联动。</summary>
    partial void OnIsImmersiveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSelectionBarVisible));
        OnPropertyChanged(nameof(IsRightPanelOpen));
    }

    /// <summary>批注筛选变化 → 重过滤列表。</summary>
    partial void OnAnnotationFilterIndexChanged(int value) => RefilterAnnotations();

    /// <summary>树搜索词变化 → 重过滤树（即输即筛；小树规模直接同步执行）。</summary>
    partial void OnTreeSearchTextChanged(string value) => ApplyTreeFilter();

    /// <summary>壳层项目上下文变化 → 刷新页面状态（打开/关闭项目实时响应）。</summary>
    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(MainWindowViewModel.CurrentProjectName), StringComparison.Ordinal))
        {
            return;
        }
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        if (opened == HasProject)
        {
            return; // 状态未变（如同页刷新）不重复装载
        }
        if (opened)
        {
            _ = ActivateAsync(); // 新项目打开：装载树
        }
        else
        {
            ClearWorkspace(); // 项目关闭：清空工作区
        }
    }

    /// <summary>光标信息文本重建（第 x 行 · 第 y 列）。</summary>
    private void UpdateCursorInfoText() => CursorInfoText = $"第 {CaretLine} 行 · 第 {CaretColumn} 列";

    // ============ 页面激活与树装载 ============

    /// <summary>每次切入写作台调用（壳层导航触发）：按项目状态装载或清空。</summary>
    public void Activate()
    {
        IsVersionHistoryOpen = false; // 批次 6：重新切入写作台时收起版本历史覆盖层（防残留半屏态）
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        if (opened)
        {
            _ = ActivateAsync();
        }
        else
        {
            HasProject = false;
            ClearWorkspace();
        }
    }

    /// <summary>
    /// 项目切换（v0.6.4 整体性重构：原生顶栏项目下拉）：先卸载当前项目的编辑态/树（防跨库误写），
    /// 再按壳层已更新的 CurrentProjectName 重新装载。
    /// </summary>
    public void SwitchProject()
    {
        IsVersionHistoryOpen = false;
        ClearWorkspace();
        Activate();
    }

    /// <summary>激活装载：读自动保存间隔偏好 + 卷章树 + 回收站计数。</summary>
    private async Task ActivateAsync()
    {
        HasProject = true;
        if (!_autosavePrefLoaded)
        {
            _autosavePrefLoaded = true;
            await ReadAutosavePreferenceAsync(); // editor.autosave_debounce_ms（0 = 仅手动，AD-008 可配置）
        }
        await ApplyEditorAppearancePreferenceAsync(); // editor.fontSize/lineSpacing/pageWidth/fontFamily（软件设置页写入，本 VM 为消费点）
        await ApplyRightPanelPreferenceAsync();       // ui.left_width/ui.right_width/ui.right_collapsed（面板宽度/折叠记忆，Modules/01 §4.2）
        await ReadImmersivePreferenceAsync();         // immersive.showTitle/showWordCount（沉浸浮条呈现开关，缺省 true）
        await LoadTreeAsync();
        _ = RefreshRecycleCountAsync(); // 回收站徽标异步刷新（不阻塞树呈现）
    }

    /// <summary>
    /// 正文字号（px）：软件设置页 editor.fontSize 的真实消费点（NovelTextEditor.EditorFontSize DP 绑定）。
    /// 默认 18 px（UI/UX 重构·写作台批次"正文字号默认 18px"规格，取代 Modules/01 §4.2 的 17px）；
    /// 读取失败静默回退默认，不阻断章节装载。
    /// </summary>
    [ObservableProperty]
    private double _editorFontSizePx = 18.0;

    /// <summary>
    /// 正文行距（倍率）：软件设置页 editor.lineSpacing 的真实消费点（NovelTextEditor.EditorLineSpacing DP 绑定）。
    /// 默认 1.8（Modules/01 §4.1 行距 1.4~2.6 倍，默认 1.8）；控件侧换算为行高 = 字号 × 行距。
    /// 消费机制：每次进入写作台激活（Activate → ActivateAsync）读取 Preference——
    /// 设置页保存后于"下次进入写作台"生效（不跨 VM 广播，避免 Settings ↔ WritingDesk 直接耦合）。
    /// </summary>
    [ObservableProperty]
    private double _editorLineSpacing = 1.8;

    /// <summary>
    /// 正文页宽（px）：软件设置页 editor.pageWidth 的真实消费点（NovelTextEditor.PageWidth DP 绑定，
    /// 控件内部应用于自身 Width，居中由外层容器 HorizontalAlignment=Center 完成——禁止 RenderTransform）。
    /// 默认/上限 780 px（UI/UX 重构·写作台批次"版心居中最大阅读宽 780px"规格，取代 §4.1 的 760/640~1100）。
    /// 消费机制同行距：每次进入写作台激活时读取，保存后下次进入生效。
    /// </summary>
    [ObservableProperty]
    private double _editorPageWidth = 780;

    /// <summary>
    /// 正文字体族：软件设置页 editor.fontFamily 的真实消费点（NovelTextEditor.EditorFontFamily DP 绑定）。
    /// 默认与 DesignTokens 的 FontSerif 严格一致（AD-073 黑白撞色版：全局严格统一微软雅黑。
    /// 历史注记：v0.3 渲染专项曾查明原衬线链前两级本机缺失致正文落 SimSun 点阵、笔画发虚，
    /// 详见 Docs/Quality/Font_Rendering_Audit.md；现按用户裁定切微软雅黑——ClearType 调优字体，
    /// 124% 缩放下实测笔画清晰）。
    /// 消费机制同上：每次进入写作台激活时读取，保存后下次进入生效。
    /// </summary>
    [ObservableProperty]
    private string _editorFontFamilyName = "'Microsoft YaHei','Microsoft YaHei UI','SimHei'"; // AD-073：严格统一微软雅黑

    /// <summary>读取编辑器外观四项偏好（字号/行距/页宽/字体族；无效值静默保留默认，不阻断装载）。</summary>
    private async Task ApplyEditorAppearancePreferenceAsync()
    {
        try
        {
            // 字号（10~40 px 合法域，与设置页档位一致）
            var sizeRaw = await _preferences.GetAsync("editor.fontSize", CancellationToken.None);
            if (double.TryParse(sizeRaw, out var size) && size >= 10 && size <= 40)
            {
                EditorFontSizePx = size;
            }
            // 行距（倍率 1.0~3.0；Modules/01 §4.1 档位 1.4~2.6，放宽钳制防手改越界崩溃）
            var spacingRaw = await _preferences.GetAsync("editor.lineSpacing", CancellationToken.None);
            if (double.TryParse(spacingRaw, out var spacing) && spacing >= 1.0 && spacing <= 3.0)
            {
                EditorLineSpacing = spacing;
            }
            // 页宽（640~780 px：UI/UX 重构·写作台批次"最大阅读宽 780"限幅校准；历史越界值静默回退默认）
            var widthRaw = await _preferences.GetAsync("editor.pageWidth", CancellationToken.None);
            if (double.TryParse(widthRaw, out var width) && width >= 640 && width <= 780)
            {
                EditorPageWidth = width;
            }
            // 字体族（非空才应用；空值保留默认衬线回退链）
            var familyRaw = await _preferences.GetAsync("editor.fontFamily", CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(familyRaw))
            {
                EditorFontFamilyName = familyRaw;
            }
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", "读取编辑器外观偏好失败（回退默认字号 18px/行距 1.8/页宽 780）", ex);
        }
    }

    /// <summary>读取自动保存防抖间隔偏好（Modules/01 §4.2：editor.autosave_debounce_ms，默认 5000，0=仅手动）。</summary>
    private async Task ReadAutosavePreferenceAsync()
    {
        try
        {
            var raw = await _preferences.GetAsync("editor.autosave_debounce_ms", CancellationToken.None);
            if (int.TryParse(raw, out var ms) && ms >= 0)
            {
                _autoSave.ChangeDebounce(TimeSpan.FromMilliseconds(ms));
            }
        }
        catch (Exception ex)
        {
            _log.Warn("WritingDesk", "读取自动保存间隔偏好失败，沿用默认 5 秒防抖", ex); // 偏好读取失败不影响编辑主流程
        }
    }

    /// <summary>装载卷章树（GetTreeAsync）：构建两级节点 + "未分卷"常驻分组，随后按搜索词过滤。</summary>
    private async Task LoadTreeAsync()
    {
        try
        {
            // v0.6.4 反馈修正：刷新前记住展开态（真实卷 id + 未分卷分组），刷新后还原——
            // 此前删除/新建后整树重建，所有卷回落折叠态（用户感知为“卷点不开/内容消失”）。
            var expandedVolumeIds = _masterRoots
                .Where(r => !r.IsPseudoGroup && r.IsExpanded)
                .Select(r => r.Id)
                .ToHashSet();
            var unfiledExpanded = _masterRoots.FirstOrDefault(r => r.IsPseudoGroup)?.IsExpanded ?? false;
            var hadTree = _masterRoots.Count > 0;

            var nodes = await _tree.GetTreeAsync(CancellationToken.None);
            _masterRoots.Clear();
            _masterChapters.Clear();
            var volumeMap = new Dictionary<int, ChapterTreeNodeViewModel>();
            // "未分卷"常驻分组节点（Modules/01 §3.1：不属于任何卷的章节归入此组）
            var unfiled = new ChapterTreeNodeViewModel(this, new ChapterNodeDto(0, ChapterNodeKind.Volume, null, "未分卷", int.MaxValue, 0, null, DateTime.MinValue, DateTime.MinValue), isPseudoGroup: true);

            // 数据层返回扁平有序列表（卷序 → 区内章序），据 ParentVolumeId 归位两级树
            foreach (var dto in nodes)
            {
                if (dto.Kind == ChapterNodeKind.Volume)
                {
                    var volume = new ChapterTreeNodeViewModel(this, dto);
                    volumeMap[dto.Id] = volume;
                    _masterRoots.Add(volume);
                }
                else
                {
                    var chapter = new ChapterTreeNodeViewModel(this, dto);
                    _masterChapters.Add(chapter);
                    if (dto.ParentVolumeId is int vid && volumeMap.TryGetValue(vid, out var parent))
                    {
                        parent.Children.Add(chapter);
                        chapter.ParentNode = parent;
                    }
                    else
                    {
                        unfiled.Children.Add(chapter);
                        chapter.ParentNode = unfiled;
                    }
                }
            }
            _masterRoots.Add(unfiled); // 未分卷分组固定排在卷区之后

            // 还原展开态：首次装载默认展开「未分卷」（有章时一眼可见）；真实卷按刷新前状态还原
            unfiled.IsExpanded = hadTree ? unfiledExpanded : unfiled.Children.Count > 0;
            foreach (var volume in _masterRoots)
            {
                if (!volume.IsPseudoGroup)
                {
                    volume.IsExpanded = expandedVolumeIds.Contains(volume.Id);
                }
            }

            HasChapters = _masterChapters.Count > 0;
            ApplyTreeFilter(); // 重建可见树（保留主副本供过滤/移动定位）
            RestoreCurrentChapterSelection(); // 保持当前章视觉选中（刷新前选中态随节点重建丢失）
            _log.Info("WritingDesk", $"装载卷章树：{_masterRoots.Count - 1} 卷 / {_masterChapters.Count} 章");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            _log.Error("WritingDesk", "装载卷章树失败", ex);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("装载章节列表失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "装载卷章树失败", ex);
        }
    }

    /// <summary>树重建后恢复当前章的视觉选中（抑制再次触发切章/重载正文）。</summary>
    private void RestoreCurrentChapterSelection()
    {
        if (CurrentChapterId <= 0)
        {
            return;
        }
        var node = _masterChapters.FirstOrDefault(c => c.Id == CurrentChapterId);
        if (node is null)
        {
            return;
        }
        _suppressNodeSelection = true;
        try
        {
            node.IsSelected = true;
            if (node.ParentNode is not null)
            {
                node.ParentNode.IsExpanded = true; // 当前章所在卷保持展开
            }
        }
        finally
        {
            _suppressNodeSelection = false; // 选中事件为同步回调，退出后不会重入切章
        }
    }

    /// <summary>按搜索词重建可见树：卷名命中 → 整卷展示；仅章命中 → 只留命中章并自动展开其卷；无匹配 → 空态。</summary>
    private void ApplyTreeFilter()
    {
        var keyword = TreeSearchText?.Trim() ?? string.Empty;
        _treeNoMatchPending = !string.IsNullOrEmpty(keyword);
        TreeNodes.Clear();
        foreach (var volume in _masterRoots)
        {
            volume.VisibleChildren.Clear();
            if (string.IsNullOrEmpty(keyword))
            {
                foreach (var child in volume.Children)
                {
                    volume.VisibleChildren.Add(child); // 无过滤：全量可见
                }
                TreeNodes.Add(volume);
                continue;
            }

            // 卷名/分组名命中 → 整卷保留（含全部子章）
            if (volume.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var child in volume.Children)
                {
                    volume.VisibleChildren.Add(child);
                }
                volume.IsExpanded = true;
                TreeNodes.Add(volume);
                _treeNoMatchPending = false;
                continue;
            }

            // 仅章名命中 → 只保留命中章并自动展开卷（Modules/01 §3.2 搜索行为）
            var matched = volume.Children.Where(c => c.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matched.Count > 0)
            {
                foreach (var child in matched)
                {
                    volume.VisibleChildren.Add(child);
                }
                volume.IsExpanded = true;
                TreeNodes.Add(volume);
                _treeNoMatchPending = false;
            }
        }
        TreeNoMatch = _treeNoMatchPending;
    }

    private bool _treeNoMatchPending; // 过滤过程的临时判定（无匹配空态）

    /// <summary>程序性选中树节点（新建章/移动后恢复视觉选中，抑制切章逻辑重复触发）。</summary>
    private void SelectNodeVisually(ChapterTreeNodeViewModel node)
    {
        _suppressNodeSelection = true;
        try
        {
            foreach (var n in _masterRoots.Concat(_masterChapters))
            {
                n.IsSelected = false;
            }
            node.IsSelected = true;
            _visualSelectedNode = node;
            SelectedTreeNode = node;
        }
        finally
        {
            _suppressNodeSelection = false;
        }
    }

    // ============ 树操作（新建/重命名/删除/移动） ============

    /// <summary>树节点被选中入口（TreeViewItem IsSelected 绑定回调转发；章才切章）。</summary>
    public void HandleNodeSelected(ChapterTreeNodeViewModel node)
    {
        if (_suppressNodeSelection)
        {
            return;
        }
        _visualSelectedNode = node;
        SelectedTreeNode = node;
        if (!node.IsChapter)
        {
            return; // 卷/分组行仅记录定位用途（新建章的目标卷）
        }
        if (node.Id == CurrentChapterId && HasCurrentChapter)
        {
            return; // 已是当前章
        }
        _ = SelectChapterGuardedAsync(node);
    }

    /// <summary>切章入口（含切章保护：脏章先 Flush，失败三选一，Modules/01 §7）。</summary>
    private async Task SelectChapterGuardedAsync(ChapterTreeNodeViewModel node)
    {
        if (_isSaving)
        {
            _shell?.ShowToast("正在保存当前章节，请稍候再切换。", ToastLevel.Warning);
            RevertNodeSelection(node);
            return; // 落盘进行中禁止切换（Modules/01 §7）
        }
        if (!await FlushIfDirtyAsync(allowDialog: true))
        {
            RevertNodeSelection(node); // 用户取消切换 / 保存被放弃失败 → 回拨视觉选中
            return;
        }
        await LoadChapterAsync(node.Id);
    }

    /// <summary>回拨树视觉选中到切章前的节点（保持视觉与数据一致）。</summary>
    private void RevertNodeSelection(ChapterTreeNodeViewModel failedNode)
    {
        _suppressNodeSelection = true;
        try
        {
            failedNode.IsSelected = false;
            if (_visualSelectedNode is { } previous && !ReferenceEquals(previous, failedNode))
            {
                previous.IsSelected = true; // 恢复原选中行
            }
        }
        finally
        {
            _suppressNodeSelection = false;
        }
    }

    /// <summary>新建卷（树底/右键同一入口）：命名 → CreateVolumeAsync → 刷新树。</summary>
    [RelayCommand]
    public async Task NewVolumeAsync()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再新建卷。", ToastLevel.Warning);
            return;
        }
        var result = _dialogs.ShowPrompt("新建卷", "卷名");
        if (!result.Confirmed || string.IsNullOrWhiteSpace(result.Value))
        {
            return; // 用户取消或空名（服务层亦会拒绝，此处提前短路）
        }
        try
        {
            var id = await _tree.CreateVolumeAsync(result.Value.Trim(), CancellationToken.None);
            _shell?.ShowToast($"已新建卷「{result.Value.Trim()}」");
            _log.Info("WritingDesk", $"新建卷 #{id}「{result.Value.Trim()}」");
            await LoadTreeAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("新建卷失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "新建卷失败", ex);
        }
    }

    /// <summary>新建章：目标卷 = 右键所在卷 / 当前选中章所在卷 / 未分卷；创建成功后直接进入编辑（Modules/01 §3.2）。</summary>
    [RelayCommand]
    public async Task NewChapterAsync(object? parameter)
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再新建章。", ToastLevel.Warning);
            return;
        }
        // 目标卷判定：右键节点（卷=自身，章=父卷）；无参时取当前选中节点；都无 → 未分卷
        ChapterTreeNodeViewModel? context = parameter as ChapterTreeNodeViewModel ?? SelectedTreeNode;
        int? volumeId = null;
        string volumeHint = "未分卷";
        if (context is { IsChapter: true })
        {
            volumeId = context.ParentVolumeId;
            volumeHint = context.ParentNode?.Title ?? "未分卷";
        }
        else if (context is { IsVolume: true, IsPseudoGroup: false })
        {
            volumeId = context.Id;
            volumeHint = context.Title;
        }
        else if (context is { IsPseudoGroup: true })
        {
            volumeId = null;
            volumeHint = "未分卷";
        }

        var result = _dialogs.ShowPrompt("新建章", $"章名（加入：{volumeHint}）");
        if (!result.Confirmed || string.IsNullOrWhiteSpace(result.Value))
        {
            return;
        }
        try
        {
            var id = await _tree.CreateChapterAsync(volumeId, result.Value.Trim(), CancellationToken.None);
            _log.Info("WritingDesk", $"新建章 #{id}「{result.Value.Trim()}」（卷={volumeHint}）");
            await LoadTreeAsync();
            // 新章直接进入编辑：程序性选中触发受保护的切章流程（脏章保护仍然生效）
            var node = _masterChapters.FirstOrDefault(n => n.Id == id);
            if (node is not null)
            {
                SelectNodeVisually(node);
                await SelectChapterGuardedAsync(node);
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("新建章失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "新建章失败", ex);
        }
    }

    /// <summary>重命名卷/章（RenameAsync 仅改标题）。</summary>
    public async Task RenameNode(ChapterTreeNodeViewModel node)
    {
        if (!node.CanManage)
        {
            return;
        }
        var result = _dialogs.ShowPrompt("重命名", "新名称", node.Title);
        if (!result.Confirmed || string.IsNullOrWhiteSpace(result.Value) || string.Equals(result.Value.Trim(), node.Title, StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            await _tree.RenameAsync(node.Kind, node.Id, result.Value.Trim(), CancellationToken.None);
            node.Title = result.Value.Trim(); // 局部更新，避免整树重载
            _shell?.ShowToast("已重命名。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("重命名失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "重命名失败", ex);
        }
    }

    /// <summary>删除：章 → 软删除进回收站（E-15）；卷 → 物理删除（旗下章转未分卷，服务层 SET NULL 语义）。</summary>
    public async Task DeleteNode(ChapterTreeNodeViewModel node)
    {
        if (!node.CanManage)
        {
            return;
        }
        if (node.IsChapter)
        {
            // 删章确认：展示章名与字数（Modules/01 §3.2）
            var confirmed = _dialogs.Confirm(
                "删除章节",
                $"将「{node.Title}」移入回收站？\n\n字数：{node.WordCount:N0} 字\n删除后可在左侧「回收站」入口恢复，版本与批注会保留。",
                "移入回收站", danger: true);
            if (!confirmed)
            {
                return;
            }
        }
        else
        {
            // 删卷确认：列出影响面（旗下章转未分卷，卷本身物理删除）
            var confirmed = _dialogs.Confirm(
                "删除卷",
                $"将卷「{node.Title}」删除？\n\n卷下的 {node.Children.Count} 个章节将转入「未分卷」分组，正文不会丢失；卷本身将被移除。",
                "删除卷", danger: true);
            if (!confirmed)
            {
                return;
            }
        }
        try
        {
            var childCount = node.IsChapter ? 0 : node.Children.Count;
            await _tree.DeleteToRecycleAsync(node.Kind, node.Id, CancellationToken.None);
            // v0.6.4 反馈修正：卷删除为物理删除（旗下章转未分卷）——明确说明去向，避免"删了但章节还在"的误解
            _shell?.ShowToast(node.IsChapter
                ? $"已删除「{node.Title}」，可在左侧「回收站」恢复。"
                : $"已删除卷「{node.Title}」，{childCount} 个章节已转入「未分卷」。", ToastLevel.Warning);
            if (node.IsChapter && node.Id == CurrentChapterId)
            {
                ClearCurrentChapter(); // 删除的是当前章：卸载编辑器内容
            }
            await LoadTreeAsync();
            _ = RefreshRecycleCountAsync(); // 回收站徽标刷新
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("删除失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "删除失败", ex);
        }
    }

    /// <summary>上移/下移（direction=-1/+1）：与相邻同级节点交换 sort_order（UX/04 §3 点击等价拖拽）。</summary>
    public async Task MoveNode(ChapterTreeNodeViewModel node, int direction)
    {
        if (!node.CanManage)
        {
            return;
        }
        // 同级兄弟序列：章 = 父节点 Children；卷 = 根节点序列（不含未分卷分组）
        var siblings = node.IsChapter
            ? node.ParentNode?.Children.ToList() ?? new List<ChapterTreeNodeViewModel>()
            : _masterRoots.Where(r => !r.IsPseudoGroup).ToList();
        var index = siblings.IndexOf(node);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= siblings.Count)
        {
            _shell?.ShowToast(direction < 0 ? "已在最顶部。" : "已在最末尾。", ToastLevel.Warning);
            return;
        }
        var neighbor = siblings[target];
        try
        {
            // 交换排序值：两条 MoveReorderAsync 调用（服务只赋值不做邻位重算，序值由 UI 计算）
            await _tree.MoveReorderAsync(node.Kind, node.Id, node.IsChapter ? node.ParentVolumeId : null, neighbor.SortOrder, CancellationToken.None);
            await _tree.MoveReorderAsync(neighbor.Kind, neighbor.Id, neighbor.IsChapter ? neighbor.ParentVolumeId : null, node.SortOrder, CancellationToken.None);
            await LoadTreeAsync();
            if (node.Id == CurrentChapterId || !node.IsChapter)
            {
                SelectNodeVisually(node); // 保持原节点视觉选中
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("移动失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "移动节点失败", ex);
        }
    }

    // ============ 卷章树拖拽排序（Modules/01 §3.2 拖动排序；手势由视图转发，排序计算在此） ============

    /// <summary>拖放插入模式（相对目标节点的落点）。</summary>
    private enum DropMode
    {
        /// <summary>目标行上半：插入到目标之前（章拖入卷时 = 插到卷首）。</summary>
        Above,

        /// <summary>目标行下半：插入到目标之后（章拖入卷时 = 追加到卷尾）。</summary>
        Below,

        /// <summary>目标行中部（仅卷行）：拖入目标卷 = 追加到卷内末尾（跨卷"移动到"的简化语义）。</summary>
        Into,
    }

    private ChapterTreeNodeViewModel? _dragSource;  // 当前拖拽源节点（DoDragDrop 期间有效）
    private ChapterTreeNodeViewModel? _dropTarget;  // 当前悬停指示的目标节点（换目标时清旧指示）
    private DropMode _dropMode;                     // 当前悬停的插入模式（Drop 时还原落点语义）

    /// <summary>拖拽开始（视图 DoDragDrop 前调用）：登记源节点并清残留指示。</summary>
    public void PrepareNodeDrag(ChapterTreeNodeViewModel node)
    {
        ClearNodeDropFeedback();
        _dragSource = node;
    }

    /// <summary>拖拽结束（DoDragDrop 返回后调用：含 Esc 取消与落点未命中，一律清态回弹）。</summary>
    public void FinishNodeDrag()
    {
        _dragSource = null;
        _dropTarget = null;
        ClearNodeDropFeedback();
    }

    /// <summary>清空整树拖放指示（遍历主副本，保持视觉与状态一致）。</summary>
    private void ClearNodeDropFeedback()
    {
        foreach (var node in _masterRoots.Concat(_masterChapters))
        {
            node.ClearDropIndicator();
        }
    }

    /// <summary>
    /// 拖拽悬停入口（视图 TreeViewItem.DragOver 计算好行内落点比例后转发）：
    /// 按源/目标种类与落点比例判定允许效果并维护行指示，回写 e.Effects 供拖拽光标反馈。
    /// 规则：章 → 章（上/下半 = 插入前/后）、章 → 卷（上半 = 卷首，其余 = 卷尾/卷内）、卷 → 卷（上/下半）、其余禁拖。
    /// </summary>
    /// <param name="target">悬停目标节点。</param>
    /// <param name="ratio">落点在行内的纵向比例（0 顶 ~ 1 底）。</param>
    /// <param name="e">拖拽事件（仅用于回写 Effects/Handled）。</param>
    public void HandleNodeDragOver(ChapterTreeNodeViewModel target, double ratio, DragEventArgs e)
    {
        var source = _dragSource;
        if (source is null || ReferenceEquals(source, target))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var mode = ResolveDropMode(source, target, ratio);
        if (mode is null)
        {
            // 禁拖组合（卷拖到章行 / 卷拖到未分卷组）：无指示、光标禁放
            _dropTarget?.ClearDropIndicator();
            _dropTarget = null;
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_dropTarget is not null && !ReferenceEquals(_dropTarget, target))
        {
            _dropTarget.ClearDropIndicator(); // 换目标：清旧行指示
        }
        _dropTarget = target;
        _dropMode = mode.Value;
        target.IsDropAbove = mode == DropMode.Above;
        target.IsDropBelow = mode == DropMode.Below;
        target.IsDropInto = mode == DropMode.Into;
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    /// <summary>按源/目标种类与落点比例解析插入模式；禁拖组合返回 null。</summary>
    private static DropMode? ResolveDropMode(ChapterTreeNodeViewModel source, ChapterTreeNodeViewModel target, double ratio)
    {
        if (source.IsVolume)
        {
            // 卷只能与卷换序（未分卷组不是数据行，不参与）
            if (!target.IsVolume || target.IsPseudoGroup)
            {
                return null;
            }
            return ratio < 0.5 ? DropMode.Above : DropMode.Below;
        }
        // 章源：拖到卷行 = 移动到该卷（上半 = 卷首，其余 = 卷尾/卷内）；拖到章行 = 前/后插入
        if (target.IsVolume)
        {
            return ratio < 0.5 ? DropMode.Above : DropMode.Into;
        }
        return ratio < 0.5 ? DropMode.Above : DropMode.Below;
    }

    /// <summary>拖放落定（视图 TreeViewItem.Drop / TreeView.Drop 转发）：计算目标序列并提交 MoveReorderAsync。</summary>
    public async Task HandleNodeDropAsync(ChapterTreeNodeViewModel target, DragEventArgs e)
    {
        e.Handled = true;
        var source = _dragSource;
        if (source is null)
        {
            return;
        }
        try
        {
            // 1) 还原落点语义 → 目标同级序列 + 插入下标
            List<ChapterTreeNodeViewModel> list;
            int? newParentVolumeId;
            var isVolumeMove = source.IsVolume;
            if (isVolumeMove)
            {
                if (!target.IsVolume || target.IsPseudoGroup)
                {
                    return; // 禁拖组合（光标已反馈 None）：静默回弹
                }
                list = _masterRoots.Where(r => !r.IsPseudoGroup).ToList();
                newParentVolumeId = null;
            }
            else if (target.IsVolume)
            {
                // 跨卷"移动到"：拖入目标卷（未分卷组 → newVolumeId=null）
                list = target.Children.ToList();
                newParentVolumeId = target.IsPseudoGroup ? null : target.Id;
            }
            else
            {
                list = target.ParentNode?.Children.ToList() ?? new List<ChapterTreeNodeViewModel>();
                newParentVolumeId = target.ParentVolumeId;
            }

            // 2) 按落点模式换算插入下标并从旧位置摘除源节点：
            //    Above = 目标前（章拖入卷时目标卷不在子列表，IndexOf=-1 → 0 即卷首）；
            //    Below = 目标后；Into/卷尾 = 追加到末尾
            var index = _dropMode switch
            {
                DropMode.Above => Math.Max(list.IndexOf(target), 0),
                DropMode.Below => Math.Max(list.IndexOf(target), -1) + 1,
                _ => list.Count,
            };
            list.Remove(source);
            index = Math.Clamp(index, 0, list.Count);
            list.Insert(index, source);

            // 3) 生成需要提交的排序赋值（仅实际变化的节点；服务只赋值不做邻位重算）
            var changed = new List<(ChapterNodeKind Kind, int Id, int? VolumeId, int Order)>();
            for (var i = 0; i < list.Count; i++)
            {
                var node = list[i];
                var parentUnchanged = node.IsVolume || Equals(node.ParentVolumeId, newParentVolumeId);
                if (parentUnchanged && node.SortOrder == i)
                {
                    continue; // 序值与父卷均未变：无需写库
                }
                changed.Add((node.Kind, node.Id, node.IsChapter ? newParentVolumeId : null, i));
            }
            if (changed.Count == 0)
            {
                return; // 落回原位：无操作不弹 Toast
            }

            foreach (var (kind, id, volumeId, order) in changed)
            {
                await _tree.MoveReorderAsync(kind, id, volumeId, order, CancellationToken.None);
            }
            await LoadTreeAsync(); // 重载树（成功刷新序；失败即回弹到库内真实序）
            _shell?.ShowToast($"已移动「{source.Title}」。");
            _log.Info("WritingDesk", $"拖拽移动「{source.Title}」→ 序 {index}（父卷={newParentVolumeId?.ToString() ?? "未分卷"}），共更新 {changed.Count} 节点");
            // 保持源节点视觉选中（移动的是当前章或卷行）
            if (source.Id == CurrentChapterId || _visualSelectedNode == source)
            {
                var reloaded = source.IsChapter
                    ? _masterChapters.FirstOrDefault(n => n.Id == source.Id)
                    : _masterRoots.FirstOrDefault(n => n.Id == source.Id);
                if (reloaded is not null)
                {
                    SelectNodeVisually(reloaded);
                }
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            await LoadTreeAsync(); // 失败回弹：重载列表恢复库内真实序
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("移动失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "拖拽移动节点失败", ex);
            await LoadTreeAsync();
        }
        finally
        {
            FinishNodeDrag(); // 清指示与拖拽态（Esc 取消/落空同样走视图的 finally）
        }
    }

    /// <summary>清指定目标行的拖放指示（视图 TreeViewItem.DragLeave 转发）。</summary>
    public void ClearNodeDropTarget(ChapterTreeNodeViewModel target) => target.ClearDropIndicator();

    // ============ 导出（M3 收尾：写作台工具条 → 导出对话框 → IExportService） ============

    /// <summary>TXT 卷分隔行模板（{0} = 卷名；数据层按卷分组输出于非首卷前）。</summary>
    private const string ExportVolumeSeparator = "════════ {0} ════════";

    /// <summary>导出稿件（工具条入口）：对话框收集范围/格式/编码/路径 → IExportService → 结果 Toast（含路径）。</summary>
    [RelayCommand]
    public async Task ExportAsync()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先打开项目再导出。", ToastLevel.Warning);
            return;
        }
        // 当前卷上下文：选中章取父卷；选中卷（非未分卷组）取自身；其余禁用"当前卷"档
        string? volumeTitle = null;
        if (SelectedTreeNode is { IsChapter: true } chapterNode)
        {
            volumeTitle = chapterNode.ParentNode?.IsPseudoGroup == false ? chapterNode.ParentNode.Title : null;
        }
        else if (SelectedTreeNode is { IsVolume: true, IsPseudoGroup: false } volumeNode)
        {
            volumeTitle = volumeNode.Title;
        }
        var context = new ExportDialogContext(
            ProjectTitle: _shell?.CurrentProjectName ?? "稿件",
            CurrentVolumeTitle: volumeTitle,
            CurrentChapterTitle: HasCurrentChapter ? CurrentChapterTitle : null);
        var choice = _dialogs.ShowExportDialog(context);
        if (!choice.Confirmed)
        {
            return; // 用户取消
        }
        try
        {
            // 范围三档 → 服务互斥参数（All: 均空 / CurrentVolume: 仅 volumeId / CurrentChapter: 仅 chapterIds）
            int? volumeId = null;
            IReadOnlyList<int>? chapterIds = null;
            switch (choice.Scope)
            {
                case ExportScope.CurrentVolume:
                    volumeId = SelectedTreeNode is { IsChapter: true } cn ? cn.ParentVolumeId
                             : SelectedTreeNode is { IsVolume: true, IsPseudoGroup: false } vn ? vn.Id : null;
                    break;
                case ExportScope.CurrentChapter:
                    chapterIds = new[] { CurrentChapterId };
                    break;
            }
            var result = choice.Markdown
                ? await _export.ExportMarkdownAsync(volumeId, chapterIds, choice.TargetPath, CancellationToken.None)
                : await _export.ExportTxtAsync(volumeId, chapterIds, ExportVolumeSeparator, choice.Encoding, choice.TargetPath, CancellationToken.None);
            _shell?.ShowToast($"导出完成：{result.ChapterCount} 章 / {result.FileBytes:N0} 字节\n{result.TargetPath}");
            _log.Info("WritingDesk", $"导出完成：{result.TargetPath}（{result.VolumeCount} 卷 / {result.ChapterCount} 章 / {result.FileBytes} 字节）");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 业务失败话术（路径无效/被占用等）
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("导出失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "导出稿件失败", ex);
        }
    }

    // ============ 右面板宽度/折叠记忆（Modules/01 §4.2：ui.right_width / ui.right_collapsed） ============

    /// <summary>刷新回收站徽标计数（树底入口按钮文本）。</summary>
    private async Task RefreshRecycleCountAsync()
    {
        try
        {
            var items = await _documents.ListRecycledAsync(CancellationToken.None);
            RecycleButtonText = items.Count > 0 ? $"回收站({items.Count})" : "回收站";
        }
        catch
        {
            // 徽标刷新失败静默（打开浮层时会再次拉取并展示错误）
        }
    }

    /// <summary>打开回收站浮层（拉取列表）。</summary>
    [RelayCommand]
    public async Task OpenRecycleAsync()
    {
        try
        {
            var items = await _documents.ListRecycledAsync(CancellationToken.None);
            RecycledItems.Clear();
            foreach (var item in items)
            {
                RecycledItems.Add(new RecycledChapterItemViewModel(item));
            }
            RecycleButtonText = items.Count > 0 ? $"回收站({items.Count})" : "回收站";
            IsRecycleOpen = true;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("读取回收站失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "读取回收站失败", ex);
        }
    }

    /// <summary>关闭回收站浮层。</summary>
    [RelayCommand]
    public void CloseRecycle() => IsRecycleOpen = false;

    /// <summary>从回收站恢复章节（连同正文/状态/卷归属完整还原，E-15）。</summary>
    [RelayCommand]
    public async Task RestoreRecycledAsync(object? parameter)
    {
        if (parameter is not RecycledChapterItemViewModel item)
        {
            return;
        }
        try
        {
            await _documents.RestoreRecycledAsync(item.Id, CancellationToken.None);
            _shell?.ShowToast($"已恢复「{item.Title}」。");
            IsRecycleOpen = false;
            await LoadTreeAsync();
            _ = RefreshRecycleCountAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("恢复失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "回收站恢复失败", ex);
        }
    }

    /// <summary>彻底删除回收站章节（物理删除；数据层对无快照章强制先落 Manual 快照兜底，Modules/09 §7.1）。</summary>
    [RelayCommand]
    public async Task PurgeRecycledAsync(object? parameter)
    {
        if (parameter is not RecycledChapterItemViewModel item)
        {
            return;
        }
        var confirmed = _dialogs.Confirm(
            "彻底删除",
            $"将「{item.Title}」从回收站彻底删除？\n\n该操作不可撤销：正文、版本与批注将一并清除。\n若该章尚无任何快照，系统会先自动保存一条版本快照兜底。",
            "彻底删除", danger: true);
        if (!confirmed)
        {
            return;
        }
        try
        {
            // 彻底删除走树服务（含无快照章强制 Manual 快照兜底与操作日志，Modules/09 §7.1）
            await _tree.PurgeRecycledAsync(item.Id, CancellationToken.None);
            _shell?.ShowToast($"已彻底删除「{item.Title}」。", ToastLevel.Warning);
            await OpenRecycleAsync(); // 刷新浮层列表
            _ = RefreshRecycleCountAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("彻底删除失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "彻底删除失败", ex);
        }
    }

    // ============ 章节装载与自动保存环 ============

    /// <summary>装载章（LoadAsync）：正文/元数据/批注一次就位；编辑器文档整体替换（Modules/01 §10 性能红线）。</summary>
    private async Task LoadChapterAsync(int chapterId)
    {
        _autoSave.CancelPending(); // 旧章挂起的防抖保存作废（正文基线即将被替换）
        IsLoadingChapter = true;
        try
        {
            var doc = await _documents.LoadAsync(chapterId, CancellationToken.None);
            _suppressBodyLoop = true; // 程序性赋值：不触发脏态/防抖
            try
            {
                CurrentChapterId = doc.ChapterId;
                CurrentChapterTitle = doc.Title;
                CurrentChapterStatusText = MapStatusText(doc.Status);
                BodyText = doc.BodyText; // 编辑器经 BodyText 整体替换建文档
                CaretOffset = 0;
                SelectionStart = 0;
                SelectionLength = 0;
            }
            finally
            {
                _suppressBodyLoop = false;
            }
            _lastSavedBody = doc.BodyText;  // 差分基线 = 初始正文
            _lastWordCount = doc.WordCount;
            WordCountText = $"{doc.WordCount:N0} 字";
            IsEditorReadOnly = doc.Status == ChapterStatus.Locked; // 锁定章禁止误改
            SetSavePhase(SavePhase.Saved, doc.UpdatedAtUtc.ToLocalTime());
            HasCurrentChapter = true;
            UpdateShellStatus();
            var node = _masterChapters.FirstOrDefault(n => n.Id == chapterId);
            if (node is not null)
            {
                node.WordCount = doc.WordCount; // 树行字数就地刷新
            }
            await RefreshAnnotationsAsync(); // 批注面板随章装载
            _log.Info("WritingDesk", $"载入章节 #{chapterId}「{doc.Title}」，{doc.WordCount:N0} 字");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            HasCurrentChapter = false;
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("章节载入失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", $"载入章节 #{chapterId} 失败", ex);
            HasCurrentChapter = false;
        }
        finally
        {
            IsLoadingChapter = false;
        }
    }

    /// <summary>重载当前章（版本恢复广播 / 外部改动后同步编辑器）：内容一致时跳过，避免无谓的撤销栈清空。</summary>
    private async Task ReloadCurrentChapterAsync()
    {
        if (!HasCurrentChapter || _isSaving)
        {
            return;
        }
        try
        {
            var doc = await _documents.LoadAsync(CurrentChapterId, CancellationToken.None);
            if (string.Equals(doc.BodyText, BodyText, StringComparison.Ordinal))
            {
                // 内容一致（本机保存广播）：只刷新元数据，不动编辑器状态（不触碰光标与撤销栈）
                CurrentChapterTitle = doc.Title;
                CurrentChapterStatusText = MapStatusText(doc.Status);
                return;
            }
            await LoadChapterAsync(doc.ChapterId); // 内容不同（恢复/外部改动）：整体重载
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", $"重载章节 #{CurrentChapterId} 失败", ex);
        }
    }

    /// <summary>自动保存防抖到点（AD-008）：执行无对话框的静默保存。</summary>
    private async void OnAutoSaveDebounceElapsed(object? sender, EventArgs e)
    {
        try
        {
            await SaveCoreAsync(manual: false);
        }
        catch (MojingException ex)
        {
            SetSavePhase(SavePhase.Dirty, null); // 保存失败回到脏态，内容仍在本机编辑器中不丢失
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            SetSavePhase(SavePhase.Dirty, null);
            _shell?.ShowToast("自动保存失败，内容仍在编辑器中；请尝试 Ctrl+S 手动保存。", ToastLevel.Error);
            _log.Error("WritingDesk", "自动保存失败", ex);
        }
    }

    /// <summary>
    /// 保存核心（抛异常版）：计算编辑增量 → SaveBodyAsync(deltas 重载) 单事务落盘（含日统计/快照判定，Architecture/05 §2）。
    /// 调用方负责异常处理与状态回退。
    /// </summary>
    private async Task SaveCoreAsync(bool manual)
    {
        if (!HasCurrentChapter || _isSaving)
        {
            return;
        }
        if (IsComposing)
        {
            _autoSave.NotifyContentChanged(); // IME 组合期间不落盘：组合结束后文本变化会重新计时
            return;
        }
        if (string.Equals(BodyText, _lastSavedBody, StringComparison.Ordinal))
        {
            return; // 内容无变化：不产生保存事务（手动保存同样跳过，数据层查重语义等价）
        }
        _isSaving = true;
        SetSavePhase(SavePhase.Saving, null);
        try
        {
            var body = BodyText;
            var wordCount = CountNonWhitespace(body);
            // v1 简化差分：单条净增量；内容等长改写时增量为空数组，由数据层/下游扫描端兜底（见 ComputeSimpleDeltas 注释）
            var deltas = ComputeSimpleDeltas(_lastSavedBody, body);
            await _documents.SaveBodyAsync(CurrentChapterId, body, wordCount, deltas, CancellationToken.None);
            _lastSavedBody = body; // 落盘成功后推进差分基线
            _lastWordCount = wordCount;
            WordCountText = $"{wordCount:N0} 字";
            var node = _masterChapters.FirstOrDefault(n => n.Id == CurrentChapterId);
            if (node is not null)
            {
                node.WordCount = wordCount; // 树行字数就地刷新
            }
            SetSavePhase(SavePhase.Saved, DateTime.Now);
            UpdateShellStatus();
            if (manual)
            {
                // Ctrl+S 语义（Modules/09 §2.2）：正文事务外再落 Manual 快照（数据层自带查重防挤占保留额度）
                await _documents.CreateVersionAsync(CurrentChapterId, body, string.Empty, string.Empty, VersionSource.Manual, CancellationToken.None);
                _shell?.ShowToast("已保存并创建版本快照。");
                _log.Info("WritingDesk", $"手动保存章节 #{CurrentChapterId}（含 Manual 快照），{wordCount:N0} 字");
            }
        }
        finally
        {
            _isSaving = false;
        }
    }

    /// <summary>Ctrl+S 手动保存：立即落盘 + Manual 版本快照（Modules/09 §2.2 手动保存触发器）。</summary>
    [RelayCommand]
    public async Task SaveNowAsync()
    {
        if (!HasCurrentChapter)
        {
            _shell?.ShowToast("请先选择章节再保存。", ToastLevel.Warning);
            return;
        }
        try
        {
            await SaveCoreAsync(manual: true);
        }
        catch (MojingException ex)
        {
            SetSavePhase(SavePhase.Dirty, null);
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            SetSavePhase(SavePhase.Dirty, null);
            _shell?.ShowToast("保存失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "手动保存失败", ex);
        }
    }

    /// <summary>
    /// 切章保护（Modules/01 §7）：脏章先 Flush；落盘失败弹【重试/放弃修改/取消切换】三选一，绝不静默丢文。
    /// 返回 false 表示本次切换/外部操作应当中止。
    /// </summary>
    private async Task<bool> FlushIfDirtyAsync(bool allowDialog)
    {
        if (!HasCurrentChapter || string.Equals(BodyText, _lastSavedBody, StringComparison.Ordinal))
        {
            return true; // 干净：无需冲刷
        }
        if (_isSaving)
        {
            _shell?.ShowToast("正在保存本章，请稍候再切换。", ToastLevel.Warning);
            return false; // 落盘进行中禁止切换
        }
        while (true)
        {
            try
            {
                await SaveCoreAsync(manual: false);
                return true;
            }
            catch (MojingException ex) when (allowDialog)
            {
                // 三选一保护弹窗（Modules/01 §9 确认弹窗态：绝不静默丢文）
                var choice = _dialogs.ShowChoice(
                    "保存失败",
                    $"章节「{CurrentChapterTitle}」的修改未能成功保存：\n\n{ex.UserMessage}\n\n请选择如何处理当前修改。",
                    danger: false,
                    "重试", "放弃修改", "取消切换");
                if (choice == 0)
                {
                    continue; // 重试落盘
                }
                if (choice == 1)
                {
                    // 放弃修改：编辑器回滚到最近落盘内容（不写库，本地显示与库一致）
                    LoadBodyProgrammatically(_lastSavedBody);
                    SetSavePhase(SavePhase.Saved, null);
                    return true;
                }
                return false; // 取消切换
            }
            catch (MojingException ex)
            {
                _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 无对话框路径（恢复前置冲刷）：失败即中止
                return false;
            }
            catch (Exception ex)
            {
                _log.Error("WritingDesk", "切章前冲刷保存失败", ex);
                if (allowDialog)
                {
                    var choice = _dialogs.ShowChoice(
                        "保存失败",
                        $"章节「{CurrentChapterTitle}」的修改未能成功保存（未知错误）。\n\n请选择如何处理当前修改。",
                        danger: false,
                        "重试", "放弃修改", "取消切换");
                    if (choice == 0)
                    {
                        continue;
                    }
                    if (choice == 1)
                    {
                        LoadBodyProgrammatically(_lastSavedBody);
                        SetSavePhase(SavePhase.Saved, null);
                        return true;
                    }
                }
                return false;
            }
        }
    }

    /// <summary>程序性回滚正文显示（护栏期内赋值，不触发脏态/防抖）。</summary>
    private void LoadBodyProgrammatically(string body)
    {
        _suppressBodyLoop = true;
        try
        {
            BodyText = body;
        }
        finally
        {
            _suppressBodyLoop = false;
        }
    }

    /// <summary>
    /// ChapterSavedMessage 处理（AD-021）：本机保存 → 乐观刷新保存态；
    /// 空增量 = 整章级替换信号（版本恢复等）→ 重载当前章（Modules/09 §5 第 6 步编辑器重载）。
    /// </summary>
    public void Receive(ChapterSavedMessage message)
    {
        if (message.ChapterId != CurrentChapterId)
        {
            return; // 非当前章（树行字数由下次树装载刷新，避免跨章高频刷新）
        }
        if (_isSaving)
        {
            return; // 本机保存流程已在 SaveCoreAsync 内置态，避免重复置态
        }
        // 恢复/外部改动广播：内容与编辑器不一致时重载（一致则保持编辑器状态不动）
        _ = ReloadCurrentChapterAsync();
        SetSavePhase(SavePhase.Saved, message.SavedAtUtc.ToLocalTime());
        UpdateShellStatus();
    }

    /// <summary>保存三态置位（含时间文本与联动刷新）。</summary>
    private void SetSavePhase(SavePhase phase, DateTime? savedAtLocal)
    {
        if (savedAtLocal is { } time)
        {
            LastSavedTimeText = time.ToString("HH:mm:ss");
        }
        SavePhase = phase;
        UpdateShellStatus();
    }

    /// <summary>同步壳层状态栏占位（保存状态 / 本章字数）。</summary>
    private void UpdateShellStatus()
    {
        if (_shell is null)
        {
            return;
        }
        _shell.SaveStatusText = SaveStateText;
        _shell.WordCountText = HasCurrentChapter ? $"{_lastWordCount:N0}" : "—";
    }

    /// <summary>清空当前章编辑态（删章/项目关闭时调用）。</summary>
    private void ClearCurrentChapter()
    {
        _autoSave.CancelPending();
        _suppressBodyLoop = true;
        try
        {
            BodyText = string.Empty;
        }
        finally
        {
            _suppressBodyLoop = false;
        }
        CurrentChapterId = 0;
        CurrentChapterTitle = "";
        HasCurrentChapter = false;
        _lastSavedBody = string.Empty;
        _lastWordCount = 0;
        WordCountText = "0 字";
        Annotations.Clear();
        _annotationSource.Clear();
        SetSavePhase(SavePhase.Saved, null);
        UpdateShellStatus();
    }

    /// <summary>项目关闭：整页清空回初始态。</summary>
    private void ClearWorkspace()
    {
        if (IsImmersive)
        {
            ExitImmersive(); // 项目关闭时退出沉浸态
        }
        ClearCurrentChapter();
        _masterRoots.Clear();
        _masterChapters.Clear();
        TreeNodes.Clear();
        HasChapters = false;
        _visualSelectedNode = null;
        SelectedTreeNode = null;
    }

    // ============ 字数统计（300ms 防抖后台计数） ============

    /// <summary>字数防抖到点：后台线程计数（O(N) 非空白字符口径，AD-007），完成后回写。</summary>
    private async void OnWordCountTimerTick(object? sender, EventArgs e)
    {
        _wordCountTimer.Stop();
        if (IsComposing)
        {
            return; // IME 组合期间冻结字数快照回读（Modules/01 §10 性能红线）
        }
        var snapshot = BodyText; // 快照回读：统计期间再输入由下一次防抖覆盖
        try
        {
            var count = await Task.Run(() => CountNonWhitespace(snapshot));
            if (!string.Equals(snapshot, BodyText, StringComparison.Ordinal) || IsComposing)
            {
                return; // 统计期间文本已变化：丢弃本次结果（下一轮为准）
            }
            _lastWordCount = count;
            WordCountText = $"{count:N0} 字";
            var node = _masterChapters.FirstOrDefault(n => n.Id == CurrentChapterId);
            if (node is not null)
            {
                node.WordCount = count; // 树行字数就地刷新
            }
            UpdateShellStatus();
        }
        catch
        {
            // 统计失败静默：字数仅展示用，不影响保存（保存时重新计算）
        }
    }

    /// <summary>非空白字符计数（AD-007 口径）。</summary>
    private static int CountNonWhitespace(string text)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// v1 简化差分（任务口径）：公共前缀/后缀收缩后输出单条净增量 OffsetDelta(变更点, 净字符变化)。
    /// 说明：单条净增量无法表达多次分离编辑的精确轨迹；当净变化为 0（等长改写）时返回空数组，
    /// 下游批注锚点扫描端（保存广播后的整章校验）兜底修正。空数组=无增量信息，非"整章替换"信号。
    /// </summary>
    private static IReadOnlyList<OffsetDelta> ComputeSimpleDeltas(string oldText, string newText)
    {
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return Array.Empty<OffsetDelta>(); // 无变化：空增量（调用方也无需发起保存）
        }
        var min = Math.Min(oldText.Length, newText.Length);
        var prefix = 0;
        while (prefix < min && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }
        var suffix = 0;
        var suffixLimit = min - prefix; // 前后缀不得重叠
        while (suffix < suffixLimit && oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }
        return new[] { new OffsetDelta(prefix, newText.Length - oldText.Length) }; // 变更点=公共前缀末尾，净变化=长度差
    }

    // ============ 查找替换浮层（E-11 当前章） ============

    /// <summary>打开查找浮层（Ctrl+F：仅查找）。沉浸模式下先退沉浸（浮层在覆盖层之下会被遮挡，保证可见）。</summary>
    [RelayCommand]
    public void OpenFind()
    {
        if (IsImmersive)
        {
            ExitImmersive();
        }
        IsFindOpen = true;
        ShowReplace = false;
        RebuildMatches();
    }

    /// <summary>打开替换浮层（Ctrl+H：查找 + 替换行）。沉浸模式下先退沉浸（同查找浮层的可见性保障）。</summary>
    [RelayCommand]
    public void OpenReplace()
    {
        if (IsImmersive)
        {
            ExitImmersive();
        }
        IsFindOpen = true;
        ShowReplace = true;
        RebuildMatches();
    }

    /// <summary>关闭查找浮层。</summary>
    [RelayCommand]
    public void CloseFind()
    {
        IsFindOpen = false;
        _matches.Clear();
        _matchIndex = -1;
        MatchSummaryText = "";
    }

    /// <summary>Esc 分级处理：先关查找浮层，再退沉浸模式（UX/05 编辑器组优先于视图组）。</summary>
    [RelayCommand]
    public void HandleEscape()
    {
        if (IsFindOpen)
        {
            CloseFind();
            return;
        }
        if (IsImmersive)
        {
            ExitImmersive();
        }
    }

    /// <summary>构造查找正则（按开关拼接：字面转义 / \b 全词 / IgnoreCase）。</summary>
    private Regex? BuildMatchRegex()
    {
        if (string.IsNullOrEmpty(SearchText))
        {
            return null;
        }
        try
        {
            var pattern = IsRegex ? SearchText : Regex.Escape(SearchText); // 字面模式先转义
            if (IsWholeWord)
            {
                pattern = $@"\b(?:{pattern})\b"; // 全词匹配（CJK 单字场景退化为普通匹配，可接受）
            }
            var options = RegexOptions.CultureInvariant | (IsCaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            return new Regex(pattern, options);
        }
        catch (ArgumentException)
        {
            return null; // 正则无效：调用方给出行内错误文案
        }
    }

    /// <summary>重建匹配缓存（SearchText/开关/正文变化时调用；上限 10000 处防病态正则刷爆内存）。</summary>
    private void RebuildMatches()
    {
        _matches.Clear();
        _matchIndex = -1;
        if (!IsFindOpen)
        {
            MatchSummaryText = "";
            return;
        }
        if (string.IsNullOrEmpty(SearchText))
        {
            MatchSummaryText = "";
            return;
        }
        _matchRegex = BuildMatchRegex();
        if (_matchRegex is null)
        {
            MatchSummaryText = IsRegex ? "正则表达式无效" : "";
            return;
        }
        try
        {
            foreach (Match m in _matchRegex.Matches(BodyText))
            {
                _matches.Add((m.Index, m.Length));
                if (_matches.Count >= 10000)
                {
                    break; // 匹配上限保护
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            MatchSummaryText = "匹配耗时过长，已中止。";
            return;
        }
        MatchSummaryText = _matches.Count > 0 ? $"共 {_matches.Count} 处" : "无匹配";
    }

    /// <summary>查找词/选项变化 → 重建匹配。</summary>
    partial void OnSearchTextChanged(string value) => RebuildMatches();

    partial void OnIsRegexChanged(bool value) => RebuildMatches();

    partial void OnIsCaseSensitiveChanged(bool value) => RebuildMatches();

    partial void OnIsWholeWordChanged(bool value) => RebuildMatches();

    /// <summary>下一个匹配（循环；Enter 语义）。</summary>
    [RelayCommand]
    public void FindNext()
    {
        if (_matches.Count == 0)
        {
            return;
        }
        // 从当前光标/选区之后找第一个命中，找不到则回到第一个（循环语义）
        var from = SelectionStart + Math.Max(SelectionLength - 1, 0);
        _matchIndex = _matches.FindIndex(m => m.Start > from);
        if (_matchIndex < 0)
        {
            _matchIndex = 0;
        }
        SelectMatch(_matchIndex);
    }

    /// <summary>上一个匹配（循环；Shift+Enter 语义）。</summary>
    [RelayCommand]
    public void FindPrevious()
    {
        if (_matches.Count == 0)
        {
            return;
        }
        var before = _matches.Where(m => m.Start < SelectionStart).ToList();
        _matchIndex = before.Count > 0 ? _matches.IndexOf(before[^1]) : _matches.Count - 1;
        SelectMatch(_matchIndex);
    }

    /// <summary>定位到匹配项：选区高亮 + 滚动（跳转令牌触发编辑器滚动）。</summary>
    private void SelectMatch(int index)
    {
        if (index < 0 || index >= _matches.Count)
        {
            return;
        }
        var (start, length) = _matches[index];
        SelectionStart = start;
        SelectionLength = length;
        ScrollTargetOffset = start;
        ScrollTargetToken++; // 自增触发编辑器滚动
        MatchSummaryText = $"第 {index + 1} / {_matches.Count} 处";
    }

    /// <summary>替换当前匹配（单处）：改文 → 批注偏移重映射落库 → 匹配缓存重建。</summary>
    [RelayCommand]
    public async Task ReplaceCurrentAsync()
    {
        if (!HasCurrentChapter || _matchRegex is null || _matches.Count == 0)
        {
            return;
        }
        if (_matchIndex < 0 || _matchIndex >= _matches.Count)
        {
            FindNext(); // 未定位过：先定位到第一个匹配
            if (_matchIndex < 0)
            {
                return;
            }
        }
        var (start, length) = _matches[_matchIndex];
        var newBody = BodyText.Remove(start, length).Insert(start, ReplaceText);
        await ApplyBodyRewriteAsync(newBody, $"已替换 1 处。");
    }

    /// <summary>
    /// 全部替换（单一撤销单元）：整文一次替换（编辑器文档单次 Replace = 单一撤销步），
    /// 批注偏移按净增量重映射并全量落库；提及重扫由保存广播（ChapterSavedMessage）驱动下游模块。
    /// </summary>
    [RelayCommand]
    public async Task ReplaceAllAsync()
    {
        if (!HasCurrentChapter || _matchRegex is null || _matches.Count == 0)
        {
            _shell?.ShowToast("没有可替换的匹配项。", ToastLevel.Warning);
            return;
        }
        var count = _matches.Count;
        // 逐段拼接新正文（匹配评估器插入字面替换值，避免 $ 组引用语义误伤）
        var builder = new StringBuilder(BodyText.Length);
        var position = 0;
        foreach (var (start, length) in _matches)
        {
            builder.Append(BodyText, position, start - position);
            builder.Append(ReplaceText);
            position = start + length;
        }
        builder.Append(BodyText, position, BodyText.Length - position);
        await ApplyBodyRewriteAsync(builder.ToString(), $"已替换 {count} 处。");
    }

    /// <summary>替换共用落地：程序性改文（单一撤销单元）→ 批注重映射落库 → 匹配重建 → 提示。</summary>
    private async Task ApplyBodyRewriteAsync(string newBody, string toastText)
    {
        var oldBody = BodyText;
        LoadBodyProgrammatically(newBody); // 护栏赋值；编辑器整体替换为单一 Replace（单一撤销单元）
        // 程序性改文视为编辑：推进保存环（5s 防抖自动落盘，带增量）
        SavePhase = SavePhase.Dirty;
        _autoSave.NotifyContentChanged();
        _wordCountTimer.Stop();
        _wordCountTimer.Start();

        // 批注偏移重映射（简化净增量；等长改写时增量为空 → 批注不动，扫描端兜底）
        var deltas = ComputeSimpleDeltas(oldBody, newBody);
        if (deltas.Count > 0)
        {
            RemapAnnotationsLocally(deltas);
            try
            {
                // 全量同步批注（SaveAnnotationsAsync 按 Id upsert，偏移已平移）
                await _documents.SaveAnnotationsAsync(CurrentChapterId, _annotationSource.ToList(), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.Error("WritingDesk", "替换后批注偏移落库失败", ex); // 批注落库失败不阻断替换，锚点失配由降级标记兜底
            }
        }

        RebuildMatches();
        _shell?.ShowToast(toastText);
    }

    /// <summary>按净增量平移本机批注偏移（简化 v1：Position 前的锚点不动，其后的整体平移）。</summary>
    private void RemapAnnotationsLocally(IReadOnlyList<OffsetDelta> deltas)
    {
        var list = new List<AnnotationDto>(_annotationSource.Count);
        foreach (var dto in _annotationSource)
        {
            var start = dto.StartOffset;
            var end = dto.EndOffset;
            foreach (var delta in deltas)
            {
                if (start >= delta.Position)
                {
                    start += delta.Delta;
                    end += delta.Delta;
                }
            }
            // 钳制到正文边界；越界（区间被删除）按降级标记处理，内容绝不删除（AD-038）
            if (start < 0 || end >= BodyText.Length || start > end)
            {
                list.Add(dto with { Degraded = true, StartOffset = Math.Max(0, Math.Min(start, BodyText.Length - 1)), EndOffset = Math.Max(0, Math.Min(end, BodyText.Length - 1)) });
            }
            else
            {
                list.Add(dto with { StartOffset = start, EndOffset = end });
            }
        }
        _annotationSource.Clear();
        _annotationSource.AddRange(list);
        RefilterAnnotations();
    }

    // ============ 批注面板（E-10 真实数据） ============

    /// <summary>刷新本章批注（GetAnnotationsAsync，按 start_offset 升序由数据层保证；面板刷新按钮共用）。</summary>
    [RelayCommand]
    public async Task RefreshAnnotationsAsync()
    {
        try
        {
            var list = await _documents.GetAnnotationsAsync(CurrentChapterId, CancellationToken.None);
            _annotationSource.Clear();
            _annotationSource.AddRange(list);
            RefilterAnnotations();
            _log.Info("WritingDesk", $"章节 #{CurrentChapterId} 批注刷新：{list.Count} 条");
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", "读取批注失败", ex); // 批注读取失败不阻断正文编辑
        }
    }

    /// <summary>按筛选条件重建批注卡片列表与标题计数。</summary>
    private void RefilterAnnotations()
    {
        var filtered = AnnotationFilterIndex switch
        {
            1 => _annotationSource.Where(a => a.Status == AnchorStatus.Open),   // 未解决
            2 => _annotationSource.Where(a => a.Status == AnchorStatus.Resolved), // 已解决
            _ => _annotationSource, // 全部
        };
        Annotations.Clear();
        foreach (var dto in filtered)
        {
            Annotations.Add(new AnnotationItemViewModel(dto));
        }
        AnnotationHeaderText = $"批注({_annotationSource.Count})";
    }

    /// <summary>添加批注（Ctrl+Alt+M / 操作条）：需先选中正文；类型+内容在对话框内确认。</summary>
    [RelayCommand]
    public async Task AddAnnotationAsync()
    {
        if (!HasCurrentChapter)
        {
            _shell?.ShowToast("请先选择章节。", ToastLevel.Warning);
            return;
        }
        if (SelectionLength <= 0)
        {
            _shell?.ShowToast("请先在正文中选中要批注的文字。", ToastLevel.Warning); // ＋新增批注前置（02_Annotation §5.1）
            return;
        }
        var selected = SafeSubstring(BodyText, SelectionStart, SelectionLength);
        var result = _dialogs.ShowAnnotationDialog(AnnotationKind.Comment, selected);
        if (!result.Confirmed)
        {
            return;
        }
        var start = SelectionStart;
        var end = SelectionStart + SelectionLength - 1; // EndOffset 含终点（表 CHECK ≥Start）
        var before = SafeSubstring(BodyText, Math.Max(0, start - 50), Math.Min(50, start));   // 前文快照 ±50 字符
        var afterStart = end + 1;
        var after = SafeSubstring(BodyText, afterStart, Math.Min(50, BodyText.Length - afterStart)); // 后文快照
        var dto = new AnnotationDto(
            0, CurrentChapterId, start, end, selected, result.Note, result.Kind,
            AnchorStatus.Open, false, before, after, DateTime.UtcNow, DateTime.UtcNow);
        try
        {
            _annotationSource.Add(dto);
            // 全量同步落库（SaveAnnotationsAsync 回填主键；锚点五要素齐备，AD-048/056）
            var saved = await _documents.SaveAnnotationsAsync(CurrentChapterId, _annotationSource.ToList(), CancellationToken.None);
            _annotationSource.Clear();
            _annotationSource.AddRange(saved);
            RefilterAnnotations();
            _shell?.ShowToast("已添加批注。");
            _log.Info("WritingDesk", $"新增批注（章 #{CurrentChapterId}，偏移 {start}–{end}，{result.Kind}）");
        }
        catch (MojingException ex)
        {
            _annotationSource.RemoveAt(_annotationSource.Count - 1); // 落库失败：移除本地暂挂项
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _annotationSource.RemoveAt(_annotationSource.Count - 1);
            _shell?.ShowToast("保存批注失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "保存批注失败", ex);
        }
    }

    /// <summary>跳转批注（滚动 + 选区高亮）；失配批注 → 直接打开修复面板（02_Annotation §5.1 点击行为）。</summary>
    [RelayCommand]
    public async Task JumpToAnnotationAsync(object? parameter)
    {
        if (parameter is not AnnotationItemViewModel item || !HasCurrentChapter)
        {
            return;
        }
        if (item.IsDegraded)
        {
            await OpenAnnotationRepairAsync(item); // 失配批注点击 = 进入修复流程（Modules/02 §4）
            return;
        }
        SelectionStart = item.StartOffset;
        SelectionLength = item.Length;
        ScrollTargetOffset = item.StartOffset;
        ScrollTargetToken++; // 滚动到目标行
    }

    /// <summary>
    /// 外部跳转定位入口（全局搜索等跨页调用方在目标章装载完成后调用）：
    /// 设置选区并把目标行滚动进视口（length=0 时仅落光标）。偏移口径 UTF-16 char 0 域（AD-007）。
    /// </summary>
    /// <param name="offset">目标起点偏移（越界自动钳制）。</param>
    /// <param name="length">选区长度（0 = 仅定位光标）。</param>
    public void LocateOffset(int offset, int length)
    {
        if (!HasCurrentChapter)
        {
            return;
        }
        var clamped = Math.Clamp(offset, 0, BodyText.Length);
        SelectionStart = clamped;
        SelectionLength = Math.Clamp(length, 0, Math.Max(0, BodyText.Length - clamped));
        ScrollTargetOffset = clamped;
        ScrollTargetToken++; // 自增触发编辑器滚动（同一偏移重复跳转也生效）
    }

    /// <summary>标记已解决 / 恢复未解决（全量落库，写 updated_at）。</summary>
    [RelayCommand]
    public async Task ToggleAnnotationResolvedAsync(object? parameter)
    {
        if (parameter is not AnnotationItemViewModel item || !HasCurrentChapter)
        {
            return;
        }
        var target = _annotationSource.FirstOrDefault(a => a.Id == item.Id);
        if (target is null)
        {
            return;
        }
        var updated = target with
        {
            Status = target.Status == AnchorStatus.Resolved ? AnchorStatus.Open : AnchorStatus.Resolved,
            UpdatedAtUtc = DateTime.UtcNow, // 状态动作刷新 updated_at（02_Annotation §5.1）
        };
        var index = _annotationSource.IndexOf(target);
        _annotationSource[index] = updated;
        try
        {
            var saved = await _documents.SaveAnnotationsAsync(CurrentChapterId, _annotationSource.ToList(), CancellationToken.None);
            _annotationSource.Clear();
            _annotationSource.AddRange(saved);
            RefilterAnnotations();
        }
        catch (MojingException ex)
        {
            _annotationSource[index] = target; // 落库失败回滚本地状态
            RefilterAnnotations();
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _annotationSource[index] = target;
            RefilterAnnotations();
            _shell?.ShowToast("更新批注状态失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "更新批注状态失败", ex);
        }
    }

    // ============ 批注五级修复面板（Modules/02 §4，AD-038/056） ============
    //
    // 交互红线：候选收集纯计算绝不写库；绑定偏移一律由用户在面板点选候选后确认（BindAsync），
    // 禁止任何自动选位/自动绑定路径（AD-056）；无候选时仅提示，不自动落任何偏移。

    /// <summary>修复面板是否打开（模态覆盖层，640px，Modules/02 §4）。</summary>
    [ObservableProperty]
    private bool _isRepairOpen;

    /// <summary>修复面板标题（"修复批注 n/m"）。</summary>
    [ObservableProperty]
    private string _repairHeaderText = "";

    /// <summary>修复中批注内容（完整展示）。</summary>
    [ObservableProperty]
    private string _repairNoteText = "";

    /// <summary>修复中批注原文选区（引号包裹）。</summary>
    [ObservableProperty]
    private string _repairSelectedTextDisplay = "";

    /// <summary>修复中批注原偏移描述。</summary>
    [ObservableProperty]
    private string _repairPositionText = "";

    /// <summary>候选列表（置信度降序，服务保证；点选即选中）。</summary>
    [ObservableProperty]
    private ObservableCollection<RepairCandidateVm> _repairCandidates = new();

    /// <summary>当前选中的候选（绑定操作对象）。</summary>
    [ObservableProperty]
    private RepairCandidateVm? _selectedRepairCandidate;

    /// <summary>候选区提示文本（无候选/收集失败时呈现，Modules/02 §4"未找到任何候选位置"）。</summary>
    [ObservableProperty]
    private string _repairEmptyText = "";

    /// <summary>候选收集进行中（全文扫描后台任务，面板呈现加载态）。</summary>
    [ObservableProperty]
    private bool _isRepairLoading;

    /// <summary>修复操作进行中（绑定/标记失效落库期间防重入）。</summary>
    private bool _isRepairBusy;

    /// <summary>当前修复失配批注队列（本章 degraded 批注按位置序）。</summary>
    private List<AnnotationDto> _repairQueue = new();

    /// <summary>队列当前序号（-1 = 未定位）。</summary>
    private int _repairIndex = -1;

    /// <summary>
    /// 打开修复面板（批注卡片"尝试修复"按钮 / 失配卡片跳转共用入口）：
    /// 队列 = 本章全部 degraded 批注（按 start_offset 升序），从被点击项开始逐条处理（Modules/02 §4 逐条流程）。
    /// </summary>
    [RelayCommand]
    public async Task OpenAnnotationRepairAsync(object? parameter)
    {
        if (parameter is not AnnotationItemViewModel item || !HasCurrentChapter)
        {
            return;
        }
        if (_isRepairBusy)
        {
            return; // 上一条修复操作落库中：忽略重复触发
        }
        _repairQueue = _annotationSource.Where(a => a.Degraded).ToList();
        if (_repairQueue.Count == 0)
        {
            _shell?.ShowToast("本章没有位置失效的批注。", ToastLevel.Info);
            return;
        }
        _repairIndex = Math.Max(0, _repairQueue.FindIndex(a => a.Id == item.Id));
        IsRepairOpen = true;
        await LoadCurrentRepairAsync();
    }

    /// <summary>关闭修复面板（已确认的逐条已落库；未处理项保持 degraded=1，下次进入可再修，Modules/02 §4）。</summary>
    [RelayCommand]
    public void CloseRepair()
    {
        IsRepairOpen = false;
        _repairQueue.Clear();
        _repairIndex = -1;
    }

    /// <summary>上一条（队列内导航，Modules/02 §4 «上一条»）。</summary>
    [RelayCommand]
    private async Task RepairPrevAsync()
    {
        if (_isRepairBusy || _repairQueue.Count == 0)
        {
            return;
        }
        _repairIndex = Math.Max(0, _repairIndex - 1);
        await LoadCurrentRepairAsync();
    }

    /// <summary>下一条（队列内导航，Modules/02 §4 «下一条»）。</summary>
    [RelayCommand]
    private async Task RepairNextAsync()
    {
        if (_isRepairBusy || _repairQueue.Count == 0)
        {
            return;
        }
        _repairIndex = Math.Min(_repairQueue.Count - 1, _repairIndex + 1);
        await LoadCurrentRepairAsync();
    }

    /// <summary>装载当前失配批注并收集候选（FindCandidatesAsync 纯计算；结果只呈现，绝不自动绑定）。</summary>
    private async Task LoadCurrentRepairAsync()
    {
        if (_repairQueue.Count == 0 || _repairIndex < 0 || _repairIndex >= _repairQueue.Count)
        {
            CloseRepair();
            return;
        }
        var dto = _repairQueue[_repairIndex];
        RepairHeaderText = $"修复批注 {_repairIndex + 1}/{_repairQueue.Count}";
        RepairNoteText = dto.NoteText;
        RepairSelectedTextDisplay = string.IsNullOrEmpty(dto.SelectedText)
            ? "（无选区快照）"
            : $"“{(dto.SelectedText.Length > 60 ? dto.SelectedText[..60] + "…" : dto.SelectedText)}”";
        RepairPositionText = $"原偏移 {dto.StartOffset}–{dto.EndOffset}";
        SelectedRepairCandidate = null;
        RepairCandidates.Clear();
        RepairEmptyText = "";
        IsRepairLoading = true;
        try
        {
            var candidates = await _repair.FindCandidatesAsync(dto.Id, CancellationToken.None);
            foreach (var candidate in candidates)
            {
                RepairCandidates.Add(new RepairCandidateVm(candidate));
            }
            RepairEmptyText = candidates.Count == 0
                ? "未找到任何候选位置：可跳过本条、标记失效，或修改正文后重试。"
                : "";
            _log.Info("WritingDesk", $"批注 #{dto.Id} 修复候选：{candidates.Count} 条");
        }
        catch (MojingException ex)
        {
            RepairEmptyText = $"候选收集失败：{ex.UserMessage}";
        }
        catch (Exception ex)
        {
            RepairEmptyText = "候选收集失败，请查看日志后重试。";
            _log.Error("WritingDesk", $"批注 #{dto.Id} 修复候选收集异常", ex);
        }
        finally
        {
            IsRepairLoading = false;
        }
    }

    /// <summary>绑定此候选（人工点选后确认写回）：BindAsync 落库 → 刷新批注 → 进入下一条（AD-056 人工确认口径）。</summary>
    [RelayCommand]
    public async Task BindRepairCandidateAsync()
    {
        if (_isRepairBusy || !HasCurrentChapter
            || SelectedRepairCandidate is not { } candidate
            || _repairIndex < 0 || _repairIndex >= _repairQueue.Count)
        {
            return;
        }
        var annotation = _repairQueue[_repairIndex];
        _isRepairBusy = true;
        try
        {
            // 偏移合法性由服务端校验（0 ≤ start ≤ end ≤ 正文长度且不跨代理对）；此处仅传用户点选的候选值
            await _repair.BindAsync(annotation.Id, candidate.StartOffset, candidate.EndOffset, CancellationToken.None);
            await AfterRepairActionAsync(
                $"已重新绑定批注：第 {candidate.StartOffset}–{candidate.EndOffset} 字（{candidate.SourceText}）。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("绑定候选失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", $"批注 #{annotation.Id} 绑定候选失败", ex);
        }
        finally
        {
            _isRepairBusy = false;
        }
    }

    /// <summary>跳过本条：保持 degraded=1 不处理，进入下一条（列表不丢失，可稍后再修，Modules/02 §4）。</summary>
    [RelayCommand]
    public void SkipRepair()
    {
        if (_isRepairBusy || _repairQueue.Count == 0)
        {
            return;
        }
        _repairIndex++; // 当前条保留在队列原位（仍 degraded），导航顺延
        if (_repairIndex >= _repairQueue.Count)
        {
            CloseRepair();
            _shell?.ShowToast("失配批注已处理完毕（跳过项保持失效，可稍后再修）。");
            return;
        }
        _ = LoadCurrentRepairAsync();
    }

    /// <summary>标记失效：MarkLostAsync → degraded=1（内容与快照完整保留，随时可重新修复，Modules/02 §4）。</summary>
    [RelayCommand]
    public async Task MarkRepairLostAsync()
    {
        if (_isRepairBusy || !HasCurrentChapter || _repairIndex < 0 || _repairIndex >= _repairQueue.Count)
        {
            return;
        }
        var annotation = _repairQueue[_repairIndex];
        _isRepairBusy = true;
        try
        {
            await _repair.MarkLostAsync(annotation.Id, CancellationToken.None);
            await AfterRepairActionAsync("已标记失效：批注内容完整保留，可随时重新修复。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("标记失效失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", $"批注 #{annotation.Id} 标记失效失败", ex);
        }
        finally
        {
            _isRepairBusy = false;
        }
    }

    /// <summary>
    /// 修复动作后置：刷新批注数据 → 重建失配队列（绑定/标记失效的当前项已离开队列，下一条同位承接）→
    /// 队列清空则收尾关面板，否则装载下一条。
    /// </summary>
    private async Task AfterRepairActionAsync(string toast)
    {
        _shell?.ShowToast(toast);
        await RefreshAnnotationsAsync();
        _repairQueue = _annotationSource.Where(a => a.Degraded).ToList();
        if (_repairQueue.Count == 0)
        {
            CloseRepair();
            _shell?.ShowToast("本章失配批注已全部处理。");
            return;
        }
        _repairIndex = Math.Clamp(_repairIndex, 0, _repairQueue.Count - 1);
        await LoadCurrentRepairAsync();
    }

    /// <summary>选中候选变化 → 绑定按钮可用性（无候选/未点选时禁用，禁止默认绑定）。</summary>
    partial void OnSelectedRepairCandidateChanged(RepairCandidateVm? value)
        => BindRepairCandidateCommand.NotifyCanExecuteChanged();

    /// <summary>安全子串（越界钳制；正文快照/选区读取共用）。</summary>
    private static string SafeSubstring(string text, int start, int length)
    {
        if (start < 0)
        {
            start = 0;
        }
        if (start >= text.Length || length <= 0)
        {
            return string.Empty;
        }
        length = Math.Min(length, text.Length - start);
        return text.Substring(start, length);
    }

    // ============ 沉浸模式（E-06，F11） ============

    /// <summary>F11 切换沉浸模式。</summary>
    [RelayCommand]
    public void ToggleImmersive()
    {
        if (IsImmersive)
        {
            ExitImmersive();
        }
        else
        {
            EnterImmersive();
        }
    }

    /// <summary>
    /// 进入沉浸：整窗切换"深夜书房"覆盖层（视图层以 Popup 覆盖页呈现，替代旧"逐控件隐藏"方案）+
    /// 打字机滚动 + 版心 720px + 字号自动 +1；不重建文档、不触碰光标与选区与自动保存计时
    /// （Modules/01 §6 不丢状态承诺）。字号/页宽为视觉层临时变化，退出即恢复，不落偏好。
    /// </summary>
    private void EnterImmersive()
    {
        _preImmersiveTypewriter = TypewriterScroll;
        TypewriterScroll = true;                       // 打字机滚动：光标行保持视口中线
        _immersiveRestoreFontSize = EditorFontSizePx;  // 记录基准字号（退出恢复）
        _immersiveRestorePageWidth = EditorPageWidth;  // 记录基准页宽（退出恢复）
        EditorFontSizePx = Math.Min(_immersiveRestoreFontSize + 1, 40); // 深夜书房：字号自动 +1（40 = 字号合法域上限）
        EditorPageWidth = 720;                         // 沉浸版心居中 720px（UI/UX 重构·写作台批次规格）
        IsImmersive = true;
        UpdatePanelWidths();
        _shell?.ShowToast("已进入沉浸模式（F11/Esc 退出）。"); // AD-029 进出各提示一次
    }

    /// <summary>退出沉浸：恢复面板、字号、页宽与打字机滚动原设置。</summary>
    private void ExitImmersive()
    {
        TypewriterScroll = _preImmersiveTypewriter;
        EditorFontSizePx = _immersiveRestoreFontSize;
        EditorPageWidth = _immersiveRestorePageWidth;
        IsImmersive = false;
        UpdatePanelWidths();
        _shell?.ShowToast("已退出沉浸模式。");
    }

    /// <summary>面板宽度重算（沉浸临时隐藏不写记忆，退出即恢复 Modules/01 §6）。
    /// 左栏 240 默认（230~280 拖拽）、右栏 300 默认（300~340 拖拽）——UI/UX 重构·写作台批次限幅。</summary>
    private void UpdatePanelWidths()
    {
        LeftPanelWidth = IsImmersive || _leftCollapsed ? new GridLength(0) : new GridLength(_leftWidth);
        RightPanelWidth = IsImmersive || RightPanelCollapsed ? new GridLength(0) : new GridLength(_rightWidth);
    }

    /// <summary>折叠/展开左面板。</summary>
    [RelayCommand]
    public void ToggleLeftPanel()
    {
        _leftCollapsed = !_leftCollapsed;
        UpdatePanelWidths();
    }

    /// <summary>右面板是否展开可见（分隔条与面板容器的显隐依据；沉浸/折叠均为 false）。</summary>
    public bool IsRightPanelOpen => !IsImmersive && !RightPanelCollapsed;

    /// <summary>折叠态联动：重算宽度 + 通知显隐 + 持久化（启动回填期间抑制写库）。</summary>
    partial void OnRightPanelCollapsedChanged(bool value)
    {
        UpdatePanelWidths();
        OnPropertyChanged(nameof(IsRightPanelOpen));
        if (!_suppressPanelWrite)
        {
            _ = WriteRightPanelPrefAsync("ui.right_collapsed", value ? "true" : "false");
        }
    }

    /// <summary>折叠/展开右面板（批注面板；折叠态写 ui.right_collapsed，启动恢复）。</summary>
    [RelayCommand]
    public void ToggleRightPanel()
    {
        RightPanelCollapsed = !RightPanelCollapsed;
    }

    // ---- 左栏拖宽手势（视图分隔条 Mouse 事件转发；宽度写 ui.left_width，范围 230~280，写作台批次限幅） ----

    /// <summary>左栏拖宽开始（视图捕获鼠标时调用，记录锚点与起始宽度）。</summary>
    public void BeginLeftPanelResize(double anchorX)
    {
        _leftResizeAnchorX = anchorX;
        _leftResizeStartWidth = _leftWidth;
    }

    /// <summary>左栏拖宽进行（分隔条向右拖 = 变宽）；实时更新宽度，不落库。</summary>
    public void DragLeftPanelResize(double currentX)
    {
        var width = Math.Clamp(_leftResizeStartWidth + (currentX - _leftResizeAnchorX), 230, 280);
        if (Math.Abs(width - _leftWidth) >= 1)
        {
            _leftWidth = width;
            UpdatePanelWidths();
        }
    }

    /// <summary>左栏拖宽结束（释放鼠标：宽度写 ui.left_width，启动恢复）。</summary>
    public void EndLeftPanelResize() => _ = WriteRightPanelPrefAsync("ui.left_width", ((int)Math.Round(_leftWidth)).ToString());

    // ---- 右栏拖宽手势（视图分隔条 Mouse 事件转发；宽度写 ui.right_width，范围 300~340，写作台批次限幅） ----

    /// <summary>拖宽开始（视图捕获鼠标时调用，记录锚点与起始宽度）。</summary>
    public void BeginRightPanelResize(double anchorX)
    {
        _rightResizeAnchorX = anchorX;
        _rightResizeStartWidth = _rightWidth;
    }

    /// <summary>拖宽进行（分隔条向左拖 = 变宽）；实时更新宽度，不落库。</summary>
    public void DragRightPanelResize(double currentX)
    {
        var width = Math.Clamp(_rightResizeStartWidth + (_rightResizeAnchorX - currentX), 300, 340);
        if (Math.Abs(width - _rightWidth) >= 1)
        {
            _rightWidth = width;
            UpdatePanelWidths();
        }
    }

    /// <summary>拖宽结束（释放鼠标：宽度写 ui.right_width，启动恢复）。</summary>
    public void EndRightPanelResize() => _ = WriteRightPanelPrefAsync("ui.right_width", ((int)Math.Round(_rightWidth)).ToString());

    /// <summary>读取左右栏宽度/折叠偏好（默认 240+300/展开；越界/缺省静默回默认——写作台批次限幅校准）。</summary>
    private async Task ApplyRightPanelPreferenceAsync()
    {
        _suppressPanelWrite = true;
        try
        {
            var leftWidthRaw = await _preferences.GetAsync("ui.left_width", CancellationToken.None);
            if (double.TryParse(leftWidthRaw, out var leftWidth) && leftWidth >= 230 && leftWidth <= 280)
            {
                _leftWidth = leftWidth;
            }
            var widthRaw = await _preferences.GetAsync("ui.right_width", CancellationToken.None);
            if (double.TryParse(widthRaw, out var width) && width >= 300 && width <= 340)
            {
                _rightWidth = width;
            }
            var collapsedRaw = await _preferences.GetAsync("ui.right_collapsed", CancellationToken.None);
            RightPanelCollapsed = string.Equals(collapsedRaw, "true", StringComparison.OrdinalIgnoreCase);
            UpdatePanelWidths();
        }
        catch (Exception ex)
        {
            _log.Warn("WritingDesk", "读取面板布局偏好失败，沿用默认 240px/300px/展开", ex); // 布局偏好读取失败不阻断装载
        }
        finally
        {
            _suppressPanelWrite = false;
        }
    }

    /// <summary>读取沉浸模式呈现开关（immersive.showTitle / immersive.showWordCount，缺省 true；失败静默回默认）。</summary>
    private async Task ReadImmersivePreferenceAsync()
    {
        try
        {
            var showTitleRaw = await _preferences.GetAsync("immersive.showTitle", CancellationToken.None);
            if (bool.TryParse(showTitleRaw, out var showTitle))
            {
                ImmersiveShowTitle = showTitle;
            }
            var showCountRaw = await _preferences.GetAsync("immersive.showWordCount", CancellationToken.None);
            if (bool.TryParse(showCountRaw, out var showCount))
            {
                ImmersiveShowWordCount = showCount;
            }
        }
        catch (Exception ex)
        {
            _log.Warn("WritingDesk", "读取沉浸模式呈现开关失败，沿用默认（标题/字数均显示）", ex);
        }
    }

    /// <summary>写右面板布局偏好（静默降级：布局记忆属体验优化，失败仅日志不打断写作流）。</summary>
    private async Task WriteRightPanelPrefAsync(string key, string value)
    {
        try
        {
            await _preferences.SetAsync(key, value, CancellationToken.None);
        }
        catch (MojingException ex)
        {
            _log.Warn("WritingDesk", $"写入面板偏好 {key} 失败：{ex.UserMessage}"); // 未打开项目/库只读时静默
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", $"写入面板偏好 {key} 失败", ex);
        }
    }

    // ============ 导航入口 ============

    /// <summary>
    /// 打开版本历史（写作台工具条）：批次 6 改为【写作台内嵌覆盖层】承载——
    /// 混合宿主下旧壳（MainWindow）不可见，壳层页面切换会"打开成功但看不见"（v0.6.1 实机缺陷）；
    /// --legacy 旧壳路径仍保留在 VersionHistoryViewModel.NavigateBack 的壳层导航回调里。
    /// </summary>
    [RelayCommand]
    public void ShowVersionHistory()
    {
        if (!HasCurrentChapter || CurrentChapterId <= 0)
        {
            _shell?.ShowToast("请先在写作台选择章节，再查看版本历史。", ToastLevel.Warning);
            return;
        }
        if (_historyVm is null)
        {
            return; // 组装根未回填（理论不可达；防御）
        }
        IsVersionHistoryOpen = true;
        _ = _historyVm.LoadForChapterAsync(CurrentChapterId, CurrentChapterTitle);
        _log.Info("WritingDesk", $"进入版本历史（写作台内嵌）：章节 #{CurrentChapterId}");
    }

    /// <summary>
    /// 未打开项目/空态时的"去工作台"引导（页面初始态，AD-044）。
    /// v0.6.4 反馈修正：混合宿主下壳层页面切换不可见（HostWindow 不消费 SelectedNav），
    /// 由 HostWindow 回填 <see cref="GoWorkbenchRequested"/> 走路由级切层；--legacy 旧壳回退壳层导航。
    /// </summary>
    [RelayCommand]
    public void GoWorkbench()
    {
        if (GoWorkbenchRequested?.Invoke() == true)
        {
            return; // 混合宿主已处理（切回 React 工作台层）
        }
        _shell?.OpenWorkbench();
    }

    /// <summary>去工作台的外部承接（HostWindow 构造期回填：切 React 层并反向通知路由；返回 true=已处理）。</summary>
    public Func<bool>? GoWorkbenchRequested { get; set; }

    /// <summary>状态文本映射（章节状态 → 中文，UX/01 章节状态口径）。</summary>
    public static string MapStatusText(ChapterStatus? status) => status switch
    {
        ChapterStatus.Draft => "草稿",
        ChapterStatus.Writing => "写作中",
        ChapterStatus.Completed => "已完成",
        ChapterStatus.Locked => "锁定",
        _ => "—",
    };

    /// <summary>TreeNodes 集合变化不监听（过滤重建时整体替换），预留空实现避免分析器告警。</summary>
    partial void OnTreeNodesChanged(ObservableCollection<ChapterTreeNodeViewModel> value)
    {
        // 可见树整体重建由 ApplyTreeFilter 负责；此处无联动需求
    }

    // ============ 素材抽屉（M3 E-12，右面板"素材"页签，Modules/03 §9） ============

    /// <summary>右辅助面板页签索引（0=批注 1=素材 2=人物；A03 拆分页签，素材抽屉为第 3 辅助面板的 v1 承载）。</summary>
    [ObservableProperty]
    private int _rightPanelTab;

    /// <summary>设定库速查面板（右面板"人物"页签内容；组装根回填，Agent06 M4 Modules/04 §8.2 入口 B）。</summary>
    public EntryQuickPanelViewModel? EntryPanel { get; private set; }

    /// <summary>组装根回填速查面板并注入本页上下文（当前章 id/标题监听）。</summary>
    public void AttachEntryPanel(EntryQuickPanelViewModel panel)
    {
        EntryPanel = panel;
        panel.AttachOwner(this);
        OnPropertyChanged(nameof(EntryPanel));
    }

    /// <summary>切换右辅助面板页签（0=批注 1=素材 2=人物；XAML 页签条按钮入口）。</summary>
    [RelayCommand]
    private void SwitchRightPanelTab(object? parameter)
    {
        if (int.TryParse(parameter as string, out var index) && index >= 0 && index <= 2)
        {
            RightPanelTab = index;
        }
    }

    /// <summary>抽屉搜索词（material_fts + 摘录 LIKE；300ms 防抖）。</summary>
    [ObservableProperty]
    private string _drawerSearchText = "";

    /// <summary>抽屉搜索词变化 → 重启防抖（Modules/03 §9 搜索防抖）。</summary>
    partial void OnDrawerSearchTextChanged(string value)
    {
        _drawerSearchTimer.Stop();
        _drawerSearchTimer.Start();
    }

    /// <summary>抽屉结果列表（摘录组在前、素材组在后，AD-040；各 20 条上限）。</summary>
    [ObservableProperty]
    private ObservableCollection<DrawerResultItemViewModel> _drawerResults = new();

    /// <summary>抽屉当前选中项（单击 = 选中并底部预览，Modules/03 §9）。</summary>
    [ObservableProperty]
    private DrawerResultItemViewModel? _selectedDrawerResult;

    /// <summary>抽屉选中变化 → 刷新底部预览。</summary>
    partial void OnSelectedDrawerResultChanged(DrawerResultItemViewModel? value)
        => DrawerPreviewText = value?.PreviewText ?? "";

    /// <summary>抽屉底部预览文本（摘录全文 / 素材前 600 字摘要）。</summary>
    [ObservableProperty]
    private string _drawerPreviewText = "";

    /// <summary>溯源勾选（默认勾选：插入后留 MaterialRef 批注，AD-014；取消仅插文本）。</summary>
    [ObservableProperty]
    private bool _drawerTracingEnabled = true;

    /// <summary>抽屉空态文案（区分未检索与无结果，Modules/03 §10 抽屉空态）。</summary>
    [ObservableProperty]
    private string _drawerEmptyText = "输入关键词搜索素材与摘录。";

    /// <summary>
    /// 抽屉检索：摘录（title+content LIKE）组在前、素材（FTS）组在后（AD-040 优先级；收藏置顶由服务默认序保证）。
    /// </summary>
    private async Task SearchDrawerAsync()
    {
        if (!HasProject)
        {
            return; // 未打开项目：抽屉不发起查询（服务会拒绝未打开项目）
        }
        try
        {
            var keyword = string.IsNullOrWhiteSpace(DrawerSearchText) ? "" : DrawerSearchText.Trim();
            var excerptList = await _excerpts.ListAsync(
                new ExcerptQuery(keyword.Length == 0 ? null : keyword, null, null, null, 0, 20), CancellationToken.None);
            var materialList = await _materials.SearchAsync(keyword, null, 20, CancellationToken.None);

            DrawerResults.Clear();
            foreach (var dto in excerptList) // 摘录组在前（AD-040 一等公民优先）
            {
                DrawerResults.Add(new DrawerResultItemViewModel(dto, null));
            }
            foreach (var dto in materialList) // 素材组在后
            {
                DrawerResults.Add(new DrawerResultItemViewModel(null, dto));
            }
            DrawerEmptyText = DrawerResults.Count == 0
                ? "无结果：换个关键词，或清空搜索词查看全部。"
                : string.Empty;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", "素材抽屉检索失败", ex);
        }
    }

    /// <summary>抽屉刷新按钮：立即重查（跳过防抖）。</summary>
    [RelayCommand]
    private Task RefreshDrawerAsync() => SearchDrawerAsync();

    /// <summary>
    /// 抽屉"插入正文"按钮 / 双击结果行入口：摘录整条插入（AD-040）；
    /// 素材全文插入 >2000 字先二次确认（Modules/03 §9 插入粒度）。
    /// </summary>
    [RelayCommand]
    public async Task InsertDrawerSelectionAsync()
    {
        if (SelectedDrawerResult is null)
        {
            _shell?.ShowToast("请先在结果列表选择要插入的摘录或素材。", ToastLevel.Warning);
            return;
        }
        try
        {
            if (SelectedDrawerResult.Excerpt is { } excerpt)
            {
                // 摘录整条插入（≤64KB 服务上限），无二次确认
                var payload = await _excerpts.BuildInsertPayloadAsync(excerpt.Id, CancellationToken.None);
                await InsertPayloadCoreAsync(payload, DrawerTracingEnabled);
            }
            else if (SelectedDrawerResult.Material is { } material)
            {
                if (material.ContentText.Length > 2000 &&
                    !_dialogs.Confirm("插入全文确认",
                        $"「{material.Title}」全文约 {material.ContentText.Length:N0} 字，将整体插入正文光标处。\n继续插入吗？", "插入"))
                {
                    return;
                }
                var payload = await _materials.BuildInsertPayloadAsync(material.Id, CancellationToken.None);
                await InsertPayloadCoreAsync(payload, DrawerTracingEnabled);
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 素材/摘录不存在等业务话术
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("插入失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("WritingDesk", "素材抽屉插入失败", ex);
        }
    }

    // ============ 素材/摘录插入正文（消息通道，Modules/03 §9.1 第 6 条） ============

    /// <summary>素材插入请求（素材中心"插入正文"按钮广播）：>2000 字确认已由发送方完成，直接插入。</summary>
    public void Receive(MaterialInsertRequestedMessage message) => _ = InsertMaterialByIdAsync(message.MaterialId);

    /// <summary>摘录插入请求（素材中心摘录卡片按钮广播）：摘录整条插入。</summary>
    public void Receive(ExcerptInsertRequestedMessage message) => _ = InsertExcerptByIdAsync(message.ExcerptId);

    /// <summary>按 Id 插入素材全文（消息通道入口）。</summary>
    private async Task InsertMaterialByIdAsync(long materialId)
    {
        try
        {
            var payload = await _materials.BuildInsertPayloadAsync(materialId, CancellationToken.None);
            await InsertPayloadCoreAsync(payload, tracing: false); // 素材中心通道不带溯源勾选，v1 仅插文本（抽屉通道可勾选溯源）
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", $"插入素材 #{materialId} 失败", ex);
        }
    }

    /// <summary>按 Id 插入摘录整条（消息通道入口）。</summary>
    private async Task InsertExcerptByIdAsync(long excerptId)
    {
        try
        {
            var payload = await _excerpts.BuildInsertPayloadAsync(excerptId, CancellationToken.None);
            await InsertPayloadCoreAsync(payload, tracing: false);
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("WritingDesk", $"插入摘录 #{excerptId} 失败", ex);
        }
    }

    /// <summary>
    /// 插入核心（Modules/03 §9.1 第 1/2 条精神）：光标处插入 = 一次 BodyText 设置，
    /// 仅在插入点追加文本、不清空不替换既有正文；编辑护栏触发脏态与自动保存环（AD-008）。
    /// 溯源开启时对插入区间落 kind=MaterialRef 批注（AD-014，note_text=TracingJson 快照）。
    /// </summary>
    /// <param name="payload">插入载荷（Text 已控制字符清洗，M0 §4.3）。</param>
    /// <param name="tracing">是否留 MaterialRef 溯源批注。</param>
    private async Task InsertPayloadCoreAsync(InsertPayload payload, bool tracing)
    {
        if (!HasCurrentChapter)
        {
            _shell?.ShowToast("请先在写作台选择章节，再插入素材。", ToastLevel.Warning);
            return;
        }
        if (IsEditorReadOnly)
        {
            _shell?.ShowToast("当前章节已锁定只读，无法插入素材。", ToastLevel.Warning);
            return;
        }
        if (string.IsNullOrEmpty(payload.Text))
        {
            _shell?.ShowToast("该素材没有可插入的文本。", ToastLevel.Warning);
            return;
        }

        // 光标定位插入：UTF-16 char 索引 0 基（AD-007）；BodyText 赋值触发脏态 + 5s 防抖保存环
        var insertAt = Math.Clamp(CaretOffset, 0, BodyText.Length);
        BodyText = BodyText.Insert(insertAt, payload.Text);
        CaretOffset = insertAt + payload.Text.Length; // 光标落到插入文本末尾，保证连续创作位置正确
        _log.Info("WritingDesk", $"插入素材文本：章 #{CurrentChapterId} 偏移 {insertAt}，{payload.Text.Length:N0} 字（来源：{payload.Title}）");

        if (tracing && !string.IsNullOrEmpty(payload.TracingJson))
        {
            await AddMaterialRefAnnotationAsync(insertAt, payload);
        }
        _shell?.ShowToast($"已插入「{payload.Title}」；未保存修改将按自动保存节奏落盘。");
    }

    /// <summary>
    /// 为刚插入的区间落 MaterialRef 溯源批注（AD-014）：锚点五要素齐备（选中快照截断 200 字防大文本入库），
    /// 走既有 SaveAnnotationsAsync 全量同步事务（与 AddAnnotationAsync 同链路）。
    /// </summary>
    private async Task AddMaterialRefAnnotationAsync(int insertAt, InsertPayload payload)
    {
        var end = insertAt + payload.Text.Length - 1; // EndOffset 含终点（表 CHECK ≥Start）
        var before = SafeSubstring(BodyText, Math.Max(0, insertAt - 50), Math.Min(50, insertAt)); // 前文快照 ±50 字符
        var afterStart = end + 1;
        var after = SafeSubstring(BodyText, afterStart, Math.Min(50, BodyText.Length - afterStart)); // 后文快照
        // 选中原文快照截断：素材全文插入可达 2MB，快照全量入库无修复增益（五级修复只需可回找片段）
        var snapshot = SafeSubstring(payload.Text, 0, 200);
        var dto = new AnnotationDto(
            0, CurrentChapterId, insertAt, end, snapshot, payload.TracingJson, AnnotationKind.MaterialRef,
            AnchorStatus.Open, false, before, after, DateTime.UtcNow, DateTime.UtcNow);
        try
        {
            _annotationSource.Add(dto);
            // 全量同步落库（SaveAnnotationsAsync 回填主键；与批注面板同一事务口径）
            var saved = await _documents.SaveAnnotationsAsync(CurrentChapterId, _annotationSource.ToList(), CancellationToken.None);
            _annotationSource.Clear();
            _annotationSource.AddRange(saved);
            RefilterAnnotations();
            _log.Info("WritingDesk", $"已留溯源批注（章 #{CurrentChapterId}，偏移 {insertAt}–{end}，MaterialRef）");
        }
        catch (Exception ex)
        {
            // 溯源批注失败不回滚已插入文本：移除本地暂挂项，正文照常进入自动保存环
            _annotationSource.RemoveAt(_annotationSource.Count - 1);
            _shell?.ShowToast("插入完成，但溯源批注写入失败（正文不受影响）。", ToastLevel.Warning);
            _log.Error("WritingDesk", "MaterialRef 溯源批注写入失败", ex);
        }
    }
}

/// <summary>
/// 素材抽屉结果行 VM：摘录或素材二选一承载（摘录组在前、素材组在后由集合装配顺序保证，AD-040）。
/// </summary>
public sealed class DrawerResultItemViewModel
{
    /// <param name="excerpt">摘录数据行（素材结果时为 null）。</param>
    /// <param name="material">素材数据行（摘录结果时为 null）。</param>
    public DrawerResultItemViewModel(ExcerptDto? excerpt, MaterialDto? material)
    {
        Excerpt = excerpt;
        Material = material;
    }

    /// <summary>摘录数据行（非摘录结果为 null）。</summary>
    public ExcerptDto? Excerpt { get; }

    /// <summary>素材数据行（非素材结果为 null）。</summary>
    public MaterialDto? Material { get; }

    /// <summary>种类徽标文本（摘录/素材，非颜色冗余）。</summary>
    public string KindText => Excerpt is not null ? "摘录" : "素材";

    /// <summary>显示标题（摘录标题 / 素材标题）。</summary>
    public string Title => Excerpt?.Title ?? Material?.Title ?? string.Empty;

    /// <summary>结果摘要（摘录取正文前 120 字；素材同口径）。</summary>
    public string Snippet
    {
        get
        {
            var text = (Excerpt?.ContentText ?? Material?.ContentText ?? string.Empty).ReplaceLineEndings(" ");
            return text.Length <= 120 ? text : text[..120] + "…";
        }
    }

    /// <summary>底部预览文本：摘录 = 整条全文（可完整阅读上下文）；素材 = 前 600 字摘要（全文插入有确认兜底）。</summary>
    public string PreviewText
    {
        get
        {
            if (Excerpt is { } excerpt)
            {
                return excerpt.ContentText;
            }
            var text = Material?.ContentText ?? string.Empty;
            return text.Length <= 600 ? text : text[..600] + "\n…（素材全文过长，仅预览前 600 字）";
        }
    }
}
