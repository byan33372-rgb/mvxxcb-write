using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Storage;

namespace Mojing.App.Modules.Settings;

/// <summary>
/// 备份历史行 VM：包装 BackupRecordDto 并派生展示字段（UX/03 §16 记录表：时间·大小·SHA-256 + 文件缺失徽标）。
/// </summary>
public sealed class BackupRowViewModel
{
    /// <param name="dto">备份历史条目。</param>
    public BackupRowViewModel(BackupRecordDto dto) => Dto = dto;

    /// <summary>原始数据行（备份/恢复后由列表重载重建）。</summary>
    public BackupRecordDto Dto { get; }

    /// <summary>备份主键。</summary>
    public long Id => Dto.Id;

    /// <summary>备份包相对路径（AD-064 相对化，随项目整体拷贝自洽）。</summary>
    public string FilePath => Dto.FilePath;

    /// <summary>备份时间文本（本地时间展示；库内 UTC 口径，AD-004）。</summary>
    public string TimeText => Dto.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>备份类型文本（BackupType 四类，Database/06 口径）。</summary>
    public string TypeText => Dto.Type switch
    {
        BackupType.Manual => "手动",
        BackupType.AutoExit => "退出自动",
        BackupType.PreMigration => "迁移前",
        BackupType.PreRestore => "恢复前",
        _ => Dto.Type.ToString(),
    };

    /// <summary>大小文本（KB 取整，过万转 MB）。</summary>
    public string SizeText => Dto.SizeBytes >= 1024 * 1024
        ? $"{Dto.SizeBytes / 1024d / 1024d:F1} MB"
        : $"{Math.Max(1, Dto.SizeBytes / 1024)} KB";

    /// <summary>SHA-256 前 12 位（完整值进 Tooltip）。</summary>
    public string ShaShort => Dto.Sha256.Length <= 12 ? Dto.Sha256 : Dto.Sha256[..12] + "…";

    /// <summary>完整 SHA-256（Tooltip 展示双保险校验值）。</summary>
    public string ShaFull => Dto.Sha256;

    /// <summary>磁盘文件是否存在（false 时行首标"文件缺失"徽标，任务口径）。</summary>
    public bool FileExists => Dto.FileExists;

    /// <summary>缺失徽标文本（FileExists=false 显示）。</summary>
    public string MissingText => Dto.FileExists ? string.Empty : "文件缺失";

    /// <summary>是否可恢复（文件在盘且非当前正在恢复）。</summary>
    public bool CanRestore => Dto.FileExists;
}

/// <summary>
/// 项目数据管理 VM（所属 Mojing.App/Modules/Settings，M3/M5 任务项 4，UX/03 §16 + IBackupService 契约）。
/// 职责：立即备份（Manual）→ 结果 Toast；备份历史列表（ListAsync，缺失标徽）；恢复向导（模态确认展示
/// 备份时间与当前数据时间 → RestoreAsync(null) → 提示"项目已关闭，请从工作台重新打开"）；
/// 完整性检查（full）→ 结果报告展示。
/// 边界：数据全部经 IBackupService / IProjectService；弹窗经 IDialogService；Toast 经壳层；
/// 未打开项目时整页引导禁用（AD-044 初始态）。
/// </summary>
public partial class DataManagementViewModel : ObservableObject
{
    private readonly IBackupService _backups;       // 备份与恢复服务（Mojing.Data）
    private readonly IProjectService _projects;     // 项目生命周期服务（恢复成功后关闭项目连接）
    private readonly AppPaths _paths;               // 数据根（当前库文件定位，展示"当前数据时间"）
    private readonly IDialogService _dialogs;       // 对话框编排收敛口
    private readonly ILogWriter _log;               // 应用日志
    private MainWindowViewModel? _shell;            // 壳层引用（组装根回填）

