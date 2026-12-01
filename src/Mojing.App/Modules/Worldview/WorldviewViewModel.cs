using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 设定库页 VM（所属 Mojing.App/Modules/Worldview，Agent06 M4；一级导航 #5 真实页）。
/// 页内三页签：0=词条列表（六类页签过滤+搜索+收藏+排序+分页+详情联动）、1=关系图、2=一致性检查。
/// 订阅 EntriesChangedMessage（批量签名 AD-066）驱动列表与详情刷新；页面关闭必须退订（Deactivate，防泄漏观察点）。
/// 边界：数据全部经 IEntryService / IMentionScanService / IEntryConsistencyService；弹窗经 IDialogService；Toast 经壳层。
/// </summary>
public partial class WorldviewViewModel : ObservableObject, IRecipient<EntriesChangedMessage>
{
    /// <summary>搜索防抖时长（Modules/04 §4：entry_fts 搜索防抖 300ms）。</summary>
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>列表本地分页大小（SearchAsync 单次最多 200 条，前端每页 50 追加呈现）。</summary>
    private const int PageSize = 50;

    /// <summary>变更广播刷新防抖（批量变更时合并刷新）。</summary>
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromMilliseconds(300);

    private readonly IEntryService _entries;                  // 词条服务
    private readonly IMentionScanService _mentions;           // 提及服务（详情确认按钮）
    private readonly IEntryConsistencyService _consistency;   // 一致性检查服务
    private readonly IDialogService _dialogs;                 // 对话框收敛口
    private readonly ILogWriter _log;                         // 应用日志
    private MainWindowViewModel? _shell;                      // 壳层引用（组装根回填）
    private readonly RelationshipGraphViewModel _graph;       // 关系图子页 VM（页内页签 1）
    private readonly ConsistencyPanelViewModel _consistencyPanel; // 一致性检查子页 VM（页内页签 2）

    private readonly DispatcherTimer _searchTimer;            // 搜索 300ms 防抖计时器
    private readonly DispatcherTimer _refreshTimer;           // 变更广播刷新防抖计时器
    private List<EntryDto> _fetched = new();                  // 当前过滤条件下已取回的全量数据（≤200，本地分页源）

    /// <summary>排序下拉序（0=最近修改 1=名称 2=创建时间 3=类型；Modules/04 §4）。</summary>
    [ObservableProperty]
    private int _sortIndex;

    /// <summary>收藏置顶开关（默认开：收藏行排在最前，Modules/04 §4）。</summary>
    [ObservableProperty]
    private bool _favoriteFirst = true;

    /// <summary>排序/置顶变化 → 重排（不重查库，纯客户端视图排序）。</summary>
    partial void OnSortIndexChanged(int value) => ApplyRows();

    partial void OnFavoriteFirstChanged(bool value) => ApplyRows();

