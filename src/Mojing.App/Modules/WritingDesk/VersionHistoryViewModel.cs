using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.Modules.WritingDesk;

/// <summary>版本列表行 VM：包装 VersionDto 并派生展示字段（Modules/09 §3 列表规格）。</summary>
public sealed class VersionItemViewModel
{
    /// <param name="dto">版本快照行。</param>
    public VersionItemViewModel(VersionDto dto)
    {
        Id = dto.Id;
        Name = dto.Name;
        Note = dto.Note;
        Source = dto.Source;
        WordCount = dto.WordCount;
        // 快照时间展示本地时间（库内 ISO-8601 UTC 口径，AD-004）
        TimeText = dto.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>快照主键。</summary>
    public int Id { get; }

    /// <summary>快照显示名（手动命名快照；自动快照为空串）。</summary>
    public string Name { get; }

    /// <summary>快照备注。</summary>
    public string Note { get; }

    /// <summary>快照来源。</summary>
    public VersionSource Source { get; }

    /// <summary>快照时字数。</summary>
    public int WordCount { get; }

    /// <summary>时间文本。</summary>
    public string TimeText { get; }

    /// <summary>来源图标（Modules/09 §3：Manual=实心 / Auto=空心 / PreRestore=盾形 / Import=箭头）。</summary>
    public string SourceGlyph => Source switch
    {
        VersionSource.Manual => "●",
        VersionSource.Auto => "○",
        VersionSource.PreRestore => "⛨",
        VersionSource.Import => "➤",
        _ => "○",
    };

    /// <summary>来源文本（非颜色冗余，UX/02 §15）。</summary>
    public string SourceText => Source switch
    {
        VersionSource.Manual => "手动",
        VersionSource.Auto => "自动",
        VersionSource.PreRestore => "恢复前快照",
        VersionSource.Import => "导入前快照",
        _ => "快照",
    };

    /// <summary>列表标题：优先手动命名，否则以来源呈现（自动快照样式"2026-11-12 14:30 自动"精神）。</summary>
    public string DisplayTitle => string.IsNullOrWhiteSpace(Name) ? SourceText : Name;

    /// <summary>是否自定义命名（v0.6.4 修复「自动 · 自动」重复：未命名时标题已显示来源，后缀不再重复）。</summary>
    public bool HasCustomName => !string.IsNullOrWhiteSpace(Name);

    /// <summary>字数文本。</summary>
    public string WordCountText => $"{WordCount:N0} 字";

    /// <summary>备注展示（含自动快照触发依据摘要）。</summary>
    public string NoteDisplay => string.IsNullOrWhiteSpace(Note) ? string.Empty : $"备注：{Note}";
}

/// <summary>对比段行 VM：包装 VersionDiffSegment 供双栏逐段对照渲染（Modules/09 §4）。</summary>
public sealed class DiffSegmentItemViewModel
{
    /// <param name="segment">对比段数据。</param>
    public DiffSegmentItemViewModel(VersionDiffSegment segment)
    {
        Kind = segment.Kind;
        OldText = string.IsNullOrEmpty(segment.OldText) ? "　" : segment.OldText; // 空段占位保持行高
        NewText = string.IsNullOrEmpty(segment.NewText) ? "　" : segment.NewText;
    }

    /// <summary>段类型（未变/新增/删除/修改）。</summary>
    public DiffSegmentKind Kind { get; }

    /// <summary>旧文本（左栏）。</summary>
    public string OldText { get; }

