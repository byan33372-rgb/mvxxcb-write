using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;

namespace Mojing.App.ViewModels;

/// <summary>
/// 新建项目对话框 VM：名称输入 → CreateAsync；MojingException 的 UserMessage 原样展示在对话框内。
/// 业务在 VM；窗口开合由视图 code-behind 订阅 Success 属性完成（纯视图编排）。
/// </summary>
public partial class NewProjectDialogViewModel : ObservableObject
{
    private readonly IProjectService _projects; // 项目生命周期服务（Mojing.Data）
    private readonly ILogWriter _log;           // 应用日志

    /// <param name="projects">项目生命周期服务。</param>
    /// <param name="log">应用日志器。</param>
    public NewProjectDialogViewModel(IProjectService projects, ILogWriter log)
    {
        _projects = projects;
        _log = log;
    }

    /// <summary>用户输入的项目名（数据层会再做清洗：非法字符剔除/保留名避让/超长截断）。</summary>
    [ObservableProperty]
    private string _projectName = "";

    /// <summary>对话框内错误提示（MojingException.UserMessage 直出）。</summary>
    [ObservableProperty]
    private string _errorMessage = "";

    /// <summary>创建进行中标记（防重复提交，按钮随 CanCreate 禁用）。</summary>
    [ObservableProperty]
    private bool _isCreating;

    private bool _success;

    /// <summary>
    /// 创建成功标记：对话框窗口 code-behind 订阅本属性的 PropertyChanged 后关闭窗口（视图编排）。
    /// 必须发变更通知——原为普通自动属性，Success=true 时弹窗永不自关、ShowDialog 永不返回，
    /// 工作台 IsBusy 卡死、最近列表不刷新（GUI 验收缺陷修复，2026-11-14）。
    /// </summary>
    public bool Success
    {
        get => _success;
        private set
        {
            if (_success != value)
            {
                _success = value;
                OnPropertyChanged(); // CallerMemberName 通知 Success 变化 → NewProjectDialog 关窗
            }
        }
    }

    /// <summary>创建成功的项目信息（供工作台继续 OpenAsync；ShowDialog 返回后读取，无需通知）。</summary>
    public ProjectInfoDto? CreatedProject { get; private set; }

    /// <summary>创建按钮可用条件：非进行中且名称非空（空名由数据层兜底校验，前端先行拦截）。</summary>
    private bool CanCreate => !IsCreating && !string.IsNullOrWhiteSpace(ProjectName);

    /// <summary>创建项目（CreateAsync）：tmp 暂建 → 迁移 → 校验 → 落位 projects/（Mojing.Data 全流程）。</summary>
    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        if (IsCreating)
        {
            return;
        }
        IsCreating = true;
        ErrorMessage = "";
        try
        {
            // 建库 + 种子数据 + 登记最近列表（Mojing.Data）；名称 Trim 后交给数据层清洗
            CreatedProject = await _projects.CreateAsync(ProjectName.Trim(), CancellationToken.None);
            Success = true;
            _log.Info("Workbench", $"新建项目成功：{CreatedProject.Name}");
        }
        catch (MojingException ex)
        {
            ErrorMessage = ex.UserMessage; // 名称非法/重名等直接展示中文话术（UserMessage 契约）
        }
        catch (Exception ex)
        {
            ErrorMessage = "创建项目失败，请重试。详情已写入日志。";
            _log.Error("Workbench", $"新建项目异常：{ProjectName}", ex);
        }
        finally
        {
            IsCreating = false;
        }
    }

    /// <summary>名称变化 → 刷新创建按钮可用态。</summary>
    partial void OnProjectNameChanged(string value) => CreateCommand.NotifyCanExecuteChanged();

    /// <summary>进行中变化 → 刷新创建按钮可用态。</summary>
    partial void OnIsCreatingChanged(bool value) => CreateCommand.NotifyCanExecuteChanged();
}

/// <summary>
/// 删除项目确认对话框 VM：输入项目名精确匹配才可确认（危险操作矩阵，Architecture/06 §5）。
/// 危险确认弹窗不响应 Esc、主按钮为 error 底白字（UX/06 §2.5），由视图层落实。
/// </summary>
public partial class DeleteProjectDialogViewModel : ObservableObject
{
    private readonly IProjectService _projects; // 项目生命周期服务（Mojing.Data）
    private readonly ILogWriter _log;           // 应用日志

    /// <param name="projects">项目生命周期服务。</param>
    /// <param name="log">应用日志器。</param>
    /// <param name="projectName">待删除项目名（确认输入比对基准）。</param>
    /// <param name="dbPath">待删除项目库路径。</param>
    public DeleteProjectDialogViewModel(IProjectService projects, ILogWriter log, string projectName, string dbPath)
    {
        _projects = projects;
        _log = log;
        ProjectName = projectName;
        DbPath = dbPath;
    }

    /// <summary>待删除项目名。</summary>
    public string ProjectName { get; }

    /// <summary>待删除项目库路径。</summary>
    public string DbPath { get; }

    /// <summary>用户输入的确认文本（须与项目名完全一致）。</summary>
    [ObservableProperty]
    private string _confirmName = "";

    /// <summary>对话框内错误提示（文件被占用等 UserMessage 直出）。</summary>
    [ObservableProperty]
    private string _errorMessage = "";

    /// <summary>删除进行中标记（防重复提交）。</summary>
    [ObservableProperty]
    private bool _isDeleting;

    private bool _success;

    /// <summary>
    /// 删除成功标记：对话框窗口 code-behind 订阅本属性的 PropertyChanged 后关闭窗口（视图编排）。
    /// 必须发变更通知——原为普通自动属性，删除成功后弹窗永不自关（与新建项目对话框同一缺陷，一并修复）。
    /// </summary>
    public bool Success
    {
        get => _success;
        private set
        {
            if (_success != value)
            {
                _success = value;
                OnPropertyChanged(); // CallerMemberName 通知 Success 变化 → DeleteProjectDialog 关窗
            }
        }
    }

    /// <summary>确认按钮可用条件：非进行中且输入与项目名完全一致（Ordinal，防误删）。</summary>
    private bool CanConfirm => !IsDeleting && string.Equals(ConfirmName, ProjectName, StringComparison.Ordinal);

    /// <summary>执行删除（DeleteAsync）：删库 + attachments + backups（Mojing.Data，路径校验防穿越）。</summary>
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (IsDeleting)
        {
            return;
        }
        IsDeleting = true;
        ErrorMessage = "";
        try
        {
            await _projects.DeleteAsync(DbPath, CancellationToken.None);
            Success = true;
            _log.Info("Workbench", $"删除项目确认完成：{ProjectName}");
        }
        catch (MojingException ex)
        {
            ErrorMessage = ex.UserMessage; // 路径越界/文件被占用等直接展示（UserMessage 契约）
        }
        catch (Exception ex)
        {
            ErrorMessage = "删除项目失败，请重试。详情已写入日志。";
            _log.Error("Workbench", $"删除项目异常：{ProjectName}", ex);
        }
        finally
        {
            IsDeleting = false;
        }
    }

    /// <summary>确认输入变化 → 刷新确认按钮可用态。</summary>
    partial void OnConfirmNameChanged(string value) => ConfirmCommand.NotifyCanExecuteChanged();

    /// <summary>进行中变化 → 刷新确认按钮可用态。</summary>
    partial void OnIsDeletingChanged(bool value) => ConfirmCommand.NotifyCanExecuteChanged();
}
