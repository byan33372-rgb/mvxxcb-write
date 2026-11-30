using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Services;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 词条详情页 VM（所属 Mojing.App/Modules/Worldview，Agent06 M4；Modules/04 §5 八区信息层次）：
/// 基本信息（名称/摘要/介绍）→ 属性字段（按 value_type 渲染）→ 图片集 → 关联词条（语义关系/参见/出场/被提及）→ 别名区。
/// 边界：数据全部经 IEntryService / IMentionScanService；弹窗经 IDialogService；Toast 经壳层回调注入。
/// </summary>
public partial class EntryDetailViewModel : ObservableObject
{
    /// <summary>介绍（detail_text）自动保存防抖时长（Modules/04 §5：随详情页自动保存，5 秒防抖同 AD-008 语义）。</summary>
    private static readonly TimeSpan DetailTextDebounce = TimeSpan.FromSeconds(5);

    private readonly IEntryService _entries;              // 词条服务（详情/字段/关系/图片/别名读写）
    private readonly IMentionScanService _mentions;       // 提及服务（候选确认/忽略）
    private readonly IProjectDbProvider _dbProvider;      // 当前项目库（attachments 根定位，Security/03 §4）
    private readonly IDialogService _dialogs;             // 对话框编排收敛口（危险确认）
    private readonly ILogWriter _log;                     // 应用日志
    private readonly Action<int, string?>? _jumpToChapter; // 跳章回调（壳层注入：出场记录点击定位写作台）
    private readonly Action? _deletedCallback;            // 删除完成回调（父页清选择/刷新）
    private readonly DispatcherTimer _detailTextTimer;    // 介绍 5s 防抖计时器（UI 线程）

    /// <summary>附件根目录（当前项目库文件旁 attachments/；未打开项目时为 null，图片路径留空）。</summary>
    public string? AttachmentsRoot { get; private set; }

