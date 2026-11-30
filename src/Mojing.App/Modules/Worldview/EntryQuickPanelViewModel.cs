using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.App.Modules.WritingDesk;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 写作台右面板"人物"页签 VM（所属 Mojing.App/Modules/Worldview，Agent06 M4；Modules/04 §8.2 入口 B）：
/// ① 词条速查——输入即搜（防抖 300ms）→ 结果卡（名称/类型/摘要）→ 选中展示字段前三项；
/// ② 当前章待确认提及——GetChapterMentionsAsync 候选列表 + 确认/忽略（MentionScanCompleted 到达自动刷新）。
/// 边界：只消费 Mention 数据（绝不改写词条数据，IMentionScanService 红线）；跳详情经壳层 OpenEntryInWorldview。
/// </summary>
public partial class EntryQuickPanelViewModel : ObservableObject, IRecipient<MentionScanCompletedMessage>
{
    /// <summary>速查搜索防抖时长（Modules/04 §8.2：输入即搜 300ms 防抖）。</summary>
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);

    private readonly IEntryService _entries;         // 词条服务（速查检索 + 详情字段）
    private readonly IMentionScanService _mentions;  // 提及服务（当前章提及 + 确认/忽略）
    private readonly ILogWriter _log;                // 应用日志
    private MainWindowViewModel? _shell;             // 壳层引用（Toast/跳详情）
    private WritingDeskViewModel? _owner;            // 写作台 VM（当前章上下文；AttachOwner 注入）

    private readonly DispatcherTimer _searchTimer;   // 速查搜索防抖计时器（UI 线程）
    private bool _suppressSearchReload;              // 程序性清空搜索词时抑制防抖

    /// <param name="entries">词条服务。</param>
    /// <param name="mentions">提及扫描服务。</param>
    /// <param name="log">应用日志器。</param>
    public EntryQuickPanelViewModel(IEntryService entries, IMentionScanService mentions, ILogWriter log)
    {
        _entries = entries;
        _mentions = mentions;
        _log = log;

        // 速查防抖：到点发起检索（Modules/04 §8.2 强制项）
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SearchDebounce };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = ReloadQuickResultsAsync();
        };

        // 订阅扫描完成广播：候选面板随扫描自动刷新（Architecture/04 消息登记；写作台随应用存活无需退订）
        WeakReferenceMessenger.Default.Register<MentionScanCompletedMessage>(this);
    }

    /// <summary>壳层引用回填（Toast/跳详情；组装根在 AttachEntryPanel 后调用）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    /// <summary>写作台上下文回填（组装根调用）：读当前章 id/标题并监听切章。</summary>
    public void AttachOwner(WritingDeskViewModel owner)
    {
        _owner = owner;
        _owner.PropertyChanged += OnOwnerPropertyChanged; // 切章 → 刷新当前章候选
        _ = ReloadChapterMentionsAsync();
    }

    /// <summary>写作台属性变化：当前章切换 → 重建候选列表；章标题晚于章 id 赋值时补刷提示行。</summary>
    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WritingDeskViewModel.CurrentChapterId))
        {
            _ = ReloadChapterMentionsAsync();
        }
        else if (e.PropertyName == nameof(WritingDeskViewModel.CurrentChapterTitle))
        {
            // v0.6.4 实机取证：跳章链路先赋章 id（触发候选重载），标题随后才赋值——
            // ChapterHintText 在重载时读到的仍是空标题（界面显示"当前章："），需按标题变更补刷。
            OnPropertyChanged(nameof(ChapterHintText));
        }
    }

    // ============ 词条速查 ============

    /// <summary>速查搜索词（entry_fts + 名称/别名 LIKE 合并；300ms 防抖）。</summary>
    [ObservableProperty]
    private string _quickSearchText = "";

    /// <summary>搜索词变化 → 重启防抖（程序性赋值经护栏跳过）。</summary>
    partial void OnQuickSearchTextChanged(string value)
    {
        if (_suppressSearchReload)
        {
            return;
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>速查结果行（名称/类型/摘要卡）。</summary>
    public ObservableCollection<EntryDto> QuickResults { get; } = new();

    /// <summary>当前速查选中词条（null=未选中，显示空态引导）。</summary>
    [ObservableProperty]
    private EntryDto? _selectedQuickEntry;

    /// <summary>选中词条的速查卡字段行（名称/类型/摘要 + 字段前三项，Modules/04 §8.2）。</summary>
    public ObservableCollection<QuickFieldRow> QuickFields { get; } = new();

    /// <summary>速查结果为空。</summary>
    public bool HasNoQuickResults => QuickResults.Count == 0;

    partial void OnSelectedQuickEntryChanged(EntryDto? value) => _ = LoadQuickDetailAsync();

    /// <summary>发起速查检索（防抖到点/刷新按钮）。</summary>
    private async Task ReloadQuickResultsAsync()
    {
        try
        {
            var keyword = string.IsNullOrWhiteSpace(QuickSearchText) ? "" : QuickSearchText.Trim();
            var rows = await _entries.SearchAsync(keyword, null, CancellationToken.None);
            QuickResults.Clear();
            foreach (var r in rows.Take(50)) // 速查面板空间有限：前 50 条足够定位
            {
                QuickResults.Add(r);
            }
            OnPropertyChanged(nameof(HasNoQuickResults));
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "词条速查失败", ex);
        }
    }

    /// <summary>装载选中词条的速查卡（摘要 + 字段前三项非空值；Modules/04 §8.2 结果卡规格）。</summary>
    private async Task LoadQuickDetailAsync()
    {
        QuickFields.Clear();
        if (SelectedQuickEntry is null)
        {
            return;
        }
        try
        {
            var detail = await _entries.GetDetailAsync(SelectedQuickEntry.Id, CancellationToken.None);
            QuickFields.Add(new QuickFieldRow("类型", WorldviewTexts.TypeText(detail.Type)));
            QuickFields.Add(new QuickFieldRow("摘要", string.IsNullOrWhiteSpace(detail.Summary) ? "（未填写）" : detail.Summary));
            foreach (var f in detail.Fields.Where(f => !string.IsNullOrWhiteSpace(f.ValueText)).Take(3))
            {
                QuickFields.Add(new QuickFieldRow(f.Label, f.ValueText)); // 字段前三项（非空优先）
            }
            // 参见/关系计数行（速查卡补充信息）
            QuickFields.Add(new QuickFieldRow("关联", $"关系 {detail.Relations.Count} · 参见 {detail.Links.Count} · 提及 {detail.ConfirmedCount} 次"));
        }
        catch (Mojing.Core.MojingException)
        {
            // 词条可能刚被删除：速查卡静默清空（列表刷新自然消除）
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "装载速查卡失败", ex);
        }
    }

    /// <summary>打开选中词条详情（设定库列表页签直达）。</summary>
    [RelayCommand]
    private void OpenInWorldview()
    {
        if (SelectedQuickEntry is { } entry)
        {
            _shell?.OpenEntryInWorldview(entry.Id);
        }
    }

    // ============ 当前章候选提及 ============

    /// <summary>当前章待确认提及行（确认/忽略按钮在此）。</summary>
    public ObservableCollection<AppearanceRowViewModel> ChapterCandidates { get; } = new();

    /// <summary>当前章已确认计数（头部徽标）。</summary>
    [ObservableProperty]
    private int _chapterConfirmedCount;

    /// <summary>当前章候选为空（显示空态文案）。</summary>
    public bool HasNoChapterCandidates => ChapterCandidates.Count == 0;

    /// <summary>当前章上下文说明（未选章时提示先选章）。</summary>
    public string ChapterHintText => _owner is null || _owner.CurrentChapterId <= 0
        ? "先在左侧选择章节，保存后扫描到的候选提及会出现在这里。"
        : $"当前章：{_owner.CurrentChapterTitle}";

    /// <summary>重建当前章提及列表（切章/扫描完成/确认忽略后）。</summary>
    private async Task ReloadChapterMentionsAsync()
    {
        OnPropertyChanged(nameof(ChapterHintText));
        ChapterCandidates.Clear();
        ChapterConfirmedCount = 0;
        var chapterId = _owner?.CurrentChapterId ?? 0;
        if (chapterId <= 0)
        {
            OnPropertyChanged(nameof(HasNoChapterCandidates));
            return;
        }
        try
        {
            // 当前章全部提及（start_offset 升序；候选/已确认分区计数，Modules/04 §8.2）
            var mentions = await _mentions.GetChapterMentionsAsync(chapterId, CancellationToken.None);
            foreach (var m in mentions.Where(m => m.Status == MentionStatus.Candidate))
            {
                ChapterCandidates.Add(new AppearanceRowViewModel(m));
            }
            ChapterConfirmedCount = mentions.Count(m => m.Status == MentionStatus.Confirmed);
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", $"装载章节提及失败 #{chapterId}", ex);
        }
        OnPropertyChanged(nameof(HasNoChapterCandidates));
    }

    /// <summary>确认候选提及（status→Confirmed；计入出场统计）。</summary>
    [RelayCommand]
    public async Task ConfirmCandidateAsync(AppearanceRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        try
        {
            await _mentions.ConfirmAsync(row.Id, CancellationToken.None);
            await ReloadChapterMentionsAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>忽略候选提及（status→Ignored；永不再进入候选）。</summary>
    [RelayCommand]
    public async Task IgnoreCandidateAsync(AppearanceRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        try
        {
            await _mentions.IgnoreAsync(row.Id, CancellationToken.None);
            await ReloadChapterMentionsAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
    }

    /// <summary>手动刷新（工具条按钮：检索 + 当前章候选一并重载）。</summary>
    [RelayCommand]
    private async Task RefreshPanelAsync()
    {
        await ReloadQuickResultsAsync();
        await ReloadChapterMentionsAsync();
    }

    /// <summary>清空速查（重置搜索词与选中态）。</summary>
    public void ClearAll()
    {
        _suppressSearchReload = true;
        try
        {
            QuickSearchText = "";
        }
        finally
        {
            _suppressSearchReload = false;
        }
        QuickResults.Clear();
        SelectedQuickEntry = null;
        QuickFields.Clear();
        ChapterCandidates.Clear();
        ChapterConfirmedCount = 0;
        OnPropertyChanged(nameof(HasNoQuickResults));
        OnPropertyChanged(nameof(HasNoChapterCandidates));
    }

    /// <summary>扫描完成广播入口：完成章 = 当前章时刷新候选列表（Architecture/04 §4）。</summary>
    public void Receive(MentionScanCompletedMessage message)
    {
        if (_owner is { } owner && message.ChapterId == owner.CurrentChapterId)
        {
            // Messenger.Send 在发送方线程同步执行 Receive；扫描/恢复链路可能来自后台分发线程
            // （缺陷取证 v0.6.3：后台线程改 ObservableCollection → CollectionView 跨线程
            // NotSupportedException 未观察异常）。必须调度回 UI 线程再做集合操作。
            _searchTimer.Dispatcher.InvokeAsync(() => _ = ReloadChapterMentionsAsync());
        }
    }
}

/// <summary>速查卡字段行（键值对展示；值过长截断）。</summary>
public sealed class QuickFieldRow
{
    /// <param name="key">字段名。</param>
    /// <param name="value">字段值（展示文本）。</param>
    public QuickFieldRow(string key, string value)
    {
        Key = key;
        Value = value.Length > 60 ? value[..60] + "…" : value; // 卡片宽度有限：超长截断
    }

    /// <summary>字段名。</summary>
    public string Key { get; }

    /// <summary>字段值。</summary>
    public string Value { get; }
}