    /// <summary>新文本（右栏）。</summary>
    public string NewText { get; }
}

/// <summary>
/// 版本历史 VM（所属 Mojing.App/Modules/WritingDesk，页面 #12；Modules/09 全量）。
/// 职责：版本列表（ListVersionsAsync）、手动命名快照（name/note）、双版本对比（CompareAsync→分段着色+统计）、
/// 恢复流程第 1/2 步（确认弹窗展示目标/当前/将覆盖 → 脏章先 Flush）；步骤 3~5（PreRestore 快照→覆盖→OperationLog）
/// 在数据层 RestoreAsync 单事务内完成；编辑器重载由 ChapterSavedMessage（空增量=整章替换信号）驱动写作台执行。
/// 边界：数据全部经 IChapterDocumentService；壳层导航经 MainWindowViewModel。
/// </summary>
public partial class VersionHistoryViewModel : ObservableObject
{
    private readonly IChapterDocumentService _documents; // 版本快照/对比/恢复数据入口
    private readonly IDialogService _dialogs;            // 确认弹窗收敛口
    private readonly ILogWriter _log;                    // 应用日志
    private MainWindowViewModel? _shell;                 // 壳层引用（返回写作台/Toast）

    /// <summary>恢复前冲刷钩子（组装根回填：写作台脏章先落盘，Modules/09 §5 第 2 步；返回 false = 中止恢复）。</summary>
    public Func<Task<bool>>? FlushBeforeRestore { get; set; }

    /// <summary>
    /// 返回写作台回调（批次 6：写作台内嵌展示时回填）；返回 true 表示内嵌宿主已处理
    /// （关闭覆盖层即完成返回，不再触发壳层切页——避免混合宿主下重复装载卷章树）。
    /// </summary>
    public Func<bool>? BackRequested { get; set; }

    /// <param name="documents">章节文档服务。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public VersionHistoryViewModel(IChapterDocumentService documents, IDialogService dialogs, ILogWriter log)
    {
        _documents = documents;
        _dialogs = dialogs;
        _log = log;
    }

    /// <summary>组装根建立壳层引用（返回写作台/Toast 依赖）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ============ 章节上下文 ============

    /// <summary>当前章 id（0=未选择）。</summary>
    [ObservableProperty]
    private int _chapterId;

    /// <summary>当前章标题（页头呈现）。</summary>
    [ObservableProperty]
    private string _chapterTitle = "";

    /// <summary>是否已挂接章节上下文。</summary>
    [ObservableProperty]
    private bool _hasChapter;

    // ============ 版本列表与选择 ============

    /// <summary>版本列表（created_at 倒序，数据层保证）。</summary>
    [ObservableProperty]
    private ObservableCollection<VersionItemViewModel> _versions = new();

    /// <summary>该章是否没有任何快照（空态判定，Modules/09 §8）。</summary>
    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>对比左（旧）版本。</summary>
    [ObservableProperty]
    private VersionItemViewModel? _leftVersion;

    /// <summary>对比右（新）版本。</summary>
    [ObservableProperty]
    private VersionItemViewModel? _rightVersion;

    /// <summary>是否可执行对比（两侧均已选择且不相同）。</summary>
    public bool CanCompare => LeftVersion is not null && RightVersion is not null && LeftVersion.Id != RightVersion.Id;

    // ============ 对比结果 ============

    /// <summary>对比段列表（双栏逐段对照）。</summary>
    [ObservableProperty]
    private ObservableCollection<DiffSegmentItemViewModel> _diffSegments = new();

    /// <summary>统计条文本（新增/删除/修改段/净变化，Modules/09 §4.1）。</summary>
    [ObservableProperty]
    private string _diffSummaryText = "";

    /// <summary>是否已产生对比结果。</summary>
    [ObservableProperty]
    private bool _hasDiff;

    // ============ 操作态 ============

    /// <summary>操作互斥标记（对比/恢复/命名快照进行中）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>对比按钮可用性联动。</summary>
    partial void OnLeftVersionChanged(VersionItemViewModel? value) => OnPropertyChanged(nameof(CanCompare));

    partial void OnRightVersionChanged(VersionItemViewModel? value) => OnPropertyChanged(nameof(CanCompare));

    /// <summary>章节上下文注入（壳层从写作台进入时调用）：装载版本列表并清空对比结果。</summary>
    public async Task LoadForChapterAsync(int id, string title)
    {
        ChapterId = id;
        ChapterTitle = title;
        HasChapter = id > 0;
        DiffSegments.Clear();
        DiffSummaryText = "";
        HasDiff = false;
        LeftVersion = null;
        RightVersion = null;
        await RefreshAsync();
    }