    /// <param name="backups">备份与恢复服务。</param>
    /// <param name="projects">项目生命周期服务。</param>
    /// <param name="paths">数据根提供方。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public DataManagementViewModel(
        IBackupService backups,
        IProjectService projects,
        AppPaths paths,
        IDialogService dialogs,
        ILogWriter log)
    {
        _backups = backups;
        _projects = projects;
        _paths = paths;
        _dialogs = dialogs;
        _log = log;
    }

    /// <summary>组装根建立壳层引用（Toast/项目上下文依赖）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ============ 页面状态 ============

    /// <summary>是否已打开项目（备份/恢复/完整性检查都以当前项目库为对象）。</summary>
    [ObservableProperty]
    private bool _hasProject;

    /// <summary>当前项目名（页头展示）。</summary>
    [ObservableProperty]
    private string _projectName = "";

    /// <summary>备份/恢复/检查进行中（按钮统一禁用，UX/03 §16 加载态）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>恢复结果横幅（成功引导文案；错误用 Toast，此处只放成功引导）。</summary>
    [ObservableProperty]
    private string _restoreNotice = "";

    /// <summary>完整性检查报告是否可见（检查完成后展开结果卡）。</summary>
    [ObservableProperty]
    private bool _isIntegrityReportVisible;

    /// <summary>完整性检查汇总文本（通过/存在问题 + 检查时间）。</summary>
    [ObservableProperty]
    private string _integritySummaryText = "";

    /// <summary>完整性检查问题明细（Ok=true 时为空）。</summary>
    public ObservableCollection<string> IntegrityIssues { get; } = new();

    // ============ 集合 ============

    /// <summary>备份历史行（ListAsync 输出；按创建时间倒序由服务保证）。</summary>
    public ObservableCollection<BackupRowViewModel> Backups { get; } = new();

    /// <summary>备份列表空态文案。</summary>
    [ObservableProperty]
    private string _backupsEmptyText = "";

    /// <summary>当前项目上下文是否可用（未打开项目时命令禁用并整页引导）。</summary>
    public bool CanOperate => HasProject && !IsBusy;

    /// <summary>忙碌/项目状态变化 → 联动命令可用性。</summary>
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanOperate));

    partial void OnHasProjectChanged(bool value) => OnPropertyChanged(nameof(CanOperate));

    // ============ 激活与装载 ============

    /// <summary>每次切入数据管理页调用：按项目状态装载或清空。</summary>
    public void Activate()
    {
        var opened = !string.Equals(_shell?.CurrentProjectName, "未打开项目", StringComparison.Ordinal);
        HasProject = opened;
        ProjectName = opened ? _shell!.CurrentProjectName : string.Empty;
        if (opened)
        {
            RestoreNotice = "";
            _ = ReloadBackupsAsync();
        }
        else
        {
            Backups.Clear();
            BackupsEmptyText = "";
            IsIntegrityReportVisible = false;
        }
    }

    /// <summary>装载备份历史（ListAsync：BackupRecord 表 + 磁盘存在性标记，倒序）。</summary>
    private async Task ReloadBackupsAsync()
    {
        IsBusy = true;
        try
        {
            var list = await _backups.ListAsync(CancellationToken.None);
            Backups.Clear();
            foreach (var dto in list)
            {
                Backups.Add(new BackupRowViewModel(dto));
            }
            BackupsEmptyText = Backups.Count == 0
                ? "还没有备份记录：点「立即备份」生成第一份备份包（VACUUM INTO 一致性快照）。"
                : string.Empty;
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("DataManagement", "装载备份历史失败", ex);
            _shell?.ShowToast("备份历史加载失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanOperate));
        }
    }

    // ============ 命令 ============

    /// <summary>未打开项目时引导回工作台（页面初始态，AD-044）。</summary>
    [RelayCommand]
    private void GoWorkbench() => _shell?.OpenWorkbench();

    /// <summary>
    /// 立即备份：BackupNowAsync(Manual) → 结果 Toast（成功含耗时与路径；失败含中文原因）。
    /// 流程（服务端）：VACUUM INTO → attachments 收集 → manifest 逐文件 SHA-256 → 原子落位 → 滚动清理。
    /// </summary>
    [RelayCommand]
    private async Task BackupNowAsync()
    {
        if (!CanOperate)
        {
            _shell?.ShowToast("请先在工作台打开项目，再执行备份。", ToastLevel.Warning);
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _backups.BackupNowAsync(BackupType.Manual, CancellationToken.None);
            if (result.Success)
            {
                _shell?.ShowToast($"备份成功：{result.Message}", ToastLevel.Info);
                _log.Info("DataManagement", $"手动备份成功：{result.FilePath}");
            }
            else
            {
                // 备份失败：横幅级提醒走 Warning Toast（磁盘空间不足等文案由服务端给出）
                _shell?.ShowToast(result.Message, ToastLevel.Error);
                _log.Error("DataManagement", $"手动备份失败：{result.Message}");
            }
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("DataManagement", "立即备份失败", ex);
            _shell?.ShowToast("备份失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanOperate));
            await ReloadBackupsAsync();
        }
    }

    /// <summary>
    /// 恢复向导（行内"恢复…"按钮）：① 选中备份文件缺失 → 拒绝；② 模态确认展示备份时间与当前数据时间；
    /// ③ RestoreAsync(backupPath, null) 覆盖恢复到当前项目目录；④ 成功后关闭项目连接并提示
    /// "项目已关闭，请从工作台重新打开"（任务口径）。
    /// </summary>
    [RelayCommand]
    private async Task RestoreAsync(object? parameter)
    {
        if (!CanOperate)
        {
            _shell?.ShowToast("请先在工作台打开项目，再执行恢复。", ToastLevel.Warning);
            return;
        }
        if (parameter is not BackupRowViewModel row)
        {
            return;
        }
        if (!row.FileExists)
        {
            _shell?.ShowToast("该备份包文件已缺失，无法恢复；请选择其他备份。", ToastLevel.Warning);
            return;
        }

        // ② 模态确认（严重级，UX/03 §16）：展示备份时间与当前数据时间（当前库文件最后写入时间，近似口径见下注释）
        var currentDataTime = DescribeCurrentDataTime();
        var confirmed = _dialogs.Confirm(
            "恢复备份",
            $"将把项目数据恢复到以下备份状态：\n\n" +
            $"备份时间：{row.TimeText}\n" +
            $"备份类型：{row.TypeText}\n" +
            $"当前数据时间：{currentDataTime}\n\n" +
            $"当前数据将被备份包覆盖，恢复前会自动生成一份「恢复前」保险备份。\n确定继续吗？",
            "恢复",
            danger: true);
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            // ③ 覆盖恢复到当前项目目录（targetDir=null；服务端解压验证 manifest + 逐文件 SHA-256 + integrity_check）
            var backupFullPath = ResolveBackupFullPath(row);
            await _backups.RestoreAsync(backupFullPath, null, CancellationToken.None);
            // ④ 恢复成功：关闭项目连接（恢复流程已释放句柄，此处兜底复位）并复位壳层项目上下文
            await _projects.CloseAsync(CancellationToken.None);
            _shell?.ResetProjectContext();
            HasProject = false;
            RestoreNotice = "项目已关闭，请从工作台重新打开。";
            _shell?.ShowToast("恢复成功。项目已关闭，请从工作台重新打开。", ToastLevel.Info);
            _log.Info("DataManagement", $"恢复完成：{backupFullPath}");
            Backups.Clear(); // 项目已关闭，列表随之清空（重新打开项目后再查看）
            BackupsEmptyText = "";
        }
        catch (MojingException ex)
        {
            // RestoreFailed：当前项目不受影响（服务端两阶段还原保证），列明原因引导处置
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("DataManagement", "恢复备份失败", ex);
            _shell?.ShowToast("恢复失败，请查看日志后重试；当前项目未受影响。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanOperate));
        }
    }

    /// <summary>
    /// 完整性检查（full）：quick_check + integrity_check + foreign_key_check → 结果报告展示。
    /// </summary>
    [RelayCommand]
    private async Task RunIntegrityCheckAsync()
    {
        if (!CanOperate)
        {
            _shell?.ShowToast("请先在工作台打开项目，再执行完整性检查。", ToastLevel.Warning);
            return;
        }
        IsBusy = true;
        try
        {
            var report = await _backups.RunIntegrityCheckAsync(full: true, CancellationToken.None);
            IntegrityIssues.Clear();
            foreach (var issue in report.Issues)
            {
                IntegrityIssues.Add(issue);
            }
            IntegritySummaryText = report.Ok
                ? $"全部通过（quick_check / integrity_check / foreign_key_check）。检查时间 {report.CheckedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}。"
                : $"发现 {report.Issues.Count} 项问题。检查时间 {report.CheckedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}。建议先「立即备份」，再联系排查。";
            IsIntegrityReportVisible = true;
            _log.Info("DataManagement", $"完整性检查完成：Ok={report.Ok}，问题 {report.Issues.Count} 项");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("DataManagement", "完整性检查失败", ex);
            _shell?.ShowToast("完整性检查失败，请查看日志后重试。", ToastLevel.Error);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanOperate));
        }
    }

    /// <summary>备份相对路径 → 绝对路径（AD-064 相对化登记：相对当前项目目录；兜底按绝对路径原样使用）。</summary>
    private string ResolveBackupFullPath(BackupRowViewModel row)
    {
        if (Path.IsPathRooted(row.Dto.FilePath))
        {
            return row.Dto.FilePath; // 兼容历史绝对路径登记
        }
        // 项目目录口径与 ProjectService 一致：<数据根>/projects/<项目名>/
        return Path.Combine(_paths.ProjectsRoot, ProjectName, row.Dto.FilePath);
    }

    /// <summary>
    /// "当前数据时间"描述：取当前项目库文件的最后写入时间（近似口径——当前数据新鲜度以正文/记录最近落盘为准，
    /// 库文件 mtime 含 WAL 检查点影响；仅用于恢复确认对照展示）。
    /// </summary>
    private string DescribeCurrentDataTime()
    {
        try
        {
            // 项目库路径口径与 ProjectService 一致：projects/<项目名>/<项目名>.chajian
            var dbPath = Path.Combine(_paths.ProjectsRoot, ProjectName, ProjectName + AppPaths.DbExtension);
            var mtime = File.GetLastWriteTime(dbPath);
            return mtime == default || !File.Exists(dbPath) ? "—（未定位到库文件）" : mtime.ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch
        {
            return "—（未定位到库文件）"; // 展示性信息，读取失败不阻断确认流程
        }
    }
}
