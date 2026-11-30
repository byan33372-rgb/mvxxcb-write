using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Search;

/// <summary>
/// 全局搜索域筛选勾选项 VM：一个 SearchDomain 一项（Modules/11 §2 12 域；空选视为全选由查询层承担）。
/// </summary>
public sealed partial class SearchDomainFilterItemVm : ObservableObject
{
    /// <param name="domain">搜索域枚举。</param>
    /// <param name="label">域中文标签（SearchDomainLabels 单一出处）。</param>
    public SearchDomainFilterItemVm(SearchDomain domain, string label)
    {
        Domain = domain;
        Label = label;
    }

    /// <summary>搜索域枚举。</summary>
    public SearchDomain Domain { get; }

    /// <summary>域中文标签。</summary>
    public string Label { get; }

    /// <summary>是否勾选（默认全选，Modules/11 §3 类型筛选）。</summary>
    [ObservableProperty]
    private bool _isChecked = true;
}

/// <summary>
/// 全局搜索结果分组 VM：包装 GlobalSearchGroupDto（按域折叠面板，组头含域内计数徽标，
/// 默认展开有结果的组；单域超时标注"部分结果"，Modules/11 §4/§6）。
/// </summary>
public sealed partial class GlobalSearchGroupVm : ObservableObject
{
    /// <param name="domain">搜索域。</param>
    /// <param name="domainLabel">域中文标签。</param>
    /// <param name="hits">域内命中。</param>
    /// <param name="partial">是否单域超时部分结果。</param>
    public GlobalSearchGroupVm(SearchDomain domain, string domainLabel, IReadOnlyList<GlobalSearchHitDto> hits, bool partial)
    {
        Domain = domain;
        DomainLabel = domainLabel;
        Partial = partial;
        Hits = new ObservableCollection<GlobalSearchHitVm>(hits.Select(h => new GlobalSearchHitVm(h)));
        _isExpanded = Hits.Count > 0; // 默认展开有结果的组（Modules/11 §4）
    }

    /// <summary>搜索域。</summary>
    public SearchDomain Domain { get; }

    /// <summary>域中文标签。</summary>
    public string DomainLabel { get; }

    /// <summary>是否单域超时仅得部分结果（组内"部分结果"标，Modules/11 §6）。</summary>
    public bool Partial { get; }

    /// <summary>域内命中行。</summary>
    public ObservableCollection<GlobalSearchHitVm> Hits { get; }

    /// <summary>组内命中数（组头徽标）。</summary>
    public int Count => Hits.Count;

    /// <summary>组是否有结果（无结果组不渲染，避免空占位）。</summary>
    public bool HasHits => Count > 0;

    /// <summary>分组是否展开（组头点击切换）。</summary>
    [ObservableProperty]
    private bool _isExpanded;
}

/// <summary>
/// 全局搜索结果行 VM：包装 GlobalSearchHitDto 并派生展示字段（Modules/11 §4：
/// 名称/类型徽标/上下文/所在章节或来源；跳转目标由 Shell 按 Domain 路由）。
/// </summary>
public sealed class GlobalSearchHitVm
{
    /// <param name="dto">统一命中数据行。</param>
    public GlobalSearchHitVm(GlobalSearchHitDto dto) => Raw = dto;

    /// <summary>原始数据行（跳转路由读取 Domain/ObjectId/ChapterId/Offset/Length）。</summary>
    public GlobalSearchHitDto Raw { get; }

    /// <summary>结果名称（章名/素材名/词条名/卡名/伏笔名）。</summary>
    public string Title => string.IsNullOrWhiteSpace(Raw.Title) ? "（未命名）" : Raw.Title;

    /// <summary>类型徽标文本（域中文标签；摘录/别名前缀已在 Context 标注）。</summary>
    public string DomainLabel => Raw.DomainLabel;

    /// <summary>上下文片段（命中词前后各约 40 字符）。</summary>
    public string Context => Raw.Context;

    /// <summary>所在位置文本：正文/批注域带偏移，其余域仅类型（Modules/11 §4 展示口径）。</summary>
    public string LocationText => Raw.Offset is int off
        ? $"偏移 {off} 起"
        : Raw.ChapterId is int cid
            ? $"章 #{cid}"
            : string.Empty;

    /// <summary>是否有偏移定位信息（位置列显隐）。</summary>
    public bool HasLocation => LocationText.Length > 0;
}

/// <summary>
/// 全局搜索页 VM（所属 Mojing.App/Modules/Search，M11 全量，Modules/11）。
/// 职责：关键词 300ms 防抖 → IGlobalSearchService.SearchAsync（12 域聚合，域勾选筛选、精确匹配、含别名）→
/// 按域分组呈现；结果行点击经壳层按 Domain 路由跳转（正文/章节/批注跳章定位、素材/词条/剧情卡/伏笔各归其位）。
/// 页面八态（Modules/11 §8，AD-044）：初始（未打开项目引导）/ 正常 / 空（未输入引导 + 无结果建议）/ 加载 / 错误 / 选择。
/// 边界：不做分页（服务 Limit 每域 20 条满足首屏；"加载更多"留待后续批次）；取消经 CancellationTokenSource 传递。
/// </summary>
public partial class GlobalSearchViewModel : ObservableObject
{
    /// <summary>防抖窗口（Modules/11 §7：输入 300ms 防抖，与编辑器字数计数同口径）。</summary>
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>每域返回上限（首屏固定值；分页增量为后续批次）。</summary>
    private const int LimitPerDomain = 20;

