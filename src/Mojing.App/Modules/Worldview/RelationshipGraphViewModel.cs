using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Services;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 关系图页 VM（所属 Mojing.App/Modules/Worldview，Agent06 M4；Modules/05 关系图设计）：
/// EntryRelation 的只读投影——节点=词条、边=类型化语义关系；中心词条 + 度数闭包（1/2 度）取数，
/// 力导向布局后台迭代（每 30ms 快照调度回 UI，Modules/05 §3），视图平移/缩放为纯视图态不落库。
/// 红线：对数据完全只读，关系增删改唯一入口在词条详情页（Modules/05 §4.2）。
/// </summary>
public partial class RelationshipGraphViewModel : ObservableObject
{
    /// <summary>逻辑画布尺寸（布局坐标系；视图缩放/平移基于此坐标，与窗口大小解耦）。</summary>
    public const double CanvasWidth = 1200;

    public const double CanvasHeight = 900;

    /// <summary>布局迭代上限（300 轮，Modules/05 §3）。</summary>
    private const int MaxIterations = 300;

    /// <summary>快照调度间隔（30ms，>50ms 规则取整）。</summary>
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMilliseconds(30);

    /// <summary>节点数防线（>150 提示降质；>500 拒绝绘制，Modules/05 §2.2 性能红线）。</summary>
    private const int WarnNodes = 150;

    private const int MaxNodes = 500;

    private readonly IEntryService _entries;          // 词条服务（GetRelationsAsync 只读取边）
    private readonly ILogWriter _log;                 // 应用日志
    private MainWindowViewModel? _shell;              // 壳层引用（Toast）

    private List<EntryDto> _allEntries = new();       // 全量词条（≤200；中心候选与节点解析用）
    private Dictionary<int, List<EntryRelationDto>> _relationsByEntry = new(); // 出边缓存（本页激活期有效）
    private CancellationTokenSource? _layoutCts;      // 布局迭代取消令牌（重建时取消旧迭代）
    private Func<int, Task>? _openEntryRequested;     // 节点跳详情回调（父页注入：切列表页签并开详情）

    /// <param name="entries">词条服务。</param>
    /// <param name="dbProvider">当前项目库提供方（附件根定位由详情 VM 复用）。</param>
    /// <param name="log">应用日志器。</param>
    public RelationshipGraphViewModel(IEntryService entries, IProjectDbProvider dbProvider, ILogWriter log)
    {
        _entries = entries;
        DbProvider = dbProvider;
        _log = log;

        // 度数选项（1 度闭包默认，可扩 2 度，Modules/05 §4.4）
        DegreeOptions.Add("1 度");
        DegreeOptions.Add("2 度");
        // 类型筛选（全部 + 六类，Modules/05 §2.2 按类型范围）
        TypeOptions.Add("全部类型");
        foreach (var t in WorldviewTexts.EntryTypes)
        {
            TypeOptions.Add(WorldviewTexts.TypeText(t));
        }
        // 关系类型筛选（全部 + 10 枚举显示名，Modules/05 §4.3 临时隐藏不重查库）
        RelTypeOptions.Add("全部关系");
        foreach (var t in WorldviewTexts.RelationTypes)
        {
            RelTypeOptions.Add(WorldviewTexts.RelationText(t));
        }
        _selectedDegree = DegreeOptions[0];
        _selectedType = TypeOptions[0];
        _selectedRelType = RelTypeOptions[0];

        // 变更防抖：EntriesChanged(Deleted/RelationChanged) 到达 1s 后重载（Modules/05 §5）
        _changeDebounce = new System.Windows.Threading.DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _changeDebounce.Tick += OnChangeDebounceTick;
    }

    /// <summary>当前项目库提供方（详情 VM 构造复用，避免二次解析）。</summary>
    public IProjectDbProvider DbProvider { get; }

    /// <summary>父页注入的跳详情回调（entryId；WorldviewViewModel.SetShell 时装配）。</summary>
    public void SetOpenEntryRequested(Func<int, Task> callback) => _openEntryRequested = callback;

