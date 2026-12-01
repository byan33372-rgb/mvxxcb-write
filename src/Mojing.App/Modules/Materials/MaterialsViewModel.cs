using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Materials;

/// <summary>
/// 素材列表行 VM：包装 MaterialDto 并派生展示字段（Modules/03 §2 列表行规格：
/// 标题 / 来源类型徽标 / 字数 / 收藏星标 / 导入时间；标签点列表暂不展示——SearchAsync 契约不含标签集）。
/// </summary>
public sealed partial class MaterialItemViewModel : ObservableObject
{
    private MaterialDto _dto; // 原始数据行（收藏切换/重命名后整体回填）

    /// <param name="dto">素材数据行。</param>
    public MaterialItemViewModel(MaterialDto dto) => _dto = dto;

    /// <summary>当前数据行（操作后重建用）。</summary>
    public MaterialDto Raw => _dto;

    /// <summary>数据刷新：服务操作成功后回填最新 DTO。</summary>
    public void Apply(MaterialDto dto)
    {
        _dto = dto;
        OnPropertyChanged(string.Empty); // 展示字段全部为派生属性，整体通知
    }

    /// <summary>素材主键。</summary>
    public long Id => _dto.Id;

    /// <summary>素材标题。</summary>
    public string Title => _dto.Title;

    /// <summary>来源类型文本（列表行徽标）。</summary>
    public string SourceTypeText => _dto.SourceType switch
    {
        SourceType.Txt => "TXT",
        SourceType.Epub => "EPUB",
        SourceType.Pdf => "PDF",
        SourceType.Html => "HTML",
        SourceType.Mhtml => "MHTML",
        SourceType.Clipboard => "剪贴板",
        _ => "手动",
    };

    /// <summary>字数文本（UTF-16 char 口径，AD-007）。</summary>
    public string CharCountText => $"{_dto.ContentText.Length:N0} 字";

    /// <summary>导入时间文本（本地时间展示；库内 ISO-8601 UTC，AD-004）。</summary>
    public string CreatedText => ParseUtc(_dto.CreatedAtUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>收藏标记（素材与摘录独立收藏，AD-048）。</summary>
    public bool Favorite => _dto.Favorite;

    /// <summary>收藏星标符号（实心/空心区分，非颜色冗余）。</summary>
    public string FavoriteGlyph => _dto.Favorite ? "★" : "☆";

    /// <summary>全文插入是否需要二次确认（Modules/03 §9：>2000 字全文插入给警告）。</summary>
    public bool NeedsFullInsertConfirm => _dto.ContentText.Length > 2000;

    /// <summary>ISO-8601 UTC 文本 → DateTime（容错历史数据：解析失败回落当前时间）。</summary>
    internal static DateTime ParseUtc(string iso)
        => DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.UtcNow;
}

/// <summary>
/// 摘录列表行 VM：包装 ExcerptDto 并派生展示字段（Modules/03 §8.2 摘录卡片规格）。
/// </summary>
public sealed class ExcerptItemViewModel
{
    /// <param name="dto">摘录数据行。</param>
    public ExcerptItemViewModel(ExcerptDto dto) => Dto = dto;

    /// <summary>原始数据行（打标/收藏/删除后由调用方重载列表重建）。</summary>
    public ExcerptDto Dto { get; }

    /// <summary>摘录主键。</summary>
    public long Id => Dto.Id;

    /// <summary>摘录标题（默认取选区首行 ≤20 字）。</summary>
    public string Title => Dto.Title;

    /// <summary>摘录正文摘要（3 行截断展示）。</summary>
    public string Snippet
    {
        get
        {
            var text = Dto.ContentText.ReplaceLineEndings(" ");
            return text.Length <= 120 ? text : text[..120] + "…";
        }
    }

    /// <summary>来源定位引用（position_ref，A05 定稿语法，用户不可改）。</summary>
    public string PositionRef => Dto.PositionRef;

    /// <summary>收藏星标符号。</summary>
    public string FavoriteGlyph => Dto.Favorite ? "★" : "☆";

    /// <summary>收藏标记。</summary>
    public bool Favorite => Dto.Favorite;

    /// <summary>标签文本（顿号连接；无标签显示占位）。</summary>
    public string TagsText => Dto.Tags.Count > 0 ? string.Join("、", Dto.Tags) : "未打标";
}

/// <summary>
/// 导入队列行 VM：包装 IMaterialImportService 队列项并派生六态展示（Modules/03 §3.1 状态机）。
/// 行内取消命令直接转发素材中心 VM 的 CancelQueueItemCommand 执行。
/// </summary>
public sealed partial class ImportQueueRowViewModel : ObservableObject
{
    private readonly MaterialsViewModel _owner; // 所属素材中心 VM（取消命令转发目标）

    /// <param name="owner">素材中心 VM。</param>
    /// <param name="item">队列项快照。</param>
    public ImportQueueRowViewModel(MaterialsViewModel owner, ImportQueueItem item)
    {
        _owner = owner;
        Item = item;
    }

    /// <summary>当前队列项快照（QueueChanged 事件到达时整体替换）。</summary>
    public ImportQueueItem Item { get; private set; }

    /// <summary>事件刷新：以最新快照替换并整体通知派生属性。</summary>
    public void Apply(ImportQueueItem item)
    {
        Item = item;
        OnPropertyChanged(string.Empty); // 行展示字段全部派生自 Item，整体通知一次
    }

    /// <summary>队列项主键。</summary>
    public long ItemId => Item.ItemId;

    /// <summary>显示名（文件名或"剪贴板"）。</summary>
    public string FileName => Item.FileName;

    /// <summary>状态中文文案（六态，Modules/03 §3.1；Duplicate 补充 sha256 相同口径话术）。</summary>
    public string StateText => Item.State switch
    {
        ImportQueueState.Queued => "排队中",
        ImportQueueState.Parsing => "解析中",
        ImportQueueState.Succeeded => "成功",
        ImportQueueState.Failed => "失败",
        ImportQueueState.Duplicate => "重复",
        ImportQueueState.Cancelled => "已取消",
        _ => Item.State.ToString(),
    };