    /// <param name="entries">词条服务。</param>
    /// <param name="mentions">提及扫描服务。</param>
    /// <param name="dbProvider">当前项目库提供方（定位附件目录）。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    /// <param name="jumpToChapter">跳章回调（章节 id + 章标题）。</param>
    /// <param name="deletedCallback">词条删除完成后的回调。</param>
    public EntryDetailViewModel(
        IEntryService entries,
        IMentionScanService mentions,
        IProjectDbProvider dbProvider,
        IDialogService dialogs,
        ILogWriter log,
        Action<int, string?>? jumpToChapter,
        Action? deletedCallback)
    {
        _entries = entries;
        _mentions = mentions;
        _dbProvider = dbProvider;
        _dialogs = dialogs;
        _log = log;
        _jumpToChapter = jumpToChapter;
        _deletedCallback = deletedCallback;

        // 介绍自动保存防抖：到点落库（Modules/04 §5 自动保存纪律）
        _detailTextTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = DetailTextDebounce };
        _detailTextTimer.Tick += async (_, _) =>
        {
            _detailTextTimer.Stop();
            await SaveDetailTextAsync();
        };
    }

    // ============ 头部与基本信息 ============

    /// <summary>词条主键（0=未装载）。</summary>
    public int EntryId { get; private set; }

    /// <summary>类型中文显示名（头部徽标）。</summary>
    [ObservableProperty]
    private string _typeText = "";

    /// <summary>类型徽标画刷资源键。</summary>
    [ObservableProperty]
    private string _typeBrushKey = "TextSecondaryBrush";

    /// <summary>词条名（行内编辑；保存基本信息时落库）。</summary>
    [ObservableProperty]
    private string _nameText = "";

    /// <summary>一句话摘要（行内编辑；保存基本信息时落库）。</summary>
    [ObservableProperty]
    private string _summaryText = "";

    /// <summary>介绍正文（detail_text；5s 防抖自动保存 + 手动保存按钮）。</summary>
    [ObservableProperty]
    private string _detailText = "";

    /// <summary>收藏标记（头部星标切换，AD-048）。</summary>
    [ObservableProperty]
    private bool _isFavorite;

    /// <summary>收藏星标符号。</summary>
    public string FavoriteGlyph => IsFavorite ? "★" : "☆";

    /// <summary>创建/更新时间展示行。</summary>
    [ObservableProperty]
    private string _metaText = "";

    /// <summary>同名词条提示（Modules/04 §9.1：头部下方 Info 条；空串=无同名）。</summary>
    [ObservableProperty]
    private string _sameNameHint = "";

    /// <summary>出场统计头（Modules/04 §8.1：章节数/提及次数/首次出场并列展示）。</summary>
    [ObservableProperty]
    private string _appearanceStatsText = "";

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteGlyph));

    // ============ 属性字段区 ============

    /// <summary>属性字段行（按定义 sort_order；模板字段由 CreateAsync 自动插入）。</summary>
    public ObservableCollection<EntryFieldRowViewModel> Fields { get; } = new();

    // ============ 图片集区 ============

    /// <summary>图片行（缩略图网格数据源）。</summary>
    public ObservableCollection<EntryImageRowViewModel> Images { get; } = new();

    /// <summary>图片集为空（显示空态引导）。</summary>
    public bool HasNoImages => Images.Count == 0;

    // ============ 关联词条区：语义关系 ============

    /// <summary>语义关系行（from+to 双向合并展示，Modules/04 §7.2）。</summary>
    public ObservableCollection<EntryRelationRowViewModel> Relations { get; } = new();

    /// <summary>可添加的目标词条候选（全量 ≤200，供 ComboBox 选择器）。</summary>
    public ObservableCollection<EntryDto> PickerEntries { get; } = new();

    /// <summary>关系类型下拉（10 枚举 + 显示名）。</summary>
    public IReadOnlyList<RelTypeOption> RelationTypeOptions { get; } =
        WorldviewTexts.RelationTypes.Select(t => new RelTypeOption(t, WorldviewTexts.RelationText(t))).ToList();

    /// <summary>新关系目标词条（选择器选中项；null=未选）。</summary>
    [ObservableProperty]
    private EntryDto? _newRelationTarget;

    /// <summary>新关系类型（默认第一项=亲子）。</summary>
    [ObservableProperty]
    private RelTypeOption _newRelationType = null!;

    /// <summary>新关系补充说明（Custom 时必填，Modules/04 §7.1）。</summary>
    [ObservableProperty]
    private string _newRelationText = "";

    /// <summary>新关系是否对称（默认按关系类型取约定值）。</summary>
    [ObservableProperty]
    private bool _newRelationBidirectional;

    /// <summary>关系类型变化 → 按约定回填默认对称值（用户可再改）。</summary>
    partial void OnNewRelationTypeChanged(RelTypeOption value)
        => NewRelationBidirectional = WorldviewTexts.RelationDefaultBidirectional(value.Value);

    // ============ 关联词条区：参见链接 ============

    /// <summary>参见链接行（from+to 双向合并展示）。</summary>
    public ObservableCollection<EntryLinkRowViewModel> Links { get; } = new();

    /// <summary>新参见目标词条（选择器选中项）。</summary>
    [ObservableProperty]
    private EntryDto? _newLinkTarget;

    /// <summary>新参见说明（可空）。</summary>
    [ObservableProperty]
    private string _newLinkNote = "";

    // ============ 出场与候选提及区 ============

    /// <summary>出场记录行（Confirmed；默认展示，Modules/04 §8.1）。</summary>
    public ObservableCollection<AppearanceRowViewModel> Appearances { get; } = new();

    /// <summary>待确认提及行（Candidate；确认/忽略按钮在此）。</summary>
    public ObservableCollection<AppearanceRowViewModel> Candidates { get; } = new();

    /// <summary>是否含待确认（出场列表切换开关；Candidate 标注待确认徽标）。</summary>
    [ObservableProperty]
    private bool _includeCandidatesInList;

    /// <summary>是否有待确认候选（区块显隐）。</summary>
    public bool HasCandidates => Candidates.Count > 0;

    /// <summary>出场列表为空（空态文案）。</summary>
    public bool HasNoAppearances => Appearances.Count == 0;

    // ============ 别名区 ============

    /// <summary>别名行（name 视为内建别名不在此列；别名参与自动扫描说明见区块脚注）。</summary>
    public ObservableCollection<EntryAliasRowViewModel> Aliases { get; } = new();

    /// <summary>新别名输入（回车或按钮添加；UNIQUE 校验由服务端抛 InvalidArgument 转译 Toast）。</summary>
    [ObservableProperty]
    private string _newAliasText = "";

    // ============ 装载与刷新 ============

    /// <summary>装载词条详情（详情页八区载荷一次性装配）。</summary>
    /// <param name="entryId">词条主键。</param>
    public async Task LoadAsync(int entryId)
    {
        if (entryId <= 0)
        {
            return;
        }
        try
        {
            var detail = await _entries.GetDetailAsync(entryId, CancellationToken.None);
            AttachmentsRoot = ResolveAttachmentsRoot();
            EntryId = detail.Id;
            TypeText = WorldviewTexts.TypeText(detail.Type);
            TypeBrushKey = WorldviewTexts.TypeBrushKey(detail.Type);
            NameText = detail.Name;
            SummaryText = detail.Summary;
            _detailTextTimer.Stop(); // 重建载荷：停掉旧防抖，避免旧文本覆盖新词条
            DetailText = detail.DetailText;
            IsFavorite = detail.Favorite;
            MetaText = $"创建于 {detail.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} · 更新于 {detail.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";

            // 出场统计口径（Modules/04 §8.1）：章节数=Confirmed 去重章数；累计=Confirmed 行数；Candidate 不计
            AppearanceStatsText = detail.FirstChapterId is null
                ? "尚无已确认出场记录"
                : $"出场 {detail.ChapterCount} 章 · 累计提及 {detail.ConfirmedCount} 次 · 首次出场《{detail.FirstChapterTitle}》";

            // 属性字段：重建行集合（行 VM 自带按值类型渲染的状态；即时类控件经 SaveRequested 即发即存）
            Fields.Clear();
            foreach (var f in detail.Fields)
            {
                var row = new EntryFieldRowViewModel(f, detail.Id);
                row.SaveRequested += r => _ = SaveFieldAsync(r); // 单选/布尔/多选/词条关联变化即时落库
                Fields.Add(row);
            }

            // 图片集
            Images.Clear();
            foreach (var img in detail.Images)
            {
                Images.Add(new EntryImageRowViewModel(img, AttachmentsRoot));
            }
            OnPropertyChanged(nameof(HasNoImages));

            // 语义关系与参见（from+to 双向合并已由服务保证）
            Relations.Clear();
            foreach (var r in detail.Relations)
            {
                Relations.Add(new EntryRelationRowViewModel(r));
            }
            Links.Clear();
            foreach (var l in detail.Links)
            {
                Links.Add(new EntryLinkRowViewModel(l));
            }

            // 选择器候选：全量词条（≤200，排除自身；同名候选并列展示由服务不拦重名保证）
            PickerEntries.Clear();
            var all = await _entries.SearchAsync("", null, CancellationToken.None);
            foreach (var e in all.Where(e => e.Id != detail.Id))
            {
                PickerEntries.Add(e);
            }

            // 别名
            Aliases.Clear();
            foreach (var a in detail.Aliases)
            {
                Aliases.Add(new EntryAliasRowViewModel(a));
            }

            // 同名提示（Modules/04 §9.1）：FindByNameAsync 返回全部同名词条
            var sameNames = await _entries.FindByNameAsync(detail.Name, CancellationToken.None);
            SameNameHint = sameNames.Count > 1
                ? $"另有 {sameNames.Count - 1} 个同名词条，确认提及与关系添加时请注意消歧。"
                : "";

            // 出场与候选提及（Candidate 单独区块承载确认/忽略）
            await ReloadAppearancesAsync();

            // 新增关系表单复位（目标/说明清空，类型保默认）
            NewRelationTarget = null;
            NewRelationText = "";
            NewLinkTarget = null;
            NewLinkNote = "";
        }
        catch (Mojing.Core.MojingException ex)
        {
            _log.Error("Worldview", $"装载词条详情失败 #{entryId}", ex);
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", $"装载词条详情失败 #{entryId}", ex);
            ToastRequested?.Invoke(this, "词条详情加载失败，请查看日志后重试。");
        }
    }

    /// <summary>外部触发整体刷新（EntriesChanged 广播到达时由父页调用）。</summary>
    public Task ReloadAsync() => LoadAsync(EntryId);

    /// <summary>定位项目附件根目录（库文件旁 attachments/；未打开项目返回 null）。</summary>
    private string? ResolveAttachmentsRoot()
    {
        var dbPath = _dbProvider.Current?.DbPath;
        var dir = dbPath is null ? null : Path.GetDirectoryName(dbPath);
        return dir is null ? null : Path.Combine(dir, "attachments");
    }

    // ============ 命令：基本信息 ============

    /// <summary>Toast 请求（视图层经壳层呈现；VM 不触碰视图类型）。</summary>
    public event EventHandler<string>? ToastRequested;

    /// <summary>保存基本信息（名称/摘要）：UpdateAsync 传 null 表示介绍列不变（Modules/04 §9.4 重命名不回改提及快照）。</summary>
    [RelayCommand]
    private async Task SaveBasicAsync()
    {
        if (EntryId <= 0)
        {
            return;
        }
        var name = NameText.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ToastRequested?.Invoke(this, "词条名不能为空。");
            return;
        }
        try
        {
            // 基本信息：名称/摘要落库；detail_text 传 null 表示该列不变（由介绍区防抖单独保存）
            await _entries.UpdateAsync(EntryId, name, SummaryText, null, CancellationToken.None);
            ToastRequested?.Invoke(this, "基本信息已保存。");

            // 重命名后刷新同名提示（Modules/04 §9.1）
            var sameNames = await _entries.FindByNameAsync(name, CancellationToken.None);
            SameNameHint = sameNames.Count > 1
                ? $"另有 {sameNames.Count - 1} 个同名词条，确认提及与关系添加时请注意消歧。"
                : "";
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>介绍文本变化 → 重启 5s 防抖（自动保存环，AD-008 语义）。</summary>
    partial void OnDetailTextChanged(string value)
    {
        if (EntryId > 0)
        {
            _detailTextTimer.Stop();
            _detailTextTimer.Start();
        }
    }

    /// <summary>手动保存介绍（按钮入口；与防抖共用落库路径）。</summary>
    [RelayCommand]
    private Task SaveDetailCommandAsync() => SaveDetailTextAsync();

    /// <summary>介绍文本落库（防抖到点/手动保存共用）。</summary>
    private async Task SaveDetailTextAsync()
    {
        if (EntryId <= 0)
        {
            return;
        }
        try
        {
            // 介绍落库：name/summary 传 null 表示列不变（UpdateAsync 契约）
            await _entries.UpdateAsync(EntryId, null, null, DetailText, CancellationToken.None);
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", $"保存介绍失败 #{EntryId}", ex);
        }
    }

    /// <summary>切换收藏（头部星标；服务端广播 FavoriteChanged 驱动列表星标刷新）。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (EntryId <= 0)
        {
            return;
        }
        try
        {
            // 收藏切换：favorite 0/1（AD-048）
            await _entries.SetFavoriteAsync(EntryId, !IsFavorite, CancellationToken.None);
            IsFavorite = !IsFavorite;
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>删除词条（危险确认：影响面由当前详情 DTO 汇总；Modules/04 §12 确认弹窗）。</summary>
    [RelayCommand]
    private async Task DeleteEntryAsync()
    {
        if (EntryId <= 0)
        {
            return;
        }
        var aliasCount = Aliases.Count;
        var fieldCount = Fields.Count;
        var relationCount = Relations.Count;
        var linkCount = Links.Count;
        var imageCount = Images.Count;
        var mentionCount = Appearances.Count + Candidates.Count;
        var summary = $"将级联清除：别名 {aliasCount} · 字段值 {fieldCount} · 关系 {relationCount} · 参见 {linkCount} · 提及 {mentionCount} · 图片关联 {imageCount}。";
        // 删除前影响面确认（Modules/04 §1/§12；删除=单事务级联，不可撤销）
        if (!_dialogs.Confirm($"删除词条「{NameText}」", $"确定删除该词条吗？此操作不可撤销。\n{summary}", "删除", danger: true))
        {
            return;
        }
        try
        {
            // 删除执行：服务端返回权威影响面（别名/关系/提及等计数）用于事后核对展示
            var impact = await _entries.DeleteAsync(EntryId, CancellationToken.None);
            ToastRequested?.Invoke(this, $"已删除词条「{impact.Name}」（级联：关系 {impact.RelationCount} · 提及 {impact.MentionCount} · 图片 {impact.ImageCount}）。");
            _deletedCallback?.Invoke();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", $"删除词条失败 #{EntryId}", ex);
            ToastRequested?.Invoke(this, "删除失败，请查看日志后重试。");
        }
    }

    // ============ 属性字段保存 ============

    /// <summary>保存字段值入口：行 VM 的 SaveRequested 事件与文本行失焦统一汇入。</summary>
    /// <param name="row">字段行。</param>
    public async Task SaveFieldAsync(EntryFieldRowViewModel row)
    {
        if (EntryId <= 0 || row is null)
        {
            return;
        }
        try
        {
            // Number 校验（Modules/04 §3.1：写入时校验可解析；非法值不落库并提示）
            if (row.ValueType == "Number" && !string.IsNullOrWhiteSpace(row.ValueText)
                && !decimal.TryParse(row.ValueText.Trim(), out _))
            {
                ToastRequested?.Invoke(this, $"字段「{row.Label}」需输入数字，当前值未保存。");
                return;
            }
            // 字段值 upsert：UNIQUE(entry_id, field_id)（Modules/04 §3.2）
            await _entries.SaveFieldAsync(EntryId, row.DefinitionId, row.ValueText, CancellationToken.None);
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", $"保存字段失败 #{EntryId}/{row.FieldKey}", ex);
        }
    }

    // ============ 图片集命令 ============

    /// <summary>添加图片：多选文件 → 逐张 AddImageAsync（服务内部经 IAssetService.ImportAsync 去重落盘）。</summary>
    [RelayCommand]
    private async Task AddImagesAsync()
    {
        if (EntryId <= 0)
        {
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加词条图片",
            Filter = "支持的图片格式|*.png;*.jpg;*.jpeg;*.webp;*.gif|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        var ok = 0;
        foreach (var path in dialog.FileNames)
        {
            try
            {
                // 导入即复制进项目 attachments/（与原文件脱钩，Modules/04 §6.1 红线）
                await _entries.AddImageAsync(EntryId, path, CancellationToken.None);
                ok++;
            }
            catch (Mojing.Core.MojingException ex)
            {
                ToastRequested?.Invoke(this, $"{Path.GetFileName(path)}：{ex.UserMessage}");
            }
        }
        if (ok > 0)
        {
            await ReloadImagesAsync(); // 重建图片集（排序/缩略图路径刷新）
            ToastRequested?.Invoke(this, $"已添加 {ok} 张图片。");
        }
    }

    /// <summary>删除图片（确认弹窗；引用计数−1，归 0 转孤儿登记不自动删文件，Modules/04 §6.4）。</summary>
    [RelayCommand]
    public async Task RemoveImageAsync(EntryImageRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        if (!_dialogs.Confirm("删除图片", $"确定删除该图片吗？图注「{(string.IsNullOrEmpty(row.Caption) ? "（无）" : row.Caption)}」将一并移除。", "删除", danger: true))
        {
            return;
        }
        try
        {
            // 删除图片行：引用计数由服务维护（Modules/04 §6.3）
            await _entries.RemoveImageAsync(row.Id, CancellationToken.None);
            await ReloadImagesAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>图片上移/下移重排（delta=-1/+1；同事务批量更新 sort_order，Modules/04 §6.3）。</summary>
    public async Task MoveImageAsync(EntryImageRowViewModel row, int delta)
    {
        var index = Images.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Images.Count)
        {
            return;
        }
        Images.Move(index, target); // 视图先动（直观反馈），随后落库连续序
        try
        {
            // 重排落库：按当前视觉顺序提交 0..N-1 连续 sort_order
            await _entries.ReorderImagesAsync(EntryId, Images.Select(i => i.Id).ToList(), CancellationToken.None);
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
            await ReloadImagesAsync(); // 失败回滚为服务端顺序
        }
    }

    /// <summary>保存图注（行内编辑失焦汇入；UpdateImageCaptionAsync 单行更新）。</summary>
    public async Task SaveImageCaptionAsync(EntryImageRowViewModel row)
    {
        if (row is null)
        {
            return;
        }
        try
        {
            // 图注落库（Modules/04 §6.3：行内编辑失焦保存）
            await _entries.UpdateImageCaptionAsync(row.Id, row.Caption, CancellationToken.None);
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>重建图片集（增删/重排/图注保存后刷新缩略图网格）。</summary>
    private async Task ReloadImagesAsync()
    {
        var detail = await _entries.GetDetailAsync(EntryId, CancellationToken.None);
        Images.Clear();
        foreach (var img in detail.Images)
        {
            Images.Add(new EntryImageRowViewModel(img, AttachmentsRoot));
        }
        OnPropertyChanged(nameof(HasNoImages));
    }

    // ============ 语义关系命令 ============

    /// <summary>添加语义关系（写入前目标必选；Custom 必填说明；同向/反向去重由服务校验）。</summary>
    [RelayCommand]
    private async Task AddRelationAsync()
    {
        if (EntryId <= 0 || NewRelationTarget is null)
        {
            ToastRequested?.Invoke(this, "请先在下拉中选择关系目标词条。");
            return;
        }
        if (NewRelationType.Value == "Custom" && string.IsNullOrWhiteSpace(NewRelationText))
        {
            ToastRequested?.Invoke(this, "自定义关系必须填写关系说明。");
            return;
        }
        try
        {
            // 新增关系：同向+反向去重、自环拒绝由服务端保证（Modules/04 §7.1/M0 §5）
            await _entries.AddRelationAsync(EntryId, NewRelationTarget.Id, NewRelationType.Value,
                NewRelationText.Trim(), NewRelationBidirectional, CancellationToken.None);
            NewRelationText = "";
            await ReloadRelationsAndLinksAsync();
            ToastRequested?.Invoke(this, $"已添加与「{NewRelationTarget.Name}」的关系。");
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>删除语义关系（独立确认弹窗显示双方名称，Modules/04 §7.2）。</summary>
    [RelayCommand]
    public async Task RemoveRelationAsync(EntryRelationRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        if (!_dialogs.Confirm("删除关系", $"确定删除「{row.OtherName}」的{row.RelationDisplay}关系吗？", "删除", danger: true))
        {
            return;
        }
        try
        {
            await _entries.RemoveRelationAsync(row.Id, CancellationToken.None);
            await ReloadRelationsAndLinksAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>添加参见链接（弱引用，仅导航跳转；UNIQUE 同对去重由服务校验，Modules/04 §7.2）。</summary>
    [RelayCommand]
    private async Task AddLinkAsync()
    {
        if (EntryId <= 0 || NewLinkTarget is null)
        {
            ToastRequested?.Invoke(this, "请先在下拉中选择参见目标词条。");
            return;
        }
        try
        {
            await _entries.AddLinkAsync(EntryId, NewLinkTarget.Id, NewLinkNote.Trim(), CancellationToken.None);
            NewLinkNote = "";
            await ReloadRelationsAndLinksAsync();
            ToastRequested?.Invoke(this, $"已添加到「{NewLinkTarget.Name}」的参见。");
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>删除参见链接（确认弹窗）。</summary>
    [RelayCommand]
    public async Task RemoveLinkAsync(EntryLinkRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        if (!_dialogs.Confirm("断开参见", $"确定断开与「{row.OtherName}」的参见吗？", "删除", danger: true))
        {
            return;
        }
        try
        {
            await _entries.RemoveLinkAsync(row.Id, CancellationToken.None);
            await ReloadRelationsAndLinksAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>重建关系与参见列表（增删后的区块局部刷新，避免整页滚动位置丢失）。</summary>
    private async Task ReloadRelationsAndLinksAsync()
    {
        var relations = await _entries.GetRelationsAsync(EntryId, CancellationToken.None);
        Relations.Clear();
        foreach (var r in relations)
        {
            Relations.Add(new EntryRelationRowViewModel(r));
        }
        // 参见列表随详情载荷重建（GetDetailAsync 含 Links 双向合并）
        var detail = await _entries.GetDetailAsync(EntryId, CancellationToken.None);
        Links.Clear();
        foreach (var l in detail.Links)
        {
            Links.Add(new EntryLinkRowViewModel(l));
        }
    }

    // ============ 出场与候选命令 ============

    /// <summary>重建出场列表与候选区（统计头一并刷新）。</summary>
    private async Task ReloadAppearancesAsync()
    {
        try
        {
            // 出场查询入口 A：Confirmed + 候选（includeCandidates=true，Modules/04 §8.1）
            var all = await _entries.GetAppearanceAsync(EntryId, true, CancellationToken.None);
            Appearances.Clear();
            foreach (var m in all.Where(m => m.Status == MentionStatus.Confirmed))
            {
                Appearances.Add(new AppearanceRowViewModel(m));
            }
            Candidates.Clear();
            foreach (var m in all.Where(m => m.Status == MentionStatus.Candidate))
            {
                Candidates.Add(new AppearanceRowViewModel(m));
            }
            OnPropertyChanged(nameof(HasCandidates));
            OnPropertyChanged(nameof(HasNoAppearances));
            AppearanceStatsText = Appearances.Count == 0
                ? "尚无已确认出场记录"
                : $"已确认提及 {Appearances.Count} 次 · 待确认候选 {Candidates.Count} 条";
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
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
            await ReloadAppearancesAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>忽略候选提及（status→Ignored；永不再出现于候选与统计）。</summary>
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
            await ReloadAppearancesAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>出场记录点击 → 跳章（壳层切写作台并装载该章，偏移口径 AD-007；v1 仅定位到章）。</summary>
    [RelayCommand]
    private void JumpToAppearance(AppearanceRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        _jumpToChapter?.Invoke(row.ChapterId, row.ChapterTitle);
    }

    /// <summary>出场列表"含待确认"开关变化 → 重载列表（Candidate 行标注待确认徽标）。</summary>
    partial void OnIncludeCandidatesInListChanged(bool value) => _ = ReloadAppearancesAsync();

    // ============ 别名命令 ============

    /// <summary>添加别名（UNIQUE 校验服务端保证；别名 ≥2 字才参与自动扫描，单字可登记但排除，AD-025）。</summary>
    [RelayCommand]
    private async Task AddAliasAsync()
    {
        if (EntryId <= 0 || string.IsNullOrWhiteSpace(NewAliasText))
        {
            return;
        }
        try
        {
            // 别名登记：参与提及相关扫描的模式集（Modules/04 §2.1）
            await _entries.AddAliasAsync(EntryId, NewAliasText.Trim(), CancellationToken.None);
            NewAliasText = "";
            await ReloadAliasesAsync();
            ToastRequested?.Invoke(this, "别名已添加，下次章节保存时参与提及扫描。");
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>删除别名（别名行内 × 按钮）。</summary>
    [RelayCommand]
    public async Task RemoveAliasAsync(EntryAliasRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }
        try
        {
            await _entries.RemoveAliasAsync(row.Id, CancellationToken.None);
            await ReloadAliasesAsync();
        }
        catch (Mojing.Core.MojingException ex)
        {
            ToastRequested?.Invoke(this, ex.UserMessage);
        }
    }

    /// <summary>重建别名列表（增删后局部刷新）。</summary>
    private async Task ReloadAliasesAsync()
    {
        var detail = await _entries.GetDetailAsync(EntryId, CancellationToken.None);
        Aliases.Clear();
        foreach (var a in detail.Aliases)
        {
            Aliases.Add(new EntryAliasRowViewModel(a));
        }
    }
}

/// <summary>关系类型下拉项 VM（枚举值 + 中文显示名）。</summary>
public sealed record RelTypeOption(string Value, string Text);

/// <summary>
/// 属性字段行 VM：按定义 value_type 承载编辑状态（值恒为 TEXT，按类型解释，AD-057）。
/// 即时类控件（单选/布尔/多选/词条关联）通过 SaveRequested 即发即存；文本类由失焦汇入（详情 VM 侧统一落库）。
/// </summary>
public partial class EntryFieldRowViewModel : ObservableObject
{
    private readonly EntryFieldDto _dto; // 原始定义+当前值

    /// <param name="dto">字段定义与值投影。</param>
    /// <param name="entryId">所属词条主键（保存定位键之一）。</param>
    public EntryFieldRowViewModel(EntryFieldDto dto, int entryId)
    {
        _dto = dto;
        EntryId = entryId;
        _valueText = dto.ValueText;
        // 多选项状态：选项集拆分 + 当前值拆分勾选（value 以竖线分隔，Modules/04 §3.1）
        Options = dto.OptionsText.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var selected = dto.ValueType == "MultiOption"
            ? dto.ValueText.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet()
            : new HashSet<string>();
        MultiOptions = new ObservableCollection<MultiOptionItem>(
            Options.Select(o => new MultiOptionItem(o, selected.Contains(o))));
        foreach (var item in MultiOptions)
        {
            item.CheckedChanged += OnMultiOptionChanged; // 勾选变化 → 重算值并请求保存
        }
    }

    /// <summary>所属词条主键。</summary>
    public int EntryId { get; }

    /// <summary>字段定义主键（写入定位键）。</summary>
    public int DefinitionId => _dto.DefinitionId;

    /// <summary>字段键（英文标识）。</summary>
    public string FieldKey => _dto.FieldKey;

    /// <summary>显示名（如"生日"）。</summary>
    public string Label => _dto.Label;

    /// <summary>值类型（九值文本，控件渲染分支依据）。</summary>
    public string ValueType => _dto.ValueType;

    /// <summary>必填标记（缺失由 R06 提示，不阻塞编辑）。</summary>
    public bool IsRequired => _dto.IsRequired;

    /// <summary>必填徽标文本（空值且必填时提示）。</summary>
    public string RequiredMark => _dto.IsRequired ? "必填" : "";

    /// <summary>选项集（Option/MultiOption 用）。</summary>
    public string[] Options { get; }

    /// <summary>单选下拉项（首位空串 = 未设置；选择即存）。</summary>
    public string[] OptionsWithEmpty => new[] { "" }.Concat(Options).ToArray();

    /// <summary>多选项勾选状态集合。</summary>
    public ObservableCollection<MultiOptionItem> MultiOptions { get; }

    /// <summary>录入提示（Date/FuzzyDate/Number 等）。</summary>
    public string HintText => WorldviewTexts.FieldHint(ValueType);

    /// <summary>当前值文本（空串=未填写；所有控件最终归一到此属性）。</summary>
    [ObservableProperty]
    private string _valueText;

    /// <summary>布尔开关绑定（'0'/'1' 与布尔互转）。</summary>
    public bool BoolValue
    {
        get => ValueText == "1";
        set
        {
            ValueText = value ? "1" : "0";
            SaveRequested?.Invoke(this); // 布尔切换即存（Modules/04 §3.2 新写入即时校验）
        }
    }

    /// <summary>单选下拉绑定（空=未设置项；选择即存）。</summary>
    public string SelectedOption
    {
        get => ValueText;
        set
        {
            ValueText = value ?? "";
            SaveRequested?.Invoke(this);
        }
    }

    /// <summary>词条关联下拉项（value_text 存目标 entry_id 十进制文本；空=未设置）。</summary>
    public string SelectedRefId
    {
        get => ValueText;
        set
        {
            ValueText = value ?? "";
            SaveRequested?.Invoke(this);
        }
    }

    /// <summary>需要保存请求（即时类控件触发；详情 VM 统一执行 SaveFieldAsync）。</summary>
    public event Action<EntryFieldRowViewModel>? SaveRequested;

    /// <summary>多选项勾选变化 → 重算竖线分隔值并请求保存。</summary>
    private void OnMultiOptionChanged()
    {
        ValueText = string.Join("|", MultiOptions.Where(m => m.IsChecked).Select(m => m.Text));
        SaveRequested?.Invoke(this);
    }

    /// <summary>值文本程序性回填（保存失败回滚等场景；不发保存请求）。</summary>
    public void SetValueTextQuiet(string text)
    {
        ValueText = text; // 经生成属性赋值（自动通知 ValueText）
        OnPropertyChanged(nameof(BoolValue));
        OnPropertyChanged(nameof(SelectedOption));
        OnPropertyChanged(nameof(SelectedRefId));
    }
}

/// <summary>多选项勾选项 VM（选项文本 + 勾选态；勾选变化经事件回调宿主行重算）。</summary>
public sealed partial class MultiOptionItem : ObservableObject
{
    /// <param name="text">选项文本。</param>
    /// <param name="isChecked">初始勾选态。</param>
    public MultiOptionItem(string text, bool isChecked)
    {
        Text = text;
        _isChecked = isChecked;
    }

    /// <summary>选项文本。</summary>
    public string Text { get; }

    /// <summary>勾选态（变化时通知宿主）。</summary>
    [ObservableProperty]
    private bool _isChecked;

    /// <summary>勾选变化事件（宿主行订阅重算值）。</summary>
    public event Action? CheckedChanged;

    partial void OnIsCheckedChanged(bool value) => CheckedChanged?.Invoke();
}

/// <summary>词条图片行 VM：缩略图/原图绝对路径与展示字段（rel_path 相对 attachments/，Security/03 §4）。</summary>
public partial class EntryImageRowViewModel : ObservableObject
{
    /// <param name="dto">图片行投影。</param>
    /// <param name="attachmentsRoot">附件根目录（null=未打开项目，路径留空）。</param>
    public EntryImageRowViewModel(EntryImageDto dto, string? attachmentsRoot)
    {
        _dto = dto;
        var root = attachmentsRoot is null ? "" : attachmentsRoot;
        // 相对路径 → 绝对路径（'/' 归一为系统分隔符；缩略图缺失时显示占位，Modules/04 §6.2）
        ThumbPath = dto.ThumbRelPath is null ? "" : Path.Combine(root, dto.ThumbRelPath.Replace('/', Path.DirectorySeparatorChar));
        OriginalPath = string.IsNullOrEmpty(dto.RelPath) ? "" : Path.Combine(root, dto.RelPath.Replace('/', Path.DirectorySeparatorChar));
        _caption = dto.Caption;
    }

    private readonly EntryImageDto _dto; // 原始数据行

    /// <summary>图片行主键（重排/删除/图注定位键）。</summary>
    public int Id => _dto.Id;

    /// <summary>缩略图绝对路径（空=生成失败显示占位）。</summary>
    public string ThumbPath { get; }

    /// <summary>原图绝对路径（点击缩略图查看大图）。</summary>
    public string OriginalPath { get; }

    /// <summary>缩略图是否缺失（占位图 + 提示徽标，Modules/04 §6.2）。</summary>
    public bool IsThumbMissing => string.IsNullOrEmpty(ThumbPath) || !File.Exists(ThumbPath);

    /// <summary>尺寸展示文本（宽×高；解码失败为"—"）。</summary>
    public string SizeText => _dto.Width is int w && _dto.Height is int h ? $"{w}×{h}" : "—";

    /// <summary>图注（行内编辑，失焦保存）。</summary>
    [ObservableProperty]
    private string _caption;
}

/// <summary>语义关系行 VM：方向 + 对端 + 关系显示名（from+to 双向合并，Modules/04 §7.2）。</summary>
public sealed class EntryRelationRowViewModel
{
    /// <param name="dto">关系行投影。</param>
    public EntryRelationRowViewModel(EntryRelationDto dto) => Dto = dto;

    /// <summary>原始数据行。</summary>
    public EntryRelationDto Dto { get; }

    /// <summary>关系行主键（删除定位键）。</summary>
    public int Id => Dto.Id;

    /// <summary>对端词条名（查询词条之外的一方）。</summary>
    public string OtherName => Dto.IsOutgoing ? Dto.ToName : Dto.FromName;

    /// <summary>方向箭头（发起=→；反向查得=←；展示按 from→to 原样并标注方向）。</summary>
    public string DirectionGlyph => Dto.IsOutgoing ? "→" : "←";

    /// <summary>关系显示名（rel_text 非空优先，否则类型显示名）。</summary>
    public string RelationDisplay => string.IsNullOrWhiteSpace(Dto.RelText)
        ? WorldviewTexts.RelationText(Dto.RelType)
        : $"{WorldviewTexts.RelationText(Dto.RelType)}（{Dto.RelText}）";

    /// <summary>对称标记（对称线无箭头，Modules/05 §2.1）。</summary>
    public string BidirectionalMark => Dto.Bidirectional ? "对称" : "";
}

/// <summary>参见链接行 VM（弱引用；from+to 双向合并）。</summary>
public sealed class EntryLinkRowViewModel
{
    /// <param name="dto">链接行投影。</param>
    public EntryLinkRowViewModel(EntryLinkDto dto) => Dto = dto;

    /// <summary>原始数据行。</summary>
    public EntryLinkDto Dto { get; }

    /// <summary>链接行主键（删除定位键）。</summary>
    public int Id => Dto.Id;

    /// <summary>对端词条名。</summary>
    public string OtherName => Dto.IsOutgoing ? Dto.ToName : Dto.FromName;

    /// <summary>参见说明（空给占位）。</summary>
    public string NoteText => string.IsNullOrWhiteSpace(Dto.Note) ? "（无说明）" : Dto.Note;

    /// <summary>方向箭头。</summary>
    public string DirectionGlyph => Dto.IsOutgoing ? "→" : "←";
}

/// <summary>别名行 VM。</summary>
public sealed class EntryAliasRowViewModel
{
    /// <param name="dto">别名行投影。</param>
    public EntryAliasRowViewModel(EntryAliasDto dto) => Dto = dto;

    /// <summary>原始数据行。</summary>
    public EntryAliasDto Dto { get; }

    /// <summary>别名行主键（删除定位键）。</summary>
    public int Id => Dto.Id;

    /// <summary>别名文本。</summary>
    public string AliasText => Dto.AliasText;

    /// <summary>扫描参与说明（≥2 字参与自动扫描；单字仅登记不扫描，AD-025）。</summary>
    public string ScanMark => Dto.AliasText.Length >= 2 ? "参与扫描" : "不参与扫描";
}

/// <summary>出场/候选提及行 VM（MentionDto 投影；章节 + 上下文片段 + 状态徽标，Modules/04 §8.1）。</summary>
public sealed class AppearanceRowViewModel
{
    /// <param name="dto">提及行投影。</param>
    public AppearanceRowViewModel(MentionDto dto) => Dto = dto;

    /// <summary>原始数据行。</summary>
    public MentionDto Dto { get; }

    /// <summary>提及行主键（确认/忽略定位键）。</summary>
    public long Id => Dto.Id;

    /// <summary>所在章节主键（跳章定位键）。</summary>
    public int ChapterId => Dto.ChapterId;

    /// <summary>章标题（卷章序展示）。</summary>
    public string ChapterTitle => Dto.ChapterTitle;

    /// <summary>上下文片段（前文 + 命中 + 后文；空白已由服务压缩）。</summary>
    public string ContextText => $"{Dto.ContextBefore}{Dto.MatchedText}{Dto.ContextAfter}".Trim();

    /// <summary>命中文本快照（重命名不回改，Modules/04 §9.4）。</summary>
    public string MatchedText => Dto.MatchedText;

    /// <summary>状态徽标文本。</summary>
    public string StatusText => WorldviewTexts.MentionStatusText(Dto.Status);

    /// <summary>状态徽标画刷资源键。</summary>
    public string StatusBrushKey => WorldviewTexts.MentionStatusBrushKey(Dto.Status);

    /// <summary>是否待确认（显示确认/忽略按钮）。</summary>
    public bool IsCandidate => Dto.Status == MentionStatus.Candidate;

    /// <summary>偏移展示（0 基 char 口径，AD-007）。</summary>
    public string OffsetText => $"@{Dto.StartOffset}";
}