    /// <param name="entries">词条服务。</param>
    /// <param name="mentions">提及服务。</param>
    /// <param name="consistency">一致性检查服务。</param>
    /// <param name="graph">关系图子页 VM。</param>
    /// <param name="consistencyPanel">一致性检查子页 VM。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public WorldviewViewModel(
        IEntryService entries,
        IMentionScanService mentions,
        IEntryConsistencyService consistency,
        RelationshipGraphViewModel graph,
        ConsistencyPanelViewModel consistencyPanel,
        IDialogService dialogs,
        ILogWriter log)
    {
        _entries = entries;
        _mentions = mentions;
        _consistency = consistency;
        _graph = graph;
        _consistencyPanel = consistencyPanel;
        _dialogs = dialogs;
        _log = log;

        // 分类导航固定项（Modules/04 §4：全部/六类/收藏；标签维度待 Q2 裁决，v1 由收藏+类型承载）
        NavItems.Add(new WorldviewNavItem("全部", null));
        NavItems.Add(new WorldviewNavItem("人物", "Character"));
        NavItems.Add(new WorldviewNavItem("地点", "Location"));
        NavItems.Add(new WorldviewNavItem("组织", "Organization"));
        NavItems.Add(new WorldviewNavItem("物品", "Item"));
        NavItems.Add(new WorldviewNavItem("事件", "Event"));
        NavItems.Add(new WorldviewNavItem("概念", "Concept"));
        NavItems.Add(new WorldviewNavItem("收藏", "__fav__"));
        _selectedNav = NavItems[0];
        NewEntryTypes = WorldviewTexts.EntryTypes
            .Select(t => new RelTypeOption(t, WorldviewTexts.TypeText(t))).ToList();
        _newEntryType = NewEntryTypes[0];

        // 搜索防抖：到点重新检索（Modules/04 §4 强制项）
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SearchDebounce };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = ReloadEntriesAsync(reset: true);
        };

        // 变更广播防抖：EntriesChanged 到达合并 300ms 后统一刷新列表与详情
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshDebounce };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = OnEntriesChangedRefreshAsync();
        };
    }

    /// <summary>关系图子页（页内页签 1 绑定源）。</summary>
    public RelationshipGraphViewModel Graph => _graph;

    /// <summary>一致性检查子页（页内页签 2 绑定源）。</summary>
    public ConsistencyPanelViewModel ConsistencyPanel => _consistencyPanel;

    /// <summary>组装根建立壳层引用（Toast/导航依赖），并回填子页跳转回调。</summary>
    public void SetShell(MainWindowViewModel shell)
    {
        _shell = shell;
        _graph.SetShell(shell);
        // 关系图词条卡"打开详情" → 本页列表页签装载详情（Modules/05 §4.1 点击跳详情）
        _graph.SetOpenEntryRequested(id => OpenEntryAsync(id));
        // 一致性发现"定位" → 本页列表页签装载对应词条详情
        _consistencyPanel.SetOpenEntryRequested(id => OpenEntryAsync(id));
    }

    /// <summary>词条详情 VM（当前选中词条；null=未选中，显示列表空态/引导态）。</summary>
    [ObservableProperty]
    private EntryDetailViewModel? _currentDetail;

    // ============ 页面状态 ============

    /// <summary>是否已打开项目（未打开时整页引导态，AD-044 初始态）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>页内页签索引（0=词条列表 1=关系图 2=一致性检查）。</summary>
    [ObservableProperty]
    private int _pageTab;

    /// <summary>是否正在装载列表（骨架语义开关）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>左侧分类导航集合（全部/六类/收藏）。</summary>
    public ObservableCollection<WorldviewNavItem> NavItems { get; } = new();

    /// <summary>左侧选中分类（变化 → 回第一页重新检索）。</summary>
    [ObservableProperty]
    private WorldviewNavItem _selectedNav;

    /// <summary>分类变化 → 重新检索（reset=true 回第一页）。</summary>
    partial void OnSelectedNavChanged(WorldviewNavItem value) => _ = ReloadEntriesAsync(reset: true);

    /// <summary>搜索词（entry_fts + 名称/别名 LIKE 合并；300ms 防抖）。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>搜索词变化 → 重启防抖计时（300ms 后统一检索）。</summary>
    partial void OnSearchTextChanged(string value)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>词条列表行（本地分页呈现集合）。</summary>
    public ObservableCollection<EntryRowViewModel> Entries { get; } = new();

    /// <summary>还有更多可加载（已呈现 < 已取回总数）。</summary>
    [ObservableProperty]
    private bool _hasMoreEntries;

    /// <summary>列表空态文案（区分"库为空"与"筛选无结果"两态，Modules/04 §12）。</summary>
    [ObservableProperty]
    private string _entriesEmptyText = "";

    /// <summary>新建词条类型下拉（六类）。</summary>
    public IReadOnlyList<RelTypeOption> NewEntryTypes { get; }

    /// <summary>新建词条所选类型（默认人物）。</summary>
    [ObservableProperty]
    private RelTypeOption _newEntryType;

    /// <summary>新建词条名称输入。</summary>
    [ObservableProperty]
    private string _newEntryName = "";

    /// <summary>新建词条摘要输入（可空）。</summary>
    [ObservableProperty]
    private string _newEntrySummary = "";

    // ============ 激活与退订 ============

    /// <summary>每次切入设定库调用（壳层导航触发）：按项目状态装载，并注册变更广播订阅。</summary>
    public void Activate()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        WeakReferenceMessenger.Default.Register<EntriesChangedMessage>(this); // 订阅变更广播（Deactivate 退订）
        if (!opened)
        {
            ClearAll();
            return;
        }
        _graph.SetShell(_shell!);
        _ = ReloadEntriesAsync(reset: true);
    }

    /// <summary>页面关闭/切走调用：必须退订变更广播（面板关闭退订纪律，EntriesChangedMessage 契约）。</summary>
    public void Deactivate()
    {
        WeakReferenceMessenger.Default.Unregister<EntriesChangedMessage>(this);
    }

    /// <summary>变更广播入口：防抖合并后刷新（弱引用信使按需投递，无需线程调度——消息源为 UI 线程服务写路径）。</summary>
    public void Receive(EntriesChangedMessage message)
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    /// <summary>防抖到点：刷新列表；详情页打开且受影响时整体重载（删除则清空详情）。</summary>
    private async Task OnEntriesChangedRefreshAsync()
    {
        await ReloadEntriesAsync(reset: true);
        if (CurrentDetail is { } detail && detail.EntryId > 0)
        {
            try
            {
                // 词条仍存在 → 重载详情；已删除 → 清空详情面板
                await detail.ReloadAsync();
            }
            catch (Mojing.Core.MojingException)
            {
                CurrentDetail = null; // EntryNotFound：词条已被删除
            }
        }
    }

    // ============ 列表装载 ============

    /// <summary>
    /// 检索词条：关键词 + 类型/收藏过滤（服务端类型过滤 + 客户端收藏过滤）→ 排序 → 本地分页呈现（回第一页）。
    /// </summary>
    private async Task ReloadEntriesAsync(bool reset)
    {
        if (!HasProject)
        {
            return; // 未打开项目：引导态由视图呈现
        }
        IsBusy = true;
        try
        {
            var entryType = SelectedNav is null || SelectedNav.EntryType is null or "__fav__"
                ? null
                : SelectedNav.EntryType; // 收藏页签走客户端过滤（SearchAsync 无收藏参数）
            var keyword = string.IsNullOrWhiteSpace(SearchText) ? "" : SearchText.Trim();
            _fetched = (await _entries.SearchAsync(keyword, entryType, CancellationToken.None)).ToList();

            // 收藏页签：客户端过滤（列表量级 ≤200，开销可忽略；继承素材中心同口径做法）
            if (SelectedNav is { EntryType: "__fav__" })
            {
                _fetched = _fetched.Where(e => e.Favorite).ToList();
            }
            ApplyRows(); // 重置呈现为第一页
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "装载词条列表失败", ex);
            _shell?.ShowToast("词条列表加载失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>按当前排序/置顶设置重建呈现集合（reset 语义：呈现第一页）。</summary>
    private void ApplyRows()
    {
        IEnumerable<EntryDto> rows = _fetched;
        // 排序（Modules/04 §4：最近修改倒序默认/名称/创建时间/类型）；收藏置顶叠加在最前
        rows = SortIndex switch
        {
            1 => rows.OrderBy(e => e.Name, StringComparer.CurrentCulture),
            2 => rows.OrderBy(e => e.CreatedAtUtc),
            3 => rows.OrderBy(e => WorldviewTexts.TypeText(e.Type), StringComparer.CurrentCulture)
                     .ThenBy(e => e.Name, StringComparer.CurrentCulture),
            _ => rows.OrderByDescending(e => e.UpdatedAtUtc),
        };
        if (FavoriteFirst)
        {
            rows = rows.OrderByDescending(e => e.Favorite).ThenByDescending(e => e.UpdatedAtUtc);
        }
        var list = rows.ToList();
        Entries.Clear();
        foreach (var dto in list.Take(PageSize))
        {
            Entries.Add(new EntryRowViewModel(dto));
        }
        HasMoreEntries = list.Count > Entries.Count;
        // 空态文案（Modules/04 §12）：库为空 vs 筛选无结果
        EntriesEmptyText = list.Count == 0
            ? (string.IsNullOrWhiteSpace(SearchText)
               && (SelectedNav is null || SelectedNav.EntryType is null)
               ? "还没有任何词条——从人物开始搭建设定，点「新建词条」开始。"
               : "没有符合条件的词条——调整筛选或搜索词。")
            : "";
    }

    /// <summary>加载更多（本地分页追加一页）。</summary>
    [RelayCommand]
    private void LoadMoreEntries()
    {
        var shownIds = Entries.Select(r => r.Id).ToHashSet();
        foreach (var dto in _fetched.Where(e => !shownIds.Contains(e.Id)).Take(PageSize))
        {
            Entries.Add(new EntryRowViewModel(dto));
        }
        HasMoreEntries = Entries.Count < _fetched.Count;
    }

    /// <summary>清空全部页面状态（项目关闭/未打开）。</summary>
    private void ClearAll()
    {
        _fetched.Clear();
        Entries.Clear();
        CurrentDetail = null;
        HasMoreEntries = false;
        EntriesEmptyText = "";
    }

    // ============ 词条操作 ============

    /// <summary>选中词条行 → 打开详情（列表点击/双击/回车统一入口）。</summary>
    [RelayCommand]
    private async Task OpenEntryAsync(object? parameter)
    {
        if (parameter is EntryRowViewModel row)
        {
            await OpenEntryAsyncCore(row.Id);
        }
    }

    /// <summary>按词条主键打开详情（关系图跳转/一致性定位/写作台速查共用）。</summary>
    public async Task OpenEntryAsync(int entryId)
    {
        PageTab = 0; // 跳列表页签呈现详情
        await OpenEntryAsyncCore(entryId);
    }

    /// <summary>装载详情 VM（每次打开重建，保证与最新数据一致）。</summary>
    private async Task OpenEntryAsyncCore(int entryId)
    {
        var detail = new EntryDetailViewModel(
            _entries, _mentions, _graph.DbProvider, _dialogs, _log,
            (chapterId, title) => _shell?.JumpToChapter(chapterId, title),
            () =>
            {
                CurrentDetail = null; // 删除完成：清详情并刷新列表（变更广播亦会到达）
                _ = ReloadEntriesAsync(reset: true);
            });
        detail.ToastRequested += (_, message) => _shell?.ShowToast(message, ToastLevel.Error); // 详情侧异常 → 壳层 Toast
        CurrentDetail = detail;
        await detail.LoadAsync(entryId);
    }

    /// <summary>列表行内收藏切换（AD-048；星标按钮 → 服务端落库 → 行数据回填刷新星标）。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteRowAsync(object? parameter)
    {
        if (parameter is not EntryRowViewModel row)
        {
            return;
        }
        try
        {
            // 收藏切换：favorite 0/1（AD-048）
            await _entries.SetFavoriteAsync(row.Id, !row.Dto.Favorite, CancellationToken.None);
            row.Apply(new Mojing.Core.Dtos.EntryDto(row.Id, row.Dto.Type, row.Dto.Name, row.Dto.Summary,
                !row.Dto.Favorite, row.Dto.CreatedAtUtc, row.Dto.UpdatedAtUtc)); // 行就地回填（星标即时反馈）
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>新建词条：名称非空校验 → CreateAsync（服务端按类型自动插入模板字段）→ 刷新 + 直开详情。</summary>
    [RelayCommand]
    private async Task CreateEntryAsync()
    {
        if (!HasProject)
        {
            _shell?.ShowToast("请先在工作台打开项目，再使用设定库。", ToastLevel.Warning);
            return;
        }
        var name = NewEntryName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _shell?.ShowToast("请输入词条名。", ToastLevel.Warning);
            return;
        }
        try
        {
            // 创建词条：插入 Entry + 按类型预置模板字段空值行（Modules/04 §3.3 服务端红线）
            var id = await _entries.CreateAsync(NewEntryType.Value, name, NewEntrySummary.Trim(), CancellationToken.None);
            NewEntryName = "";
            NewEntrySummary = "";
            _ = ReloadEntriesAsync(reset: true);
            await OpenEntryAsync(id); // 新建直达详情（空态头部可编辑 + 模板字段待填，Modules/04 §12）
            _shell?.ShowToast($"已创建{WorldviewTexts.TypeText(NewEntryType.Value)}词条「{name}」，模板字段已就位。");
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error); // 同名允许并存：不拦重名（Modules/04 §9.1）
        }
    }

    /// <summary>切换页内页签（0=词条列表 1=关系图 2=一致性检查）。</summary>
    [RelayCommand]
    private void SwitchPageTab(object? parameter)
    {
        if (int.TryParse(parameter as string, out var index) && index >= 0 && index <= 2)
        {
            PageTab = index;
            if (index == 1 && HasProject)
            {
                _ = _graph.ActivateAsync(); // 切关系图：装载图谱数据
            }
            if (index == 2 && HasProject && !_consistencyPanel.HasResult)
            {
                _ = _consistencyPanel.RunAsync(); // 首次切一致性：自动跑一轮（后续手动重跑）
            }
        }
    }

    /// <summary>未打开项目时引导回工作台（页面初始态，AD-044）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();
}
