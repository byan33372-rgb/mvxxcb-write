using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 一致性检查面板 VM（所属 Mojing.App/Modules/Worldview，Agent06 M4；设定库页内页签 2）：
/// CheckAllAsync 全量检查 R01~R11 → 发现列表（规则 ID/级别色点/词条位置/证据/建议）。
/// 只读红线（M10 §4.2）：检查服务无写方法——本面板绝不自动修复，仅提示"修复请到对应词条手动处理"。
/// </summary>
public partial class ConsistencyPanelViewModel : ObservableObject
{
    private readonly IEntryConsistencyService _consistency; // 一致性检查服务（只读）
    private readonly ILogWriter _log;                       // 应用日志
    private MainWindowViewModel? _shell;                    // 壳层引用（Toast）
    private Func<int, Task>? _openEntryRequested;           // 发现项定位回调（父页注入：跳对应词条详情）

    /// <param name="consistency">一致性检查服务。</param>
    /// <param name="log">应用日志器。</param>
    public ConsistencyPanelViewModel(IEntryConsistencyService consistency, ILogWriter log)
    {
        _consistency = consistency;
        _log = log;
    }

    /// <summary>壳层引用回填（Toast）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    /// <summary>父页注入定位回调（entryId → 列表页签开详情）。</summary>
    public void SetOpenEntryRequested(Func<int, Task> callback) => _openEntryRequested = callback;

    // ============ 页面状态 ============

    /// <summary>检查进行中（按钮禁用 + 提示，UX/03 §14 加载态）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>上次检查时间展示（本地时间；未检查过显示"—"）。</summary>
    [ObservableProperty]
    private string _lastRunText = "—";

    /// <summary>是否已有检查结果（父页判断首次切入是否自动跑）。</summary>
    public bool HasResult => Findings.Count > 0 || _hasRunOnce;

    private bool _hasRunOnce; // 已至少跑过一轮（零发现也计，避免重复自动跑）

    /// <summary>发现列表（CheckAllAsync 结果，R01~R11）。</summary>
    public ObservableCollection<FindingRowViewModel> Findings { get; } = new();

    /// <summary>汇总头文本（发现计数按级别汇总；未发现问题显示对勾话术）。</summary>
    [ObservableProperty]
    private string _summaryText = "";

    /// <summary>错误/警告/提示计数文本。</summary>
    [ObservableProperty]
    private string _levelCountText = "";

    // ============ 检查 ============

    /// <summary>开始全书检查（CheckAllAsync：数千词条 <5s 目标，M10 §7；手动重跑同一入口）。</summary>
    [RelayCommand]
    public async Task RunAsync()
    {
        if (IsBusy)
        {
            return; // 防重入
        }
        IsBusy = true;
        try
        {
            // 全量检查 R01~R11（只读 SELECT；证据=查询结果直接投影，M10 §4.2）
            var findings = await _consistency.CheckAllAsync(CancellationToken.None);
            Findings.Clear();
            foreach (var f in findings)
            {
                Findings.Add(new FindingRowViewModel(f));
            }
            _hasRunOnce = true;
            LastRunText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var errors = findings.Count(f => f.Level == Mojing.Core.Enums.FindingLevel.Error);
            var warnings = findings.Count(f => f.Level == Mojing.Core.Enums.FindingLevel.Warning);
            var infos = findings.Count(f => f.Level == Mojing.Core.Enums.FindingLevel.Info);
            LevelCountText = $"错误 {errors} · 警告 {warnings} · 提示 {infos}";
            // 空态（UX/03 §14 未发现问题：对勾 + 话术）
            SummaryText = findings.Count == 0 ? "全书未见冲突 ✓" : $"共发现 {findings.Count} 处待复核问题";
            _shell?.ShowToast(findings.Count == 0 ? "一致性检查完成：全书未见冲突。" : $"一致性检查完成：发现 {findings.Count} 处问题。");
        }
        catch (Mojing.Core.MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Worldview", "一致性检查执行失败", ex);
            _shell?.ShowToast("一致性检查失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>定位发现项：跳关联词条详情（EntryId 锚；章节锚的时序类发现 v1 仅展示不跳转）。</summary>
    [RelayCommand]
    private async Task LocateAsync(FindingRowViewModel? row)
    {
        if (row is null || row.EntryId is null)
        {
            return;
        }
        if (_openEntryRequested is not null)
        {
            await _openEntryRequested(row.EntryId.Value);
        }
    }
}

/// <summary>
/// 一致性发现行 VM：规则 ID / 级别色点 / 位置 / 证据 / 建议（ConsistencyFinding 投影，M10 §3.2）。
/// </summary>
public sealed class FindingRowViewModel
{
    /// <param name="finding">发现数据行。</param>
    public FindingRowViewModel(Mojing.Core.Dtos.ConsistencyFinding finding) => Finding = finding;

    /// <summary>原始发现行。</summary>
    public Mojing.Core.Dtos.ConsistencyFinding Finding { get; }

    /// <summary>规则编号（R01~R11）。</summary>
    public string RuleId => Finding.RuleId;

    /// <summary>级别中文（错误/警告/提示）。</summary>
    public string LevelText => WorldviewTexts.LevelText(Finding.Level);

    /// <summary>级别色点画刷资源键。</summary>
    public string LevelBrushKey => WorldviewTexts.LevelBrushKey(Finding.Level);

    /// <summary>问题位置（如"词条《林晚照》· 属性字段 生日"）。</summary>
    public string Location => Finding.Location;

    /// <summary>证据摘要（违反值/计数的确切文本）。</summary>
    public string Evidence => Finding.Evidence;

    /// <summary>修复建议（M10 §2 规则表）。</summary>
    public string Suggestion => Finding.Suggestion;

    /// <summary>关联词条主键（定位锚；null=无锚不可定位）。</summary>
    public int? EntryId => Finding.EntryId;
}