    private readonly IGlobalSearchService _search;   // 12 域聚合搜索服务（Mojing.Data.Search）
    private readonly ILogWriter _log;                // 应用日志
    private MainWindowViewModel? _shell;             // 壳层引用（跳转路由/项目上下文，组装根回填）
    private readonly DispatcherTimer _debounceTimer; // 关键词/筛选变化 300ms 防抖计时器（UI 线程）
    private CancellationTokenSource? _cts;           // 当前查询取消源（新查询取消前次，Modules/11 §7）

    /// <param name="search">全局搜索聚合服务。</param>
    /// <param name="log">应用日志器。</param>
    public GlobalSearchViewModel(IGlobalSearchService search, ILogWriter log)
    {
        _search = search;
        _log = log;

        // 域筛选 12 项（默认全选；标签取 SearchDomainLabels 单一出处，Modules/11 §2）
        DomainFilters = new ObservableCollection<SearchDomainFilterItemVm>(
            Enum.GetValues<SearchDomain>().Select(d => new SearchDomainFilterItemVm(d, SearchDomainLabels.LabelOf(d))));

        // 300ms 防抖：到点执行一次聚合查询（查询期间再次输入即取消前次）
        _debounceTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = DebounceInterval };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            _ = RunSearchAsync();
        };
    }

    /// <summary>
    /// 组装根建立壳层引用：跳转路由 + 项目上下文跟随。
    /// 本 VM 与壳层同为应用级单例（生命周期一致），订阅不退订不构成泄漏（注释纪律：明示机制）。
    /// </summary>
    public void SetShell(MainWindowViewModel shell)
    {
        _shell = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
        SyncProjectState();
    }

    /// <summary>页面激活（壳层每次切入调用）：按项目状态刷新输入可用性与结果区。</summary>
    public void Activate() => SyncProjectState();

    /// <summary>壳层项目上下文变化 → 刷新"未打开项目"引导态。</summary>
    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(MainWindowViewModel.CurrentProjectName), StringComparison.Ordinal))
        {
            SyncProjectState();
        }
    }

    /// <summary>按壳层当前项目状态同步页面初始态（Modules/11 §8：未打开项目 = 输入禁用 + 引导）。</summary>
    private void SyncProjectState()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        if (!opened)
        {
            _debounceTimer.Stop();
            Groups.Clear();
            TotalHits = 0;
            StatusText = "";
            ErrorText = "";
        }
    }

    // ============ 查询条件 ============

    /// <summary>是否已打开项目（未打开时输入禁用 + 引导态）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>搜索关键词（300ms 防抖提交）。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>精确匹配（FTS 域短语查询；LIKE 域等价包含，Modules/11 §3 界面如实标注）。</summary>
    [ObservableProperty]
    private bool _exactMatch;

    /// <summary>词条域含别名检索（EntryAlias；别名命中在 Context 标注，Modules/11 §3）。</summary>
    [ObservableProperty]
    private bool _includeAlias = true;

    /// <summary>域筛选 12 项（默认全选；空选视为全选）。</summary>
    public ObservableCollection<SearchDomainFilterItemVm> DomainFilters { get; }

    // ============ 查询状态（页面八态承载） ============

    /// <summary>查询进行中（加载态提示）。</summary>
    [ObservableProperty]
    private bool _isSearching;

    /// <summary>全部域命中合计（状态条徽标）。</summary>
    [ObservableProperty]
    private int _totalHits;

    /// <summary>状态条文本（"共 n 条结果"）。</summary>
    [ObservableProperty]
    private string _statusText = "";

    /// <summary>错误态文本（整页失败时呈现；单域失败由服务转为部分结果，不整页报错）。</summary>
    [ObservableProperty]
    private string _errorText = "";

    /// <summary>按域分组结果（组头折叠；无命中组不渲染）。</summary>
    [ObservableProperty]
    private ObservableCollection<GlobalSearchGroupVm> _groups = new();

    /// <summary>是否呈现无结果空态（已输入且查询完成但 0 命中）。</summary>
    public bool ShowNoResult => HasProject && !IsSearching && ErrorText.Length == 0 && SearchText.Trim().Length > 0 && TotalHits == 0;

    // ============ 输入联动 ============

    /// <summary>关键词变化 → 重启 300ms 防抖（Modules/11 §7）；清空立即复位结果区。</summary>
    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowNoResult));
        if (!HasProject)
        {
            return;
        }
        _debounceTimer.Stop();
        if (string.IsNullOrWhiteSpace(value))
        {
            Groups.Clear(); // 清空输入：结果区复位（Esc 语义，Modules/11 §8）
            TotalHits = 0;
            StatusText = "";
            ErrorText = "";
            return;
        }
        _debounceTimer.Start();
    }

    /// <summary>精确匹配/含别名/域勾选变化 → 重启防抖（与关键词变更同一提交口径）。</summary>
    partial void OnExactMatchChanged(bool value) => RestartDebounceIfInput();

    partial void OnIncludeAliasChanged(bool value) => RestartDebounceIfInput();

    /// <summary>域勾选变化入口（XAML CheckBox Checked/Unchecked 绑定命令）：重启防抖。</summary>
    [RelayCommand]
    private void DomainFilterChanged() => RestartDebounceIfInput();

    /// <summary>有输入时重启防抖（筛选变化复用同一提交窗口）。</summary>
    private void RestartDebounceIfInput()
    {
        if (!HasProject || string.IsNullOrWhiteSpace(SearchText))
        {
            return;
        }
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    // ============ 查询执行 ============

    /// <summary>执行聚合查询：取消前次 → 勾选域并行检索 → 按域分组呈现（Modules/11 §6/§7）。</summary>
    private async Task RunSearchAsync()
    {
        var keyword = SearchText.Trim();
        if (!HasProject || keyword.Length == 0)
        {
            return;
        }
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IsSearching = true;
        ErrorText = "";
        OnPropertyChanged(nameof(ShowNoResult));
        try
        {
            // 域筛选：勾选域传列表；空选视为全选（服务契约：null/空 = 全部 12 域）
            var domains = DomainFilters.Where(d => d.IsChecked).Select(d => d.Domain).ToList();
            var query = new GlobalSearchQuery(keyword, domains.Count == 0 ? null : domains, ExactMatch, IncludeAlias, LimitPerDomain);
            var result = await _search.SearchAsync(query, token);
            if (token.IsCancellationRequested)
            {
                return; // 已被更新的查询取代：丢弃本次结果
            }
            Groups.Clear();
            foreach (var group in result.Groups.Where(g => g.Hits.Count > 0))
            {
                Groups.Add(new GlobalSearchGroupVm(group.Domain, group.DomainLabel, group.Hits, group.Partial));
            }
            TotalHits = result.TotalHits;
            StatusText = result.TotalHits > 0 ? $"共 {result.TotalHits} 条结果" : "";
            _log.Info("GlobalSearch", $"搜索「{keyword}」：{result.TotalHits} 条（{Groups.Count} 个有结果域）");
        }
        catch (OperationCanceledException)
        {
            // 防抖窗口内再次输入取消前次查询：属正常流程，不呈现错误
        }
        catch (Mojing.Core.MojingException ex)
        {
            ErrorText = ex.UserMessage;
        }
        catch (Exception ex)
        {
            ErrorText = "搜索失败：请查看日志后重试（也可在数据管理页检查索引）。";
            _log.Error("GlobalSearch", "聚合搜索失败", ex);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsSearching = false;
                OnPropertyChanged(nameof(ShowNoResult));
            }
        }
    }

    /// <summary>立即搜索（跳过防抖；回车提交用）。</summary>
    [RelayCommand]
    private async Task SearchNowAsync()
    {
        if (!HasProject || string.IsNullOrWhiteSpace(SearchText))
        {
            return;
        }
        _debounceTimer.Stop();
        await RunSearchAsync();
    }

    /// <summary>清空（Esc 语义，Modules/11 §8）：复位关键词与结果区。</summary>
    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = "";
    }

    // ============ 结果跳转（Modules/11 §4 路由表） ============

    /// <summary>
    /// 点击结果行 → 按域路由跳转：正文/章节/批注 → 跳章定位（含偏移选区）；
    /// 素材 → 素材中心定位；词条六域 → 设定库详情；剧情卡 → 剧情板定位；伏笔 → 伏笔页签定位。
    /// </summary>
    [RelayCommand]
    private async Task OpenResultAsync(object? parameter)
    {
        if (parameter is not GlobalSearchHitVm hit || _shell is null)
        {
            return;
        }
        switch (hit.Raw.Domain)
        {
            case SearchDomain.ChapterBody:
            case SearchDomain.ChapterTitle:
            case SearchDomain.Annotation:
                if (hit.Raw.ChapterId is int chapterId && chapterId > 0)
                {
                    await _shell.JumpToChapterWithOffsetAsync(chapterId, hit.Raw.Offset, hit.Raw.Length);
                }
                else
                {
                    _shell.ShowToast("该结果无可跳转章节（可能已被删除）。", ToastLevel.Warning);
                }
                break;

            case SearchDomain.Material:
                await _shell.JumpToMaterialAsync(hit.Raw.ObjectId);
                break;

            case SearchDomain.PlotCard:
                await _shell.JumpToPlotCardAsync(hit.Raw.ObjectId);
                break;

            case SearchDomain.Foreshadow:
                await _shell.JumpToForeshadowAsync(hit.Raw.ObjectId);
                break;

            default:
                // 词条六域（EntryCharacter/Location/Organization/Item/Event/Concept）：统一进设定库详情
                _shell.OpenEntryInWorldview((int)hit.Raw.ObjectId);
                break;
        }
    }
}