    /// <summary>Duplicate 态补充话术（任务口径：显示"已存在（sha256 相同）"并提示可在素材列表查看）。</summary>
    public string DuplicateHint => Item.State == ImportQueueState.Duplicate
        ? "已存在（sha256 相同），默认跳过；可在素材列表查看原素材。"
        : string.Empty;

    /// <summary>结果/错误提示文本（失败=错误码话术，成功=落库摘要；空=无）。</summary>
    public string MessageText => Item.Message ?? string.Empty;

    /// <summary>进度 0~100（指纹→解析→落库分段上报）。</summary>
    public double Progress => Item.Progress;

    /// <summary>是否展示行内进度条（Modules/03 §10 加载态：队列进行中行内进度条）。</summary>
    public bool ShowProgress => Item.State == ImportQueueState.Parsing;

    /// <summary>是否可取消（仅 Queued/Parsing 允许，Modules/03 §3.1）。</summary>
    public bool CanCancel => Item.State is ImportQueueState.Queued or ImportQueueState.Parsing;

    /// <summary>状态枚举原值（XAML DataTrigger 按 StateText 值比较配色，此处备用）。</summary>
    public ImportQueueState State => Item.State;

    /// <summary>行内取消（转发素材中心 VM 执行 CancelAsync）。</summary>
    public System.Windows.Input.ICommand CancelCommand => _owner.CancelQueueItemCommand;
}

/// <summary>
/// 素材中心 VM（所属 Mojing.App/Modules/Materials，M3 素材资料中心页，Modules/03 全量）。
/// 职责：标签导航过滤、素材检索分页（FTS 300ms 防抖）、导入队列（QueueChanged 六态+进度+取消，
/// 页面 Unloaded 时退订防泄漏——A08 观察点）、素材详情（分页预览/来源/收藏/打标）、摘录操作、插入正文消息发送。
/// 边界：数据全部经 IMaterialService / IMaterialImportService / IMaterialExcerptService；弹窗经 IDialogService；
/// Toast 经壳层 MainWindowViewModel；禁止直连数据库与视图类型。
/// </summary>
public partial class MaterialsViewModel : ObservableObject
{
    /// <summary>素材搜索防抖时长（Modules/03 §2：搜索框即时触发 300ms 防抖）。</summary>
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>列表分页大小（SearchAsync limit；"加载更多"按页追加）。</summary>
    private const int PageSize = 50;

    /// <summary>预览分页大小（Modules/03 §7：约 5000 字/页虚拟分页，只读文本流渲染）。</summary>
    public const int PreviewPageSize = 5000;

    private readonly IMaterialService _materials;         // 素材库服务（Mojing.Data）
    private readonly IMaterialImportService _import;      // 导入队列服务（Mojing.Data）
    private readonly IMaterialExcerptService _excerpts;   // 摘录服务（Mojing.Data）
    private readonly IDialogService _dialogs;             // 对话框编排收敛口
    private readonly ILogWriter _log;                     // 应用日志
    private MainWindowViewModel? _shell;                  // 壳层引用（组装根回填）

    private readonly DispatcherTimer _searchTimer;        // 搜索 300ms 防抖计时器（UI 线程）
    private int _loadedOffset;                            // 已加载条数（分页偏移游标）
    private bool _queueHooked;                            // QueueChanged 当前是否已订阅（Attach/Detach 配对）
    private bool _suppressSearchReload;                   // 程序性设置搜索词时抑制防抖触发