    /// <summary>壳层引用回填（Toast）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ============ 页面状态 ============

    /// <summary>图谱装载中（画布中央转圈，Modules/05 §6 加载态）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>布局迭代进行中（可交互；完成即灭）。</summary>
    [ObservableProperty]
    private bool _isLayoutRunning;

    /// <summary>图谱为空（无任何语义关系的空态引导，Modules/05 §6 空态）。</summary>
    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>节点数超 150 的降质提示横幅（非阻断，Modules/05 §2.2）。</summary>
    [ObservableProperty]
    private string _warnText = "";

    /// <summary>计数文本（"当前 N 节点 / M 边"，Modules/05 §4.3）。</summary>
    [ObservableProperty]
    private string _countText = "";

    /// <summary>选中节点（点击浮出词条卡；null=未选中）。</summary>
    [ObservableProperty]
    private GraphNodeViewModel? _selectedNode;

    /// <summary>中心词条候选（全量词条下拉；变更 → 重建图谱）。</summary>
    public ObservableCollection<EntryDto> CenterOptions { get; } = new();

    /// <summary>当前中心词条（null=未选定，取首个有关系的词条兜底）。</summary>
    [ObservableProperty]
    private EntryDto? _centerEntry;

    /// <summary>度数选项。</summary>
    public ObservableCollection<string> DegreeOptions { get; } = new();

    /// <summary>所选度数（"1 度"/"2 度"）。</summary>
    [ObservableProperty]
    private string _selectedDegree;

    /// <summary>类型筛选选项。</summary>
    public ObservableCollection<string> TypeOptions { get; } = new();

    /// <summary>所选类型筛选。</summary>
    [ObservableProperty]
    private string _selectedType;

    /// <summary>关系类型筛选选项。</summary>
    public ObservableCollection<string> RelTypeOptions { get; } = new();

    /// <summary>所选关系类型筛选（临时隐藏可见边，不重查库，Modules/05 §4.3）。</summary>
    [ObservableProperty]
    private string _selectedRelType;

    /// <summary>是否显示边标签（>150 节点降质自动关闭，用户可再开）。</summary>
    [ObservableProperty]
    private bool _showLabels = true;

    partial void OnCenterEntryChanged(EntryDto? value) => _ = RebuildAsync();

    partial void OnSelectedDegreeChanged(string value) => _ = RebuildAsync();

    partial void OnSelectedTypeChanged(string value) => _ = RebuildAsync();

    /// <summary>关系类型筛选变化：仅切换边可见性（不重查库、不重排布局，Modules/05 §4.3）。</summary>
    partial void OnSelectedRelTypeChanged(string value) => ApplyRelTypeFilter();

    // ============ 图集合 ============

    /// <summary>图节点（Canvas 定位渲染）。</summary>
    public ObservableCollection<GraphNodeViewModel> Nodes { get; } = new();

    /// <summary>图边（连线 + 标签 + 箭头渲染）。</summary>
    public ObservableCollection<GraphEdgeViewModel> Edges { get; } = new();

    // ============ 数据装载 ============

