using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Modules.Statistics;
using Mojing.App.Services;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.ViewModels;

// =====================================================================================
// 工作台卡片化扩展（UI/UX 全面重构专项：工作台首页卡片网格 + 卡片统计）。
// 本文件是 partial 扩展：WorkbenchViewModel / RecentProjectItemViewModel 的主体仍位于
// ViewModels/WorkbenchViewModel.cs（历史脚手架位置，壳层 DataTemplate 按该类型装配，迁移需动
// MainWindow/App 装配层故保持原位）；卡片相关的全部新增逻辑集中在本文件维护，
// 主体文件仅保留"构造注入 / 列表装载钩子 / 打开成功钩子"三处最小接线。
// =====================================================================================

/// <summary>
/// 工作台卡片统计快照（一个"本会话打开过"的项目一份，键=库路径）。
/// 数据来源：打开成功后经 IWritingStatsService.GetChapterStatsAsync 一次性聚合取数；
/// 字数口径=非删除章 Σ word_count（AD-007），进度=已完成章 ÷ 非删除总章。
/// </summary>
/// <param name="Words">总字数（非删除章 Σ word_count）。</param>
/// <param name="Chapters">总章节数（非删除章）。</param>
/// <param name="CompletedChapters">已完成章节数（status=Completed）。</param>
internal sealed record WorkbenchCardStats(long Words, int Chapters, int CompletedChapters)
{
    /// <summary>创作进度百分比（0..100；无章节时为 0，服务层口径）。</summary>
    public double ProgressPercent => Chapters > 0 ? CompletedChapters * 100.0 / Chapters : 0;
}

/// <summary>
/// 卡片化展示扩展（partial，主体在 ViewModels/WorkbenchViewModel.cs）：
/// 卡片=项目名（大字）+ 最近打开时间 + 总字数/章节数/创作进度细进度条（仅有真实统计时展示）。
/// 统计来源纪律（任务"二选一"约束，此处选方案 B——仅展示打开后的会话缓存值）：
/// 方案 A（对最近 3 个存在项目后台只读副开取数再关闭）不可行——IProjectService.OpenAsync 的语义是
/// "切换当前项目"，数据层没有"只读副开"API；若在 App 层自建 SQLite 连接则属于绕过服务收口直连
/// 数据库（违反模块边界纪律），且与当前打开库并发读写存在 WAL/锁冲突风险。
/// 故采用方案 B：仅对"本会话真实打开过"的项目缓存真实统计（打开成功后聚合一次），
/// 其余卡片一律诚实显示"打开后统计"占位，禁止假数据。
/// </summary>
public sealed partial class RecentProjectItemViewModel
{
    /// <summary>归属工作台 VM（卡片命令经它委托到服务层；列表装载时回填，未回填前命令为空操作）。</summary>
    internal WorkbenchViewModel? Owner { get; set; }

    /// <summary>卡片是否已有真实统计（true=本会话打开过；false=字数/进度区显示"打开后统计"占位）。</summary>
    [ObservableProperty]
    private bool _hasCardStats;

    /// <summary>卡片总字数文本（万位折算，与统计页同一口径函数）。</summary>
    [ObservableProperty]
    private string _cardWordsText = "";

    /// <summary>卡片章节数文本（"N 章"）。</summary>
    [ObservableProperty]
    private string _cardChaptersText = "";

    /// <summary>创作进度百分比（0..100，已完成章/总章；细进度条绑定值）。</summary>
    [ObservableProperty]
    private double _cardProgressPercent;

    /// <summary>创作进度文本（"3/10 章已完成"；无统计时为空）。</summary>
    [ObservableProperty]
    private string _cardProgressText = "";

    /// <summary>是否为当前打开项目（卡片显示"当前"徽标；以最近一次成功打开的库路径判定）。</summary>
    [ObservableProperty]
    private bool _isCurrentProject;

    /// <summary>应用一次真实统计快照到卡片（HasCardStats=true 后视图才渲染统计区）。</summary>
    internal void ApplyCardStats(WorkbenchCardStats stats)
    {
        CardWordsText = VolumeStatRowVm.FormatWords(stats.Words);
        CardChaptersText = $"{stats.Chapters} 章";
        CardProgressPercent = stats.ProgressPercent;
        CardProgressText = $"{stats.CompletedChapters}/{stats.Chapters} 章已完成";
        HasCardStats = true;
    }

    /// <summary>清除卡片统计显示（缓存未命中/条目失效时回退到"打开后统计"占位）。</summary>
    internal void ClearCardStats()
    {
        HasCardStats = false;
        CardWordsText = "";
        CardChaptersText = "";
        CardProgressPercent = 0;
        CardProgressText = "";
    }

    // ---- 卡片自身命令（单击/⋯菜单直接绑定卡片 VM，避免 ContextMenu 跨可视树取 DataContext） ----