    /// <param name="materials">素材库服务。</param>
    /// <param name="import">导入队列服务。</param>
    /// <param name="excerpts">摘录服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public MaterialsViewModel(
        IMaterialService materials,
        IMaterialImportService import,
        IMaterialExcerptService excerpts,
        IDialogService dialogs,
        ILogWriter log)
    {
        _materials = materials;
        _import = import;
        _excerpts = excerpts;
        _dialogs = dialogs;
        _log = log;

        // 搜索防抖计时器：到点才发起检索，输入期间不断重启（Modules/03 §2 强制项）
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SearchDebounce };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = ReloadMaterialsAsync(reset: true); // 防抖到点：回到第一页重新检索
        };
    }

    /// <summary>组装根建立壳层引用（Toast/导航依赖）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ============ 页面状态 ============

    /// <summary>是否已打开项目（未打开时整页呈现引导态，Modules/03 §10 初始态）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>是否正在装载列表（骨架语义；本页量级小用简单开关）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>左侧选中标签导航项（null=不过滤；视图绑定 TagNavItems）。</summary>
    [ObservableProperty]
    private TagNavItemViewModel? _selectedTagNav;

    /// <summary>标签导航选中变化 → 重建素材列表（回第一页）。</summary>
    partial void OnSelectedTagNavChanged(TagNavItemViewModel? value)
    {
        // 程序性回填（激活时装载导航集合）不重复触发检索
        if (!_suppressSearchReload)
        {
            _ = ReloadMaterialsAsync(reset: true);
        }
    }

    /// <summary>搜索词（material_fts；300ms 防抖后生效）。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>搜索词变化 → 重启防抖计时（程序性赋值经护栏跳过）。</summary>
    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearchReload)
        {
            return;
        }
        _searchTimer.Stop();
        _searchTimer.Start(); // 输入即重启防抖（Modules/03 §2）
    }

    // ============ 集合 ============

    /// <summary>标签导航集合（固定项 + 标签池；ListTagsAsync 刷新）。</summary>
    public ObservableCollection<TagNavItemViewModel> TagNavItems { get; } = new();

    /// <summary>素材列表（当前过滤+关键词下的第一页或累积分页）。</summary>
    public ObservableCollection<MaterialItemViewModel> Materials { get; } = new();

    /// <summary>导入队列行（Snapshot + QueueChanged 事件维护；顺序 = 入列序）。</summary>
    public ObservableCollection<ImportQueueRowViewModel> QueueRows { get; } = new();

    /// <summary>当前素材的摘录列表（详情"摘录"页签）。</summary>
    public ObservableCollection<ExcerptItemViewModel> MaterialExcerpts { get; } = new();

    /// <summary>当前素材标签集（详情"标签"页签展示与摘除）。</summary>
    public ObservableCollection<string> MaterialTagNames { get; } = new();

    /// <summary>还有更多可加载（"加载更多"按钮显隐）。</summary>
    [ObservableProperty]
    private bool _hasMoreMaterials;

    /// <summary>素材列表空态文案（区分"库为空"与"筛选无结果"两态，Modules/03 §10 空态）。</summary>
    [ObservableProperty]
    private string _materialsEmptyText = "";

    // ============ 详情面板 ============

    /// <summary>当前选中素材行（null=未选中）。</summary>
    [ObservableProperty]
    private MaterialItemViewModel? _selectedMaterial;

    /// <summary>选中素材变化 → 装载详情（预览/来源/标签/摘录）。</summary>
    partial void OnSelectedMaterialChanged(MaterialItemViewModel? value)
    {
        if (value is null)
        {
            ClearDetail();
        }
        else
        {
            _ = LoadDetailAsync(value);
        }
    }

    /// <summary>详情页签索引（0=全文预览 1=摘录 2=来源信息 3=标签编辑）。</summary>
    [ObservableProperty]
    private int _detailTabIndex;

    /// <summary>预览当前页文本（PreviewPage 对应 5000 字切片，只读渲染）。</summary>
    [ObservableProperty]
    private string _previewText = "";

    /// <summary>预览页码（1 基显示）。</summary>
    [ObservableProperty]
    private int _previewPage = 1;

    /// <summary>预览总页数。</summary>
    [ObservableProperty]
    private int _previewTotalPages = 1;

    /// <summary>内容截断徽标（content_text 落库超 2MB 被截断时服务端 Warning；本页以来源信息区字数+提示呈现）。</summary>
    public bool IsContentTruncated => SelectedMaterial?.Raw.ContentText.Length >= 2 * 1024 * 1024;

    /// <summary>预览页码指示文本。</summary>
    public string PreviewPageText => $"第 {PreviewPage} / {PreviewTotalPages} 页";

    /// <summary>预览选区起点（详情预览框内偏移；"存为摘录"换算全局偏移用）。</summary>
    [ObservableProperty]
    private int _previewSelectionStart;

    /// <summary>预览选区长度（0=未划选）。</summary>
    [ObservableProperty]
    private int _previewSelectionLength;

    /// <summary>来源信息展示文本（source_type / origin_ref / 导入时间 / 指纹前 8 位，Modules/03 §2 区③）。</summary>
    public string OriginInfoText => SelectedMaterial is null ? "" :
        $"来源类型：{SelectedMaterial.SourceTypeText}\n" +
        $"来源定位：{SelectedMaterial.Raw.OriginRef}\n" +
        $"导入时间：{SelectedMaterial.CreatedText}\n" +
        $"文件指纹：{(string.IsNullOrEmpty(SelectedMaterial.Raw.SourceSha256) ? "—（手动素材无指纹）" : SelectedMaterial.Raw.SourceSha256[..8] + "…")}\n" +
        $"字数：{SelectedMaterial.Raw.ContentText.Length:N0}" +
        (IsContentTruncated ? "\n内容已截断（落库上限 2MB）" : string.Empty);

    /// <summary>预览页变化/切片联动派生文本。</summary>
    partial void OnPreviewPageChanged(int value) => OnPropertyChanged(nameof(PreviewPageText));

    partial void OnPreviewTotalPagesChanged(int value) => OnPropertyChanged(nameof(PreviewPageText));

    /// <summary>选中素材变化 → 来源信息区整体刷新。</summary>
    partial void OnDetailTabIndexChanged(int value)
    {
        // 页签切换无数据副作用；留空位说明
    }

    /// <summary>摘录标题输入（"从选区新建摘录"弹窗前置于 Prompt；此处承载详情页签内联输入）。</summary>
    [ObservableProperty]
    private string _newExcerptTitle = "";

    /// <summary>打标输入（详情"标签"页签：回车或按钮挂标签；标签不存在自动创建）。</summary>
    [ObservableProperty]
    private string _newTagName = "";

    /// <summary>导入队列折叠态（队列窗口可关闭不阻塞列表，Modules/03 §3.1）。</summary>
    [ObservableProperty]
    private bool _isQueueVisible = true;

    /// <summary>队列进行中条数徽标（Parsing/Queued 计数）。</summary>
    public int ActiveQueueCount { get; private set; }

    // ============ 激活与卸载 ============

    /// <summary>
    /// 每次切入素材中心调用（壳层导航触发）：按项目状态装载或清空，并重挂 QueueChanged 事件。
    /// </summary>
    public void Activate()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        AttachQueueEvents(); // 导航切入即恢复队列监听（页面 Unloaded 时已退订）
        if (opened)
        {
            _ = ActivateAsync();
        }
        else
        {
            ClearAll();
        }
    }

    /// <summary>激活装载：标签导航 + 素材列表 + 队列快照回放。</summary>
    private async Task ActivateAsync()
    {
        await ReloadTagsAsync();
        await ReloadMaterialsAsync(reset: true);
        ReplayQueueSnapshot(); // 队列不落库（v1 限制）：以服务内存快照回放当前会话队列
    }

    /// <summary>
    /// 按主键定位素材（全局搜索 JumpToMaterial 路由，Modules/11 §4）：
    /// 清空关键词与标签过滤后重拉首页，选中目标素材（详情面板即呈现）；
    /// 目标不在首页分页内或已删除时如实提示（不做静默失败）。
    /// </summary>
    /// <param name="materialId">目标素材主键。</param>
    public async Task OpenMaterialByIdAsync(long materialId)
    {
        if (!HasProject)
        {
            return; // 未打开项目：壳层已有引导提示，此处直接返回
        }
        IsBusy = true;
        try
        {
            _suppressSearchReload = true; // 程序性清过滤：抑制搜索词变更触发防抖重查
            try
            {
                SearchText = "";
                SelectedTagNav = TagNavItems.FirstOrDefault(t => t.IsAll);
            }
            finally
            {
                _suppressSearchReload = false;
            }
            var rows = await _materials.SearchAsync("", null, PageSize, CancellationToken.None);
            Materials.Clear();
            foreach (var dto in rows)
            {
                Materials.Add(new MaterialItemViewModel(dto));
            }
            _loadedOffset = rows.Count;
            HasMoreMaterials = false; // 定位场景只拉首页（定位不承诺续页遍历）
            MaterialsEmptyText = Materials.Count == 0 ? "素材库还是空的。" : "";
            SelectedMaterial = Materials.FirstOrDefault(m => m.Id == materialId);
            if (SelectedMaterial is null)
            {
                _shell?.ShowToast("未在素材列表中定位到该素材（可能已被删除）。", ToastLevel.Warning);
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("定位素材失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("Materials", $"按主键定位素材失败：#{materialId}", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 订阅 QueueChanged（页面 Loaded / 导航切入时调用）。重复订阅有 _queueHooked 护栏；
    /// 事件可能从后台线程触发 → 统一经 Dispatcher 调度回 UI 线程（Modules/03 §3.1：VM 负责调度）。
    /// </summary>
    public void AttachQueueEvents()
    {
        if (_queueHooked)
        {
            return;
        }
        _import.QueueChanged += OnQueueChanged;
        _queueHooked = true;
    }

    /// <summary>
    /// 退订 QueueChanged（页面 Unloaded 时调用）——防泄漏观察点（A08）：事件源为单例服务，
    /// 若不退订，页面关闭后 VM 与行集合将被事件根长期持有。
    /// </summary>
    public void DetachQueueEvents()
    {
        if (!_queueHooked)
        {
            return;
        }
        _import.QueueChanged -= OnQueueChanged;
        _queueHooked = false;
    }

    /// <summary>QueueChanged 事件入口：线程调度 → 行集合维护 → 成功态刷新素材列表。</summary>
    private void OnQueueChanged(object? sender, ImportQueueEventArgs e)
    {
        // 解析全程在后台线程，事件可能非 UI 线程到达：调度回 UI 线程再动集合（WPF 集合非线程安全）
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            HandleQueueChanged(e);
        }
        else
        {
            dispatcher.BeginInvoke(() => HandleQueueChanged(e));
        }
    }

    /// <summary>QueueChanged 的 UI 线程处理：建行/换行 + 活跃计数 + 成功落库后刷新素材列表。</summary>
    private void HandleQueueChanged(ImportQueueEventArgs e)
    {
        var row = QueueRows.FirstOrDefault(r => r.ItemId == e.ItemId);
        if (row is null)
        {
            // 事件先于快照回放到达（如刚入列）：按快照补建行，保证行数据完整
            var snap = _import.Snapshot().FirstOrDefault(i => i.ItemId == e.ItemId);
            row = new ImportQueueRowViewModel(this, snap ?? new ImportQueueItem(
                e.ItemId, "（处理中）", SourceType.Clipboard, e.State, e.Progress, e.MaterialId, e.ErrorCode, e.Message));
            QueueRows.Add(row);
        }
        else
        {
            // 以服务最新快照重建行数据（快照含 FileName/SourceType 全字段），找不到快照则用事件参数兜底
            var snap = _import.Snapshot().FirstOrDefault(i => i.ItemId == e.ItemId);
            row.Apply(snap ?? new ImportQueueItem(
                e.ItemId, row.FileName, row.Item.SourceType, e.State, e.Progress, e.MaterialId, e.ErrorCode, e.Message));
        }

        RefreshQueueBadge();

        // 成功落库 → 素材列表刷新（新导入项按默认序"收藏置顶+导入时间倒序"出现在列表头）
        if (e.State == ImportQueueState.Succeeded)
        {
            _ = ReloadMaterialsAsync(reset: true);
            _log.Info("Materials", $"导入完成：itemId={e.ItemId}，materialId={e.MaterialId}");
        }
    }

    /// <summary>以服务内存快照回放当前会话队列（Attach 后调用；跨会话不持久化是 v1 已知限制）。</summary>
    private void ReplayQueueSnapshot()
    {
        QueueRows.Clear();
        foreach (var item in _import.Snapshot())
        {
            QueueRows.Add(new ImportQueueRowViewModel(this, item));
        }
        RefreshQueueBadge();
    }

    /// <summary>活跃队列计数（排队+解析中）联动徽标。</summary>
    private void RefreshQueueBadge()
    {
        ActiveQueueCount = QueueRows.Count(r => r.CanCancel);
        OnPropertyChanged(nameof(ActiveQueueCount));
    }

    // ============ 数据装载 ============

    /// <summary>装载标签导航：固定项（全部素材/收藏）+ 标签池（ListTagsAsync，按关联素材数倒序）。</summary>
    private async Task ReloadTagsAsync()
    {
        try
        {
            var previous = SelectedTagNav;
            _suppressSearchReload = true; // 程序性重建导航集合，避免回填选中项触发重复检索
            try
            {
                TagNavItems.Clear();
                TagNavItems.Add(new TagNavItemViewModel("全部素材", isAll: true, isFavorite: false));
                TagNavItems.Add(new TagNavItemViewModel("收藏", isAll: false, isFavorite: true));
                foreach (var tag in await _materials.ListTagsAsync(CancellationToken.None))
                {
                    TagNavItems.Add(new TagNavItemViewModel(tag, isAll: false, isFavorite: false));
                }
                // 保持原选中项（按引用语义重建后按 Key 回选）
                SelectedTagNav = previous is null ? TagNavItems[0]
                    : TagNavItems.FirstOrDefault(t => t.Key == previous.Key) ?? TagNavItems[0];
            }
            finally
            {
                _suppressSearchReload = false;
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", "装载标签导航失败", ex);
        }
    }

    /// <summary>
    /// 装载素材列表：关键词（FTS/降级 LIKE）+ 标签过滤 + 分页。
    /// reset=true 回第一页（防抖到点/切标签/导入成功）；reset=false 追加下一页（"加载更多"）。
    /// </summary>
    private async Task ReloadMaterialsAsync(bool reset)
    {
        if (!HasProject)
        {
            return; // 未打开项目：引导态由视图呈现，服务层未打开项目会抛异常
        }
        IsBusy = true;
        try
        {
            var tagName = SelectedTagNav switch
            {
                null => (IReadOnlyList<string>?)null,
                var t when t.IsAll => null,
                var t when t.IsFavorite => null, // 收藏过滤走 FavoriteOnly —— SearchAsync 无此参，收藏项由默认序置顶+标签过滤组合近似：
                var t => new[] { t.Name },
            };
            // 收藏视图：SearchAsync 契约不含 FavoriteOnly（Modules/03 §11 增量未落地该参），
            // 取一页后在客户端按 Favorite 过滤并置顶呈现（列表量级 ≤PageSize，客户端过滤开销可忽略）。
            var keyword = string.IsNullOrWhiteSpace(SearchText) ? "" : SearchText.Trim();
            var offset = reset ? 0 : _loadedOffset;
            var page = await _materials.SearchAsync(keyword, tagName, offset + PageSize, CancellationToken.None);
            var rows = page.Skip(offset).ToList();

            if (SelectedTagNav is { IsFavorite: true })
            {
                rows = rows.Where(m => m.Favorite).ToList();
            }

            if (reset)
            {
                Materials.Clear();
            }
            foreach (var dto in rows)
            {
                Materials.Add(new MaterialItemViewModel(dto));
            }
            _loadedOffset = reset ? rows.Count : _loadedOffset + rows.Count;
            HasMoreMaterials = page.Count > _loadedOffset && rows.Count > 0;
            MaterialsEmptyText = Materials.Count == 0
                ? (string.IsNullOrWhiteSpace(keyword) && SelectedTagNav is { IsAll: true }
                    ? "素材库还是空的：点上方「导入文件」或「剪贴板导入」开始收集素材。"
                    : "没有符合筛选条件的素材；可清空搜索词或切换标签。")
                : string.Empty;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", "装载素材列表失败", ex);
            _shell?.ShowToast("素材列表加载失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>装载详情：预览切片 + 标签集 + 摘录列表 + 来源信息刷新。</summary>
    private async Task LoadDetailAsync(MaterialItemViewModel item)
    {
        // 预览分页：只读文本流渲染，不做整篇富文本渲染（Modules/03 §7 强制项）
        var text = item.Raw.ContentText;
        PreviewTotalPages = Math.Max(1, (int)Math.Ceiling(text.Length / (double)PreviewPageSize));
        PreviewPage = 1;
        ApplyPreviewSlice();
        OnPropertyChanged(nameof(IsContentTruncated));
        OnPropertyChanged(nameof(OriginInfoText));
        PreviewSelectionStart = 0;
        PreviewSelectionLength = 0;

        // 标签集：MaterialDto 不含标签 → 由标签池与素材关联无法反查（ListTagsAsync 只给名字），
        // 详情标签区改为"挂新标签 + 快捷新建"呈现，既有标签经摘录/列表侧共同维护（v1 已知限制，见任务汇报）。
        MaterialTagNames.Clear();

        // 摘录列表：限定当前素材（收藏置顶 + 创建时间倒序由服务保证）
        MaterialExcerpts.Clear();
        try
        {
            var list = await _excerpts.ListAsync(
                new ExcerptQuery(null, null, null, item.Id, 0, 200), CancellationToken.None);
            foreach (var dto in list)
            {
                MaterialExcerpts.Add(new ExcerptItemViewModel(dto));
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"装载素材 #{item.Id} 摘录失败", ex);
        }
    }

    /// <summary>按当前页码重切预览文本（5000 字/页）。</summary>
    private void ApplyPreviewSlice()
    {
        if (SelectedMaterial is null)
        {
            PreviewText = "";
            return;
        }
        var text = SelectedMaterial.Raw.ContentText;
        var start = (PreviewPage - 1) * PreviewPageSize;
        var len = Math.Min(PreviewPageSize, text.Length - start);
        PreviewText = start >= text.Length || len <= 0 ? "" : text.Substring(start, len);
    }

    /// <summary>清空详情面板（取消选中/项目关闭时）。</summary>
    private void ClearDetail()
    {
        PreviewText = "";
        PreviewPage = 1;
        PreviewTotalPages = 1;
        PreviewSelectionStart = 0;
        PreviewSelectionLength = 0;
        MaterialExcerpts.Clear();
        MaterialTagNames.Clear();
        OnPropertyChanged(nameof(OriginInfoText));
        OnPropertyChanged(nameof(IsContentTruncated));
    }

    /// <summary>项目关闭/未打开：清空全部页面状态。</summary>
    private void ClearAll()
    {
        Materials.Clear();
        QueueRows.Clear();
        TagNavItems.Clear();
        SelectedMaterial = null;
        ClearDetail();
        RefreshQueueBadge();
        MaterialsEmptyText = "";
        _loadedOffset = 0;
    }

    // ============ 命令：导入 ============

    /// <summary>未打开项目时引导回工作台（页面初始态，AD-044）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();

    /// <summary>切换详情页签（0=全文预览 1=摘录 2=来源信息 3=标签；XAML 页签条按钮入口）。</summary>
    [RelayCommand]
    private void SwitchDetailTab(object? parameter)
    {
        if (int.TryParse(parameter as string, out var index) && index >= 0 && index <= 3)
        {
            DetailTabIndex = index;
        }
    }

    /// <summary>导入文件（多选）：选文件 → 逐个 EnqueueFileAsync 入队；入队即返回，解析走后台队列。</summary>
    [RelayCommand]
    private async Task ImportFilesAsync()
    {
        if (!EnsureProject()) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入素材文件",
            Filter = "支持的素材格式|*.txt;*.epub;*.pdf;*.html;*.htm;*.mhtml;*.mht|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        foreach (var path in dialog.FileNames)
        {
            try
            {
                // 入队即返回：指纹/解析/落库全程后台单线程串行（AD-042），UI 不阻塞
                await _import.EnqueueFileAsync(path, CancellationToken.None);
                _log.Info("Materials", $"文件已入列：{path}");
            }
            catch (MojingException ex)
            {
                _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 入队即拒绝（扩展名/不存在）
            }
        }
        ReplayQueueSnapshot(); // 入列后立即呈现排队行（事件稍后到达亦幂等）
    }

    /// <summary>剪贴板导入：UI 线程（STA）取值 → EnqueueClipboardAsync(html, plain) 三参重载直接传入。</summary>
    [RelayCommand]
    private async Task ImportClipboardAsync()
    {
        if (!EnsureProject()) return;
        string? html = null;
        string? plain = null;
        try
        {
            // WPF 剪贴板读取必须在 STA 线程（M0 §1.6）：此处处于 UI 线程命令内，直接取值
            plain = System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.UnicodeText)
                ? System.Windows.Clipboard.GetText() : null;
            html = System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.Html)
                ? System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.Html) : null;
        }
        catch (Exception ex)
        {
            // 剪贴板被其他进程占用时可能抛 COM 异常：转译为中文提示
            _shell?.ShowToast("读取剪贴板失败：剪贴板可能被其他程序占用，请稍后重试。", ToastLevel.Error);
            _log.Error("Materials", "读取剪贴板失败", ex);
            return;
        }
        if (string.IsNullOrEmpty(plain) && string.IsNullOrEmpty(html))
        {
            _shell?.ShowToast("剪贴板中没有可导入的内容。", ToastLevel.Warning);
            return;
        }
        try
        {
            await _import.EnqueueClipboardAsync(html, plain, null, CancellationToken.None);
            ReplayQueueSnapshot();
            _log.Info("Materials", "剪贴板内容已入列");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>取消队列项（行内"×"）：仅 Queued/Parsing 允许，服务端落库前零副作用。</summary>
    [RelayCommand]
    private async Task CancelQueueItemAsync(object? parameter)
    {
        if (parameter is ImportQueueRowViewModel row && row.CanCancel)
        {
            try
            {
                await _import.CancelAsync(row.ItemId, CancellationToken.None);
            }
            catch (MojingException ex)
            {
                _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            }
        }
    }

    /// <summary>清除已完成的队列行（终态行本地移除，不影响服务端历史快照）。</summary>
    [RelayCommand]
    private void ClearFinishedQueue()
    {
        for (var i = QueueRows.Count - 1; i >= 0; i--)
        {
            if (!QueueRows[i].CanCancel)
            {
                QueueRows.RemoveAt(i); // 仅移除终态行（成功/失败/重复/取消）
            }
        }
        RefreshQueueBadge();
    }

    // ============ 命令：列表与详情 ============

    /// <summary>加载更多（分页追加）。</summary>
    [RelayCommand]
    private Task LoadMoreAsync() => ReloadMaterialsAsync(reset: false);

    /// <summary>刷新（标签池 + 列表回第一页 + 队列快照）。</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        await ReloadTagsAsync();
        await ReloadMaterialsAsync(reset: true);
        ReplayQueueSnapshot();
    }

    /// <summary>清空搜索与筛选（空态"清筛选入口"，Modules/03 §10）。</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        _suppressSearchReload = true;
        try
        {
            SearchText = "";
        }
        finally
        {
            _suppressSearchReload = false;
        }
        SelectedTagNav = TagNavItems.FirstOrDefault(t => t.IsAll);
        _ = ReloadMaterialsAsync(reset: true);
    }

    /// <summary>预览翻页（方向 +1/-1；越界钳制）。</summary>
    [RelayCommand]
    private void FlipPreviewPage(object? parameter)
    {
        var delta = parameter is string s && s == "-" ? -1 : 1;
        var target = Math.Clamp(PreviewPage + delta, 1, PreviewTotalPages);
        if (target != PreviewPage)
        {
            PreviewPage = target;
            ApplyPreviewSlice();
            PreviewSelectionStart = 0;
            PreviewSelectionLength = 0;
        }
    }

    /// <summary>跳预览首页/尾页。</summary>
    [RelayCommand]
    private void JumpPreviewPage(object? parameter)
    {
        var target = parameter is string s && s == "end" ? PreviewTotalPages : 1;
        if (target != PreviewPage)
        {
            PreviewPage = target;
            ApplyPreviewSlice();
            PreviewSelectionStart = 0;
            PreviewSelectionLength = 0;
        }
    }

    /// <summary>素材内搜索（Modules/03 §7 定位①）：定位到首个命中所在页（简化：仅定位页，不高亮）。</summary>
    [RelayCommand]
    private void SearchInPreview()
    {
        if (SelectedMaterial is null || string.IsNullOrWhiteSpace(SearchText))
        {
            return;
        }
        var idx = SelectedMaterial.Raw.ContentText.IndexOf(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            _shell?.ShowToast("素材内未找到该关键词。", ToastLevel.Warning);
            return;
        }
        PreviewPage = idx / PreviewPageSize + 1; // 命中偏移 → 整开页
        ApplyPreviewSlice();
    }

    /// <summary>切换收藏（列表行星标 / 详情头共用；UpdateAsync 单事务 + 广播）。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(object? parameter)
    {
        var item = parameter as MaterialItemViewModel ?? SelectedMaterial;
        if (item is null)
        {
            return;
        }
        try
        {
            var updated = await _materials.UpdateAsync(item.Raw with { Favorite = !item.Favorite }, CancellationToken.None);
            item.Apply(updated); // 行就地刷新（星标即时反馈）
            if (ReferenceEquals(SelectedMaterial, item))
            {
                OnPropertyChanged(nameof(OriginInfoText));
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"切换收藏失败：素材 #{item.Id}", ex);
        }
    }

    /// <summary>重命名素材（列表右键）：Prompt 输入新标题 → UpdateAsync。</summary>
    [RelayCommand]
    private async Task RenameMaterialAsync(object? parameter)
    {
        var item = parameter as MaterialItemViewModel ?? SelectedMaterial;
        if (item is null)
        {
            return;
        }
        var prompt = _dialogs.ShowPrompt("重命名素材", "新标题", item.Title);
        if (!prompt.Confirmed || string.IsNullOrWhiteSpace(prompt.Value) || prompt.Value == item.Title)
        {
            return;
        }
        try
        {
            var updated = await _materials.UpdateAsync(item.Raw with { Title = prompt.Value.Trim() }, CancellationToken.None);
            item.Apply(updated);
            if (ReferenceEquals(SelectedMaterial, item))
            {
                OnPropertyChanged(nameof(OriginInfoText));
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"重命名素材 #{item.Id} 失败", ex);
        }
    }

    /// <summary>
    /// 删除素材（确认弹窗列级联摘录数，Modules/03 §8.2）：删除 = CASCADE 级联清除其摘录。
    /// </summary>
    [RelayCommand]
    private async Task DeleteMaterialAsync(object? parameter)
    {
        var item = parameter as MaterialItemViewModel ?? SelectedMaterial;
        if (item is null)
        {
            return;
        }
        try
        {
            // 级联影响面：先查该素材摘录数，弹窗中明示（Modules/03 §8.2 确认弹窗必须列级联摘录）
            var hasExcerpts = await _excerpts.ListAsync(
                new ExcerptQuery(null, null, null, item.Id, 0, 200), CancellationToken.None);
            var cascadeHint = hasExcerpts.Count > 0
                ? $"\n\n该素材下有 {hasExcerpts.Count} 条摘录，将一并级联删除。"
                : string.Empty;

            if (!_dialogs.Confirm("删除素材", $"确定删除素材「{item.Title}」吗？此操作不可撤销。{cascadeHint}", "删除", danger: true))
            {
                return;
            }
            await _materials.DeleteAsync(item.Id, CancellationToken.None);
            Materials.Remove(item);
            if (ReferenceEquals(SelectedMaterial, item))
            {
                SelectedMaterial = null; // 触发 ClearDetail
            }
            _ = ReloadTagsAsync(); // 标签池可能因级联清空发生变化
            _shell?.ShowToast("素材已删除。");
            _log.Info("Materials", $"删除素材 #{item.Id}");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"删除素材 #{item.Id} 失败", ex);
            _shell?.ShowToast("删除失败，请查看日志后重试。", ToastLevel.Error);
        }
    }

    /// <summary>挂标签（详情"标签"页签输入行；标签不存在自动创建，重复挂载幂等）。</summary>
    [RelayCommand]
    private async Task AddTagAsync()
    {
        if (SelectedMaterial is null || string.IsNullOrWhiteSpace(NewTagName))
        {
            return;
        }
        var name = NewTagName.Trim();
        try
        {
            await _materials.LinkTagAsync(SelectedMaterial.Id, name, CancellationToken.None);
            NewTagName = "";
            await ReloadTagsAsync();   // 新标签进导航池
            _shell?.ShowToast($"已为素材挂上标签「{name}」。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"挂标签失败：素材 #{SelectedMaterial.Id}", ex);
        }
    }

    /// <summary>摘标签（按名称摘除；未挂载时静默返回）。</summary>
    [RelayCommand]
    private async Task RemoveTagAsync(object? parameter)
    {
        if (SelectedMaterial is null || parameter is not string name)
        {
            return;
        }
        try
        {
            await _materials.UnlinkTagAsync(SelectedMaterial.Id, name, CancellationToken.None);
            await ReloadTagsAsync();
            _shell?.ShowToast($"已摘除标签「{name}」。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"摘标签失败：素材 #{SelectedMaterial.Id}", ex);
        }
    }

    // ============ 命令：摘录 ============

    /// <summary>从预览选区新建摘录（Modules/03 §8.1 来源①）：全局偏移 = 页偏移 + 页内选区偏移。</summary>
    [RelayCommand]
    private async Task CreateExcerptFromSelectionAsync()
    {
        if (SelectedMaterial is null)
        {
            return;
        }
        if (PreviewSelectionLength <= 0)
        {
            _shell?.ShowToast("请先在预览中划选要摘录的文字。", ToastLevel.Warning);
            return;
        }
        var pageOffset = (PreviewPage - 1) * PreviewPageSize;
        var start = Math.Min(pageOffset + PreviewSelectionStart, SelectedMaterial.Raw.ContentText.Length);
        var end = Math.Min(start + PreviewSelectionLength, SelectedMaterial.Raw.ContentText.Length);
        var preview = SafeSlice(SelectedMaterial.Raw.ContentText, start, end);
        var prompt = _dialogs.ShowPrompt("新建摘录", "摘录标题（默认取选区首行）", FirstLine(preview, 20));
        if (!prompt.Confirmed || string.IsNullOrWhiteSpace(prompt.Value))
        {
            return;
        }
        try
        {
            // CreateFromMaterialAsync：服务端截取独立副本并按 A05 语法生成 position_ref
            var dto = await _excerpts.CreateFromMaterialAsync(SelectedMaterial.Id, start, end, CancellationToken.None);
            var saved = await _excerpts.UpdateAsync(dto with { Title = prompt.Value.Trim() }, CancellationToken.None);
            MaterialExcerpts.Insert(0, new ExcerptItemViewModel(saved)); // 收藏置顶序由服务保证；新建置顶直观
            DetailTabIndex = 1; // 跳到摘录页签直观呈现新建结果
            _shell?.ShowToast("已创建摘录。");
            _log.Info("Materials", $"新建摘录：素材 #{SelectedMaterial.Id} 偏移 {start}–{end}");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 超 64KB 等话术
        }
        catch (Exception ex)
        {
            _log.Error("Materials", "从选区新建摘录失败", ex);
        }
    }

    /// <summary>摘录打标（详情摘录卡片行内；标签池与素材共用）。</summary>
    [RelayCommand]
    private async Task TagExcerptAsync(object? parameter)
    {
        if (parameter is not ExcerptItemViewModel excerpt)
        {
            return;
        }
        var prompt = _dialogs.ShowPrompt("摘录打标", "标签名（不存在则自动创建）", "");
        if (!prompt.Confirmed || string.IsNullOrWhiteSpace(prompt.Value))
        {
            return;
        }
        try
        {
            await _excerpts.LinkTagAsync(excerpt.Id, prompt.Value.Trim(), CancellationToken.None);
            await RefreshExcerptAsync(excerpt.Id);
            await ReloadTagsAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"摘录 #{excerpt.Id} 打标失败", ex);
        }
    }

    /// <summary>摘录收藏切换。</summary>
    [RelayCommand]
    private async Task ToggleExcerptFavoriteAsync(object? parameter)
    {
        if (parameter is not ExcerptItemViewModel excerpt)
        {
            return;
        }
        try
        {
            await _excerpts.SetFavoriteAsync(excerpt.Id, !excerpt.Favorite, CancellationToken.None);
            await RefreshExcerptAsync(excerpt.Id);
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"摘录 #{excerpt.Id} 收藏切换失败", ex);
        }
    }

    /// <summary>删除摘录（确认弹窗；删除不影响素材原文）。</summary>
    [RelayCommand]
    private async Task DeleteExcerptAsync(object? parameter)
    {
        if (parameter is not ExcerptItemViewModel excerpt)
        {
            return;
        }
        if (!_dialogs.Confirm("删除摘录", $"确定删除摘录「{excerpt.Title}」吗？素材原文不受影响。", "删除", danger: true))
        {
            return;
        }
        try
        {
            await _excerpts.DeleteAsync(excerpt.Id, CancellationToken.None);
            MaterialExcerpts.Remove(excerpt);
            _shell?.ShowToast("摘录已删除。");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Materials", $"删除摘录 #{excerpt.Id} 失败", ex);
        }
    }

    /// <summary>单条摘录刷新（打标/收藏后重查该条并就地替换行）。</summary>
    private async Task RefreshExcerptAsync(long excerptId)
    {
        var list = await _excerpts.ListAsync(
            new ExcerptQuery(null, null, null, SelectedMaterial?.Id, 0, 200), CancellationToken.None);
        var fresh = list.FirstOrDefault(x => x.Id == excerptId);
        var row = MaterialExcerpts.FirstOrDefault(x => x.Id == excerptId);
        if (fresh is not null && row is not null)
        {
            MaterialExcerpts[MaterialExcerpts.IndexOf(row)] = new ExcerptItemViewModel(fresh); // 行实例替换触发模板重绘
        }
    }

    // ============ 命令：插入正文 ============

    /// <summary>
    /// 插入素材全文（详情头"插入正文"）：>2000 字先弹确认（Modules/03 §9 插入粒度），
    /// 确认后广播 MaterialInsertRequestedMessage → 写作台在光标处原子插入并触发自动保存环。
    /// </summary>
    [RelayCommand]
    private Task InsertMaterialAsync(object? parameter)
    {
        var item = parameter as MaterialItemViewModel ?? SelectedMaterial;
        if (item is null)
        {
            return Task.CompletedTask;
        }
        return InsertMaterialCoreAsync(item);
    }

    /// <summary>插入素材全文的核心流程（大文本确认 + 消息广播）。</summary>
    private async Task InsertMaterialCoreAsync(MaterialItemViewModel item)
    {
        if (item.NeedsFullInsertConfirm)
        {
            var ok = _dialogs.Confirm(
                "插入全文确认",
                $"「{item.Title}」全文约 {item.Raw.ContentText.Length:N0} 字，将整体插入正文光标处。\n继续插入吗？",
                "插入");
            if (!ok)
            {
                return;
            }
        }
        WeakReferenceMessenger.Default.Send(new MaterialInsertRequestedMessage(item.Id));
        _log.Info("Materials", $"已发送插入请求：素材 #{item.Id}");
        await Task.CompletedTask;
    }

    /// <summary>插入预览选区段（素材默认插入选中文本段，Modules/03 §9；无选区回退全文确认流程）。</summary>
    [RelayCommand]
    private Task InsertSelectionAsync()
    {
        if (SelectedMaterial is null)
        {
            return Task.CompletedTask;
        }
        if (PreviewSelectionLength <= 0)
        {
            return InsertMaterialCoreAsync(SelectedMaterial); // 无选区 → 走全文插入（含 >2000 确认）
        }
        // 选区段插入：素材文本已在客户端，直接经素材消息通道携带全文不可行（消息契约只传 Id）——
        // v1 以"选区临时收藏为摘录再插入"会改变数据语义，故选区插入改为：提示用户划选后走
        // 「存为摘录 → 摘录插入」链路（摘录插入按 Id 取整条载荷），符合 AD-040 摘录优先口径。
        _shell?.ShowToast("已选中文字：请先点「存为摘录」，再从摘录页签插入正文（摘录插入为推荐链路）。", ToastLevel.Info);
        return Task.CompletedTask;
    }

    /// <summary>插入摘录（卡片行内按钮）：广播 ExcerptInsertRequestedMessage → 写作台整条插入。</summary>
    [RelayCommand]
    private Task InsertExcerptAsync(object? parameter)
    {
        if (parameter is ExcerptItemViewModel excerpt)
        {
            WeakReferenceMessenger.Default.Send(new ExcerptInsertRequestedMessage(excerpt.Id));
            _log.Info("Materials", $"已发送插入请求：摘录 #{excerpt.Id}");
        }
        return Task.CompletedTask;
    }

    // ============ 工具 ============

    /// <summary>确保已打开项目（未打开时提示引导到工作台）。</summary>
    private bool EnsureProject()
    {
        if (HasProject)
        {
            return true;
        }
        _shell?.ShowToast("请先在工作台打开项目，再使用素材中心。", ToastLevel.Warning);
        return false;
    }

    /// <summary>安全切片（越界钳制；start > len 返回空串）。</summary>
    private static string SafeSlice(string text, int start, int end)
    {
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        return text[start..end];
    }

    /// <summary>取首行并截断（摘录默认标题 ≤20 字，Modules/03 §8.1）。</summary>
    private static string FirstLine(string text, int max)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= max ? line : line[..max];
    }
}

/// <summary>
/// 标签导航项 VM：固定项（全部素材/收藏）与标签池条目统一承载，Key 用于激活后回选。
/// </summary>
public sealed class TagNavItemViewModel
{
    /// <param name="name">显示名（标签名或固定项名）。</param>
    /// <param name="isAll">是否"全部素材"固定项。</param>
    /// <param name="isFavorite">是否"收藏"固定项。</param>
    public TagNavItemViewModel(string name, bool isAll, bool isFavorite)
    {
        Name = name;
        IsAll = isAll;
        IsFavorite = isFavorite;
    }

    /// <summary>显示名。</summary>
    public string Name { get; }

    /// <summary>是否"全部素材"（不过滤）。</summary>
    public bool IsAll { get; }

    /// <summary>是否"收藏"（favorite=1 过滤，AD-048）。</summary>
    public bool IsFavorite { get; }

    /// <summary>回选键（固定项用标记，标签用名字）。</summary>
    public string Key => IsAll ? "__all__" : IsFavorite ? "__fav__" : Name;
}