    /// <summary>页签切入/手动刷新入口：装载词条全集与关系缓存，确定中心词条并重建图谱。</summary>
    public async Task ActivateAsync()
    {
        IsBusy = true;
        try
        {
            // 全量词条（≤200）：中心候选 + 关系查询域（Modules/05 §7 打开页面恒为毫秒级查询）
            _allEntries = (await _entries.SearchAsync("", null, CancellationToken.None)).ToList();
            CenterOptions.Clear();
            foreach (var e in _allEntries)
            {
                CenterOptions.Add(e);
            }
            // 关系缓存：逐词条取合并关系，仅保留出边（每条关系恰有一个 from，覆盖全图不重复）
            _relationsByEntry.Clear();
            foreach (var e in _allEntries)
            {
                var relations = await _entries.GetRelationsAsync(e.Id, CancellationToken.None);
                _relationsByEntry[e.Id] = relations.Where(r => r.IsOutgoing).ToList();
            }

            // 中心兜底：上次中心仍在则保留；否则取首个参与关系的词条
            if (CenterEntry is not null && _allEntries.Any(e => e.Id == CenterEntry.Id))
            {
                // 保留现中心（OnCenterEntryChanged 不会触发）
            }
            else
            {
                var first = _allEntries.FirstOrDefault(e => _relationsByEntry.TryGetValue(e.Id, out var rels) && rels.Count > 0)
                            ?? _allEntries.FirstOrDefault();
                CenterEntry = first; // null 时 Rebuild 呈现空态
            }
            await RebuildAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "装载关系图数据失败", ex);
            _shell?.ShowToast("关系数据加载失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>词条变更广播转发入口（父页 Receive 调用）：删除/关系变更 → 防抖重建图谱（Modules/05 §5 刷新触发）。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _changeDebounce; // 变更防抖计时器（1s）

    public void HandleEntriesChanged(EntryChangeKind kind)
    {
        if (kind is not (EntryChangeKind.Deleted or EntryChangeKind.RelationChanged or EntryChangeKind.Created))
        {
            return; // 其余 Kind 仅影响节点文本/收藏，不触发重查（Modules/05 §5）
        }
        _changeDebounce.Stop();
        _changeDebounce.Start();
    }

    /// <summary>变更防抖到点：重载数据与图谱（页面已关闭时由父页退订保证不再到达）。</summary>
    private void OnChangeDebounceTick(object? sender, EventArgs e)
    {
        _changeDebounce.Stop();
        _ = ActivateAsync();
    }

    /// <summary>重建图谱：按中心+度数+类型取闭包 → 构建节点/边 → 力导向布局（中心/度数/类型变化联动入口）。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    public async Task RebuildAsync()
    {
        IsBusy = true;
        try
        {
            Nodes.Clear();
            Edges.Clear();
            SelectedNode = null;
            WarnText = "";

            if (CenterEntry is null)
            {
                IsEmpty = true;
                CountText = "0 节点 / 0 边";
                return;
            }

            // —— 1. 全量边集（出边缓存，含全部类型：闭包按全量边计算，筛选仅影响可见性）——
            var edges = _relationsByEntry
                .SelectMany(kv => kv.Value)
                .Where(r => _allEntries.Any(e => e.Id == r.ToEntryId)) // 防御：对端词条须存在
                .ToList();

            // —— 2. 中心 + N 度闭包（无向 BFS；Modules/05 §4.4）——
            var centerId = CenterEntry.Id;
            var nodeIds = new HashSet<int> { centerId };
            var adjacency = new Dictionary<int, List<int>>();
            foreach (var r in edges)
            {
                adjacency.TryAdd(r.FromEntryId, new List<int>());
                adjacency.TryAdd(r.ToEntryId, new List<int>());
                adjacency[r.FromEntryId].Add(r.ToEntryId);
                adjacency[r.ToEntryId].Add(r.FromEntryId);
            }
            var degrees = SelectedDegree.StartsWith("2") ? 2 : 1;
            var frontier = new HashSet<int> { centerId };
            for (var d = 0; d < degrees; d++)
            {
                var next = new HashSet<int>();
                foreach (var id in frontier)
                {
                    foreach (var nb in adjacency.GetValueOrDefault(id, new List<int>()))
                    {
                        if (nodeIds.Add(nb))
                        {
                            next.Add(nb);
                        }
                    }
                }
                frontier = next;
            }

            // —— 3. 类型筛选（范围模式叠加，Modules/05 §2.2；中心词条始终保留）——
            var typeValue = TypeToValue(SelectedType);
            if (typeValue is not null)
            {
                nodeIds = nodeIds
                    .Where(id => id == centerId || string.Equals(FindEntry(id)?.Type, typeValue, StringComparison.Ordinal))
                    .ToHashSet();
            }

            // —— 4. 节点数防线（Modules/05 §2.2：>150 提示降质；>500 拒绝绘制）——
            if (nodeIds.Count > MaxNodes)
            {
                IsEmpty = false;
                WarnText = $"节点过多（{nodeIds.Count} > {MaxNodes}），已拒绝绘制——请收窄中心/度数/类型范围。";
                CountText = $"{nodeIds.Count} 节点（超限未绘制）";
                _shell?.ShowToast("关系图节点过多，请收窄范围后再绘制。", ToastLevel.Warning);
                return;
            }

            // —— 5. 构建节点与边 VM（节点名/类型实时来自词条全集）——
            foreach (var id in nodeIds)
            {
                var e = FindEntry(id);
                if (e is not null)
                {
                    Nodes.Add(new GraphNodeViewModel(e, id == centerId));
                }
            }
            var nodeMap = Nodes.ToDictionary(n => n.EntryId);
            foreach (var r in edges)
            {
                if (nodeMap.ContainsKey(r.FromEntryId) && nodeMap.ContainsKey(r.ToEntryId))
                {
                    Edges.Add(new GraphEdgeViewModel(nodeMap[r.FromEntryId], nodeMap[r.ToEntryId], r));
                }
            }

            // 大图降质：>150 隐藏标签并提示（用户可手动再开）
            ShowLabels = Nodes.Count <= WarnNodes;
            WarnText = Nodes.Count > WarnNodes
                ? $"节点较多（{Nodes.Count} > {WarnNodes}），已隐藏关系标签——建议按类型/中心词条收窄范围。"
                : "";

            IsEmpty = Nodes.Count == 0;
            CountText = $"{Nodes.Count} 节点 / {Edges.Count} 边";
            OnPropertyChanged(nameof(IsEmpty));

            if (Nodes.Count > 0)
            {
                RunForceLayout(); // 力导向布局（后台迭代，Modules/05 §3）
            }
            ApplyRelTypeFilter(); // 按当前筛选呈现可见边
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "重建关系图失败", ex);
            _shell?.ShowToast("关系图构建失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>类型筛选显示名 → 枚举值（"全部类型"返回 null 不过滤）。</summary>
    private static string? TypeToValue(string display) => display switch
    {
        "全部类型" => null,
        "人物" => "Character",
        "地点" => "Location",
        "组织" => "Organization",
        "物品" => "Item",
        "事件" => "Event",
        "概念" => "Concept",
        _ => null,
    };

    /// <summary>按主键查词条（全集缓存内；不存在返回 null）。</summary>
    private EntryDto? FindEntry(int id) => _allEntries.FirstOrDefault(e => e.Id == id);

    /// <summary>关系类型筛选 → 边可见性切换（临时隐藏，不重查库，Modules/05 §4.3）。</summary>
    private void ApplyRelTypeFilter()
    {
        foreach (var edge in Edges)
        {
            edge.IsVisible = SelectedRelType == "全部关系"
                || WorldviewTexts.RelationText(edge.RelType) == SelectedRelType;
        }
        var visibleCount = Edges.Count(e => e.IsVisible);
        CountText = $"{Nodes.Count} 节点 / {visibleCount} 边";
    }

    // ============ 力导向布局（Modules/05 §3 简化 FR） ============

    /// <summary>
    /// 力导向布局：初始化圆环 → 后台迭代 300 轮（斥力+引力+中心牵引+位移限幅）→ 每 30ms 快照调度回 UI。
    /// 纯内存计算，不持数据库连接；迭代期间页面可交互（Modules/05 §3 红线）。
    /// </summary>
    private void RunForceLayout()
    {
        _layoutCts?.Cancel();
        _layoutCts = new CancellationTokenSource();
        var token = _layoutCts.Token;

        // 迭代态：节点坐标工作副本（脱离 ObservableCollection 在后台线程安全计算）
        var work = Nodes.Select(n => (Vm: n, X: n.X, Y: n.Y)).ToList();
        var nodeIndex = work.Select((w, i) => (w.Vm.EntryId, i)).ToDictionary(p => p.EntryId, p => p.i);
        var workEdges = Edges
            .Select(e => (From: nodeIndex.GetValueOrDefault(e.From.EntryId, -1), To: nodeIndex.GetValueOrDefault(e.To.EntryId, -1)))
            .Where(p => p.From >= 0 && p.To >= 0)
            .GroupBy(p => (Math.Min(p.From, p.To), Math.Max(p.From, p.To))) // 同对多边按边数加权（Modules/05 §3）
            .Select(g => (A: g.Key.Item1, B: g.Key.Item2, Weight: g.Count()))
            .ToList();

        var cx = CanvasWidth / 2;
        var cy = CanvasHeight / 2;
        var rng = new Random(2026); // 固定种子：同图布局稳定可复现
        var radius = Math.Min(CanvasWidth, CanvasHeight) * 0.35;

        IsLayoutRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                // 初始化：节点随机布于画布圆环（避免重叠聚团，Modules/05 §3）
                for (var i = 0; i < work.Count; i++)
                {
                    var angle = 2 * Math.PI * i / Math.Max(1, work.Count);
                    work[i] = (work[i].Vm, cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
                }
                var k = Math.Sqrt(CanvasWidth * CanvasHeight / Math.Max(1, work.Count)) * 0.85; // 理想边长
                var maxStep = Math.Min(CanvasWidth, CanvasHeight) * 0.02; // 位移限幅：防震荡（Modules/05 §3）
                var snapshotWatch = Stopwatch.StartNew();
                var dispatchSnapshot = () =>
                {
                    var snap = work.Select(w => (w.Vm, w.X, w.Y)).ToArray();
                    Dispatcher.Invoke(() =>
                    {
                        foreach (var (vm, x, y) in snap)
                        {
                            vm.SetPosition(x, y); // UI 线程回写节点坐标（触发边几何联动）
                        }
                    });
                    snapshotWatch.Restart();
                };

                for (var iter = 0; iter < MaxIterations && !token.IsCancellationRequested; iter++)
                {
                    var totalDisp = 0.0;
                    // 每轮力累积（斥力 O(n²)：节点 ≤150 舒适区，Modules/05 §7）
                    var fx = new double[work.Count];
                    var fy = new double[work.Count];
                    for (var i = 0; i < work.Count; i++)
                    {
                        for (var j = i + 1; j < work.Count; j++)
                        {
                            var dx = work[i].X - work[j].X;
                            var dy = work[i].Y - work[j].Y;
                            var dist = Math.Max(20, Math.Sqrt(dx * dx + dy * dy));
                            var repulse = k * k / dist; // 斥力 ∝ k²/dist
                            var ux = dx / dist;
                            var uy = dy / dist;
                            fx[i] += ux * repulse; fy[i] += uy * repulse;
                            fx[j] -= ux * repulse; fy[j] -= uy * repulse;
                        }
                    }
                    // 引力：相连节点对 ∝ dist/k（同对多边按边数加权）
                    foreach (var (a, b, weight) in workEdges)
                    {
                        var dx = work[b].X - work[a].X;
                        var dy = work[b].Y - work[a].Y;
                        var dist = Math.Max(20, Math.Sqrt(dx * dx + dy * dy));
                        var attract = dist / k * weight;
                        var ux = dx / dist;
                        var uy = dy / dist;
                        fx[a] += ux * attract; fy[a] += uy * attract;
                        fx[b] -= ux * attract; fy[b] -= uy * attract;
                    }
                    // 中心牵引 + 位移限幅
                    for (var i = 0; i < work.Count; i++)
                    {
                        fx[i] += (cx - work[i].X) * 0.02;
                        fy[i] += (cy - work[i].Y) * 0.02;
                        var step = Math.Sqrt(fx[i] * fx[i] + fy[i] * fy[i]);
                        if (step > maxStep)
                        {
                            fx[i] = fx[i] / step * maxStep;
                            fy[i] = fy[i] / step * maxStep;
                        }
                        var (vm, x, y) = work[i];
                        work[i] = (vm,
                            Math.Clamp(x + fx[i], 40, CanvasWidth - 40),
                            Math.Clamp(y + fy[i], 30, CanvasHeight - 30));
                        totalDisp += Math.Sqrt(fx[i] * fx[i] + fy[i] * fy[i]);
                    }
                    // 快照调度：每 30ms 把当前坐标回 UI（>50ms 规则，Modules/05 §3）
                    if (snapshotWatch.ElapsedMilliseconds >= SnapshotInterval.TotalMilliseconds)
                    {
                        dispatchSnapshot();
                    }
                    if (totalDisp < 0.5)
                    {
                        break; // 收敛判定：总位移小于阈值即停（Modules/05 §3）
                    }
                    await Task.Delay(4, token); // 让出 CPU（可取消点）
                }
                dispatchSnapshot(); // 终态快照：确保最后坐标落地
            }
            catch (OperationCanceledException)
            {
                // 重建取消旧布局：静默退出（新布局接手）
            }
            catch (Exception ex)
            {
                _log.Error("Worldview", "力导向布局迭代失败", ex);
            }
            finally
            {
                Dispatcher.Invoke(() => IsLayoutRunning = false);
            }
        }, token);
    }

    /// <summary>复位视图（缩放/平移归位）：由视图层调用（纯视图态，Modules/05 §4.1）。</summary>
    public event EventHandler? ResetViewRequested;

    /// <summary>触发视图复位。</summary>
    public void ResetView() => ResetViewRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>手动刷新（工具条"刷新数据"按钮）：重查词条与关系数据并重建图谱。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private Task RefreshDataAsync() => ActivateAsync();

    /// <summary>选中节点（点击节点浮出词条卡；null=清除选择，Modules/05 §4.1）。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SelectNode(GraphNodeViewModel? node) => SelectedNode = node;

    /// <summary>选中节点卡片"打开详情"：经父页回调切列表页签并装载详情。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    public async Task OpenSelectedAsync()
    {
        if (SelectedNode is { } node && _openEntryRequested is not null)
        {
            await _openEntryRequested(node.EntryId);
        }
    }

    private Dispatcher Dispatcher => System.Windows.Application.Current?.Dispatcher
        ?? throw new InvalidOperationException("应用尚未启动，无法调度 UI 线程。");
}

/// <summary>
/// 图节点 VM：词条只读投影 + 布局坐标（X/Y 为 ViewModel 视图态，会话结束即弃，绝不回写数据库——Modules/05 §4.1 红线）。
/// </summary>
public partial class GraphNodeViewModel : ObservableObject
{
    /// <param name="entry">词条数据行。</param>
    /// <param name="isCenter">是否范围中心词条（2px 强调描边）。</param>
    public GraphNodeViewModel(EntryDto entry, bool isCenter)
    {
        EntryId = entry.Id;
        Name = entry.Name;
        TypeText = WorldviewTexts.TypeText(entry.Type);
        BrushKey = WorldviewTexts.TypeBrushKey(entry.Type);
        Summary = entry.Summary;
        Favorite = entry.Favorite;
        IsCenter = isCenter;
    }

    /// <summary>词条主键（跳详情定位键）。</summary>
    public int EntryId { get; }

    /// <summary>词条名。</summary>
    public string Name { get; }

    /// <summary>类型中文。</summary>
    public string TypeText { get; }

    /// <summary>类型画刷资源键（左侧竖条着色）。</summary>
    public string BrushKey { get; }

    /// <summary>一句话摘要（词条卡展示）。</summary>
    public string Summary { get; }

    /// <summary>收藏标记（节点右上角星标）。</summary>
    public bool Favorite { get; }

    /// <summary>是否中心节点。</summary>
    public bool IsCenter { get; }

    /// <summary>布局 X（逻辑画布坐标）。</summary>
    [ObservableProperty]
    private double _x;

    /// <summary>布局 Y（逻辑画布坐标）。</summary>
    [ObservableProperty]
    private double _y;

    /// <summary>位置回写（布局快照调度统一入口；触发依赖该坐标的派生属性联动）。</summary>
    public void SetPosition(double x, double y)
    {
        X = x;
        Y = y;
    }

    /// <summary>坐标变化 → 边几何联动（图边订阅节点属性通知重算端点）。</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(X) or nameof(Y) or null)
        {
            PositionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>位置变化事件（关联边订阅）。</summary>
    public event EventHandler? PositionChanged;
}

/// <summary>
/// 图边 VM：连线几何由两端节点坐标派生（端点/中点/角度随节点联动），关系标签=rel_text 优先否则类型显示名（Modules/05 §2.1）。
/// </summary>
public sealed partial class GraphEdgeViewModel : ObservableObject
{
    /// <param name="from">发起端节点。</param>
    /// <param name="to">指向端节点。</param>
    /// <param name="relation">关系数据行。</param>
    public GraphEdgeViewModel(GraphNodeViewModel from, GraphNodeViewModel to, EntryRelationDto relation)
    {
        _from = from;
        _to = to;
        From = from;
        To = to;
        RelType = relation.RelType;
        Bidirectional = relation.Bidirectional;
        // 标签：rel_text 非空优先，否则 rel_type 显示名（Modules/05 §2.1 边标签规则）
        Label = string.IsNullOrWhiteSpace(relation.RelText)
            ? WorldviewTexts.RelationText(relation.RelType)
            : relation.RelText;
        // 方向标注（对称线无箭头，Modules/05 §2.1）
        DirectionText = relation.Bidirectional ? "对称" : $"{relation.FromName} → {relation.ToName}";
        from.PositionChanged += OnEndpointMoved;
        to.PositionChanged += OnEndpointMoved;
    }

    private readonly GraphNodeViewModel _from; // 发起端节点引用
    private readonly GraphNodeViewModel _to;   // 指向端节点引用

    /// <summary>发起端节点。</summary>
    public GraphNodeViewModel From { get; }

    /// <summary>指向端节点。</summary>
    public GraphNodeViewModel To { get; }

    /// <summary>关系类型值（筛选键）。</summary>
    public string RelType { get; }

    /// <summary>是否对称（对称线无箭头）。</summary>
    public bool Bidirectional { get; }

    /// <summary>边标签文本。</summary>
    public string Label { get; }

    /// <summary>方向说明（点击浮层用）。</summary>
    public string DirectionText { get; }

    /// <summary>是否可见（关系类型筛选临时隐藏，Modules/05 §4.3）。</summary>
    [ObservableProperty]
    private bool _isVisible = true;

    /// <summary>连线起点 X。</summary>
    public double X1 => _from.X;

    /// <summary>连线起点 Y。</summary>
    public double Y1 => _from.Y;

    /// <summary>连线终点 X。</summary>
    public double X2 => _to.X;

    /// <summary>连线终点 Y。</summary>
    public double Y2 => _to.Y;

    /// <summary>边中点 X（标签定位）。</summary>
    public double MidX => (_from.X + _to.X) / 2;

    /// <summary>边中点 Y（标签定位）。</summary>
    public double MidY => (_from.Y + _to.Y) / 2;

    /// <summary>连线角度（度；箭头旋转用）。</summary>
    public double Angle => Math.Atan2(_to.Y - _from.Y, _to.X - _from.X) * 180 / Math.PI;

    /// <summary>端点移动 → 全部派生几何重算（一次通知唤醒端点/中点/角度）。</summary>
    private void OnEndpointMoved(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(X1));
        OnPropertyChanged(nameof(Y1));
        OnPropertyChanged(nameof(X2));
        OnPropertyChanged(nameof(Y2));
        OnPropertyChanged(nameof(MidX));
        OnPropertyChanged(nameof(MidY));
        OnPropertyChanged(nameof(Angle));
    }
}