    /// <summary>单击卡片=打开项目（委托宿主 VM 走 OpenAsync 全流程；文件缺失时给出诚实提示）。</summary>
    [RelayCommand]
    private async Task OpenSelfAsync()
    {
        if (Owner is null)
        {
            return;
        }
        await Owner.OpenCardAsync(this);
    }

    /// <summary>⋯菜单"删除项目…"（委托宿主 VM：输入项目名模态确认 → DeleteAsync，危险操作矩阵）。</summary>
    [RelayCommand]
    private async Task DeleteSelfAsync()
    {
        if (Owner is null)
        {
            return;
        }
        await Owner.DeleteCardAsync(this);
    }

    /// <summary>⋯菜单"从列表移除"（委托宿主 VM：普通确认弹窗 → RemoveRecentAsync，仅移除登记不删数据）。</summary>
    [RelayCommand]
    private async Task RemoveSelfAsync()
    {
        if (Owner is null)
        {
            return;
        }
        await Owner.RemoveCardAsync(this);
    }
}

/// <summary>
/// 工作台卡片化扩展（partial WorkbenchViewModel）：统计缓存、卡片统计装载与卡片级命令实现。
/// 主体职责（最近项目装载/打开/新建/删除编排）见 ViewModels/WorkbenchViewModel.cs 类头注释。
/// </summary>
public partial class WorkbenchViewModel
{
    private readonly IWritingStatsService _stats;  // 写作统计服务（只能读取"当前打开项目"——卡片统计唯一合法取数口）

    /// <summary>本会话已打开项目的统计缓存（键=库路径，忽略大小写；全部命令运行于 UI 线程，无需并发容器）。</summary>
    private readonly Dictionary<string, WorkbenchCardStats> _cardStatsCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>最近一次成功打开的库路径（判定"当前项目"卡片徽标与统计归属）。</summary>
    private string? _currentDbPath;

    /// <summary>卡片统计装载（打开成功后由 OpenByPathAsync 调用）：记当前路径 → 聚合取数 → 缓存 → 应用到卡片。</summary>
    /// <remarks>统计失败只写日志不打断打开主流程（卡片统计是增强信息，非关键路径；下次刷新会补取）。</remarks>
    internal async Task LoadCardStatsForOpenProjectAsync(string dbPath)
    {
        _currentDbPath = dbPath; // 打开成功即视为当前项目（后续徽标/统计归属依据）
        try
        {
            // 一次性聚合取数（服务层保证口径统一，禁止 VM 自算字数——M8 §6 口径纪律）
            var chapterStats = await _stats.GetChapterStatsAsync(CancellationToken.None);
            var snapshot = new WorkbenchCardStats(
                chapterStats.TotalWords,
                chapterStats.Chapters.Count,
                chapterStats.StatusCounts.FirstOrDefault(s => s.Status == ChapterStatus.Completed)?.Count ?? 0);
            _cardStatsCache[dbPath] = snapshot;
            ApplyStatsToCard(dbPath, snapshot);
        }
        catch (MojingException ex)
        {
            _log.Warn("Workbench", $"卡片统计取数失败（不影响打开项目）：{ex.UserMessage}");
        }
        catch (Exception ex)
        {
            _log.Error("Workbench", "卡片统计取数异常", ex);
        }
    }