    /// <summary>装载版本列表（ListVersionsAsync）；左右对比选择器默认取最近两版。</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (ChapterId <= 0 || IsBusy)
        {
            return;
        }
        IsBusy = true;
        try
        {
            await ReloadVersionsCoreAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("读取版本列表失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("VersionHistory", $"章节 #{ChapterId} 版本列表读取失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 列表装载核心（不做 IsBusy guard）：供恢复/命名快照等**已在互斥区间内**的调用方复用。
    /// 缺陷史（v0.6.3 实机取证）：RestoreAsync / SaveNamedSnapshotAsync 先置 IsBusy=true 再调 RefreshAsync，
    /// 会被上方 guard 直接拦截 → PreRestore『恢复前快照』已写库但列表不刷新（日志证实恢复成功而界面无变化）。
    /// </summary>
    private async Task ReloadVersionsCoreAsync()
    {
        var list = await _documents.ListVersionsAsync(ChapterId, CancellationToken.None);
        Versions.Clear();
        foreach (var dto in list)
        {
            Versions.Add(new VersionItemViewModel(dto));
        }
        IsEmpty = Versions.Count == 0;
        // 默认对比组合：左=最新一版，右=次新一版（不足两版则不预填）
        LeftVersion = Versions.Count > 0 ? Versions[0] : null;
        RightVersion = Versions.Count > 1 ? Versions[1] : null;
        _log.Info("VersionHistory", $"章节 #{ChapterId} 版本列表刷新：{list.Count} 条");
    }

    /// <summary>
    /// 保存当前版本（手动命名快照，Modules/09 §2.2）：先冲刷编辑器脏改动 → 取库内当前正文 →
    /// CreateVersionAsync(Manual)（数据层查重：与最近快照相同则返回既有 id）。
    /// </summary>
    [RelayCommand]
    public async Task SaveNamedSnapshotAsync()
    {
        if (ChapterId <= 0 || IsBusy)
        {
            return;
        }
        var result = _dialogs.ShowPrompt("保存当前版本", "快照名称", withNote: true, noteLabel: "备注（可选）");
        if (!result.Confirmed || string.IsNullOrWhiteSpace(result.Value))
        {
            return;
        }
        IsBusy = true;
        try
        {
            // 命名快照保存"当前内容"：先冲刷编辑器未保存修改（失败即中止，避免快照与所见不一致）
            if (FlushBeforeRestore is not null && !await FlushBeforeRestore())
            {
                _shell?.ShowToast("快照已取消：当前章内容未能先落盘。", ToastLevel.Warning);
                return;
            }
            var doc = await _documents.LoadAsync(ChapterId, CancellationToken.None); // 命名快照以库内当前正文为准
            await _documents.CreateVersionAsync(ChapterId, doc.BodyText, result.Value.Trim(), result.Note, VersionSource.Manual, CancellationToken.None);
            _shell?.ShowToast($"已保存快照「{result.Value.Trim()}」。");
            _log.Info("VersionHistory", $"手动命名快照：章 #{ChapterId}「{result.Value.Trim()}」");
            await ReloadVersionsCoreAsync(); // 已在 IsBusy 互斥区间内，走核心装载（RefreshAsync 会被 guard 拦截）
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("保存快照失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("VersionHistory", "手动命名快照失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 双版本对比（CompareAsync 运行时计算、绝不写库，AD-037）：按 DiffSegmentKind 分段渲染 + 统计条。
    /// </summary>
    [RelayCommand]
    public async Task CompareAsync()
    {
        if (ChapterId <= 0 || IsBusy || !CanCompare)
        {
            return;
        }
        IsBusy = true;
        try
        {
            // 左=旧版本，右=新版本（契约口径）；结果纯内存呈现
            var diff = await _documents.CompareAsync(LeftVersion!.Id, RightVersion!.Id, CancellationToken.None);
            DiffSegments.Clear();
            foreach (var segment in diff.Segments)
            {
                DiffSegments.Add(new DiffSegmentItemViewModel(segment));
            }
            var netText = diff.NetChange >= 0 ? $"+{diff.NetChange:N0}" : $"{diff.NetChange:N0}";
            DiffSummaryText = $"新增 {diff.WordsAdded:N0} 字 · 删除 {diff.WordsDeleted:N0} 字 · 修改 {diff.ParagraphsModified} 段 · 净变化 {netText} 字";
            HasDiff = true;
            _log.Info("VersionHistory", $"对比版本 #{LeftVersion.Id} ↔ #{RightVersion.Id}：{diff.Segments.Count} 段");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("版本对比失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("VersionHistory", "版本对比失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 清除对比结果回快照列表（缺陷取证 v0.6.3 实机：HasDiff=true 后快照列表被隐藏，且无任何返回入口，
    /// 只能退出重进；纯 UI 态清零不触发数据访问）。
    /// </summary>
    [RelayCommand]
    public void ClearDiff()
    {
        DiffSegments.Clear();
        DiffSummaryText = "";
        HasDiff = false;
    }

    /// <summary>
    /// 恢复历史版本（Modules/09 §5 七步流程的 UI 侧）：确认弹窗（目标/当前/将覆盖）→ 脏章 Flush →
    /// RestoreAsync（数据层七步：PreRestore 快照→覆盖三列→OperationLog→广播）→ Toast + 列表刷新；
    /// 编辑器重载由 ChapterSavedMessage（空增量）驱动写作台执行（第 6 步），恢复永不删除任何版本行（AD-066 红线）。
    /// </summary>
    [RelayCommand]
    public async Task RestoreAsync(object? parameter)
    {
        if (parameter is not VersionItemViewModel target || ChapterId <= 0 || IsBusy)
        {
            return;
        }
        // 步骤 1：预览确认弹窗（展示目标版本 / 当前正文 / 将覆盖内容，480px 模态）
        var confirmed = _dialogs.Confirm(
            "恢复历史版本",
            $"目标版本：{target.DisplayTitle}（{target.TimeText} · {target.WordCount:N0} 字）\n\n" +
            "恢复后：当前正文将被完整替换为所选版本。\n" +
            "当前内容会先自动存为『恢复前快照』，随时可以找回。\n" +
            "恢复不会删除任何历史版本。\n\n" +
            "若当前章有未保存修改，会先自动保存这些修改。",
            "恢复", danger: false);
        if (!confirmed)
        {
            return;
        }
        IsBusy = true;
        try
        {
            // 步骤 2：编辑器脏则先 Flush（失败中止恢复，Modules/09 §5 第 2 步）
            if (FlushBeforeRestore is not null && !await FlushBeforeRestore())
            {
                _shell?.ShowToast("恢复已中止：当前章内容未能先落盘。", ToastLevel.Warning);
                return;
            }
            // 步骤 3~5：数据层单事务（PreRestore 快照 → 覆盖正文三列 → OperationLog 登记）
            await _documents.RestoreAsync(target.Id, CancellationToken.None);
            // 步骤 6：Toast 反馈；编辑器重载与批注重映射由 ChapterSavedMessage（空增量=整章替换信号）驱动
            _shell?.ShowToast("已恢复，恢复前内容已存为快照。");
            _log.Info("VersionHistory", $"恢复版本 #{target.Id} 至章 #{ChapterId}");
            await ReloadVersionsCoreAsync(); // 已在 IsBusy 互斥区间内，走核心装载（RefreshAsync 会被 guard 拦截 → PreRestore 快照不入列）
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("版本恢复失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("VersionHistory", $"恢复版本 #{target.Id} 失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>返回写作台：内嵌宿主优先（关覆盖层即返回）；未内嵌时走壳层导航（--legacy 旧壳路径）。</summary>
    [RelayCommand]
    public void NavigateBack()
    {
        if (BackRequested?.Invoke() == true)
        {
            return; // 批次 6（v0.6.2）：混合宿主内嵌覆盖层已关闭，无需再触发壳层切页
        }
        _shell?.NavigateWritingDesk();
    }
}