    /// <summary>把一份缓存统计应用到匹配路径的卡片（无匹配=静默跳过；列表未含该路径属正常态）。</summary>
    private void ApplyStatsToCard(string dbPath, WorkbenchCardStats snapshot)
    {
        var card = RecentProjects.FirstOrDefault(c => string.Equals(c.DbPath, dbPath, StringComparison.OrdinalIgnoreCase));
        if (card is null)
        {
            return;
        }
        card.ApplyCardStats(snapshot);
        card.IsCurrentProject = string.Equals(dbPath, _currentDbPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>列表装载后回放缓存统计到卡片并刷新"当前项目"徽标（LoadRecentAsync 末尾接线调用）。</summary>
    internal void ApplyCachedStatsToCards()
    {
        foreach (var card in RecentProjects)
        {
            // 缓存命中 → 应用真实统计；未命中 → 保持"打开后统计"占位（诚实处理，禁止假数据）
            if (_cardStatsCache.TryGetValue(card.DbPath, out var snapshot))
            {
                card.ApplyCardStats(snapshot);
            }
            else
            {
                card.ClearCardStats();
            }
            card.IsCurrentProject = string.Equals(card.DbPath, _currentDbPath, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>列表刷新后的"当前项目"统计补取（Activate 刷新路径）：仅当缓存缺当前项目数据时取一次。</summary>
    /// <remarks>
    /// 覆盖"不经工作台打开按钮进入工作台"的场景；当前库路径未知时按项目名唯一匹配兜底
    /// （项目名在数据根内唯一；重名歧义时放弃补取，不猜测归属）。
    /// </remarks>
    internal async Task TryRefreshCurrentProjectStatsAsync()
    {
        var shell = _shell;
        if (shell is null || string.Equals(shell.CurrentProjectName, "未打开项目", StringComparison.Ordinal))
        {
            return;
        }
        // 当前库路径已知且已有缓存 → 打开流程已装载，不重复取数
        if (_currentDbPath is not null && _cardStatsCache.ContainsKey(_currentDbPath))
        {
            return;
        }
        try
        {
            var chapterStats = await _stats.GetChapterStatsAsync(CancellationToken.None);
            var snapshot = new WorkbenchCardStats(
                chapterStats.TotalWords,
                chapterStats.Chapters.Count,
                chapterStats.StatusCounts.FirstOrDefault(s => s.Status == ChapterStatus.Completed)?.Count ?? 0);
            // 归属判定：优先用已知当前路径；未知时按项目名唯一匹配（歧义时放弃，不猜）
            RecentProjectItemViewModel? target;
            if (_currentDbPath is not null)
            {
                target = RecentProjects.FirstOrDefault(c => string.Equals(c.DbPath, _currentDbPath, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var matches = RecentProjects
                    .Where(c => string.Equals(c.Name, shell.CurrentProjectName, StringComparison.Ordinal))
                    .ToList();
                target = matches.Count == 1 ? matches[0] : null;
            }
            if (target is not null)
            {
                _currentDbPath = target.DbPath;
                _cardStatsCache[target.DbPath] = snapshot;
                ApplyStatsToCard(target.DbPath, snapshot);
            }
        }
        catch (MojingException ex)
        {
            _log.Warn("Workbench", $"当前项目卡片统计补取失败：{ex.UserMessage}");
        }
        catch (Exception ex)
        {
            _log.Error("Workbench", "当前项目卡片统计补取异常", ex);
        }
    }

    // ---- 卡片级命令实现（卡片 VM 经 Owner 委托进来；服务调用与 Toast 口径与主体 VM 一致） ----

    /// <summary>打开卡片项目：文件存在走 OpenByPathAsync（含统计装载）；缺失给出诚实提示。</summary>
    internal async Task OpenCardAsync(RecentProjectItemViewModel card)
    {
        if (IsBusy)
        {
            return;
        }
        if (!card.Exists)
        {
            _shell?.ShowToast("项目库文件缺失，无法打开；可从卡片菜单「从列表移除」清理该条目。", ToastLevel.Warning);
            return;
        }
        await OpenByPathAsync(card.DbPath); // 与页头"打开"同一流程（校验/迁移/登记/Toast 全走 OpenAsync）
    }

    /// <summary>删除卡片项目（复用主体删除流程：输入项目名模态确认 → DeleteAsync）；文件缺失时引导改用移除。</summary>
    internal async Task DeleteCardAsync(RecentProjectItemViewModel card)
    {
        if (IsBusy)
        {
            return;
        }
        if (!card.Exists)
        {
            _shell?.ShowToast("项目库文件已缺失，删除不可用；请使用「从列表移除」清理该条目。", ToastLevel.Warning);
            return;
        }
        await DeleteProjectAsync(card);
    }

    /// <summary>
    /// 从最近列表移除条目（RemoveRecentAsync）：普通确认弹窗（区别于删除项目的"输入名确认"——
    /// 移除仅清理 recents.json 登记，不触碰库文件与数据）；成功后 Toast + 重载列表。
    /// </summary>
    internal async Task RemoveCardAsync(RecentProjectItemViewModel card)
    {
        if (IsBusy)
        {
            return;
        }
        // 确认弹窗（AD-044 确认弹窗态）：明确"仅移除登记，不删除数据"，与"删除项目"的危险等级区分
        var confirmed = _dialogs.Confirm(
            "从列表移除项目",
            $"仅从最近项目列表移除「{card.Name}」的登记，不删除任何项目数据。\n如需彻底删除项目（含正文/备份），请使用「删除项目」。",
            confirmText: "移除");
        if (!confirmed)
        {
            return;
        }
        IsBusy = true;
        try
        {
            await _projects.RemoveRecentAsync(card.DbPath, CancellationToken.None); // 幂等：条目不存在静默成功（数据层契约）
            _cardStatsCache.Remove(card.DbPath);                                    // 同步失效该条目的卡片统计缓存
            if (string.Equals(_currentDbPath, card.DbPath, StringComparison.OrdinalIgnoreCase))
            {
                _currentDbPath = null; // 移除的是当前项目登记：路径标记复位（项目打开态本身不受影响）
            }
            _shell?.ShowToast($"已从最近列表移除「{card.Name}」。", ToastLevel.Info);
            await LoadRecentAsync(); // 真实重载保持列表与 recents.json 一致
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            _log.Error("Workbench", $"移除最近条目失败：{card.Name}", ex);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("移除条目失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("Workbench", $"移除最近条目异常：{card.Name}", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
