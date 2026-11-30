using System.Windows;
using Microsoft.Win32;
using Mojing.App.Modules.Workbench;
using Mojing.App.ViewModels;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.Services;

/// <summary>新建项目对话框结果：Confirmed=true 且 Project 非空表示创建成功。</summary>
public sealed record NewProjectResult(bool Confirmed, ProjectInfoDto? Project);

/// <summary>输入对话框结果：Confirmed=true 时 Value/Note 有效。</summary>
public sealed record PromptResult(bool Confirmed, string Value, string Note);

/// <summary>添加批注对话框结果：Confirmed=true 时 Kind/Note 有效。</summary>
public sealed record AnnotationResult(bool Confirmed, AnnotationKind Kind, string Note);

/// <summary>导出范围三档（与 IExportService 的 volumeId/chapterIds 互斥参数一一对应）。</summary>
public enum ExportScope
{
    /// <summary>全部章节（volumeId/chapterIds 均 null）。</summary>
    All,

    /// <summary>当前卷（仅 volumeId）。</summary>
    CurrentVolume,

    /// <summary>当前章（仅 chapterIds 单元素）。</summary>
    CurrentChapter,
}

/// <summary>导出对话框入参上下文（写作台当前选中态；null 项对应范围档禁选）。</summary>
/// <param name="ProjectTitle">项目名（默认导出文件名来源）。</param>
/// <param name="CurrentVolumeTitle">当前卷名（null = 未选卷，"当前卷"档禁用）。</param>
/// <param name="CurrentChapterTitle">当前章名（null = 未选章，"当前章"档禁用）。</param>
public sealed record ExportDialogContext(string ProjectTitle, string? CurrentVolumeTitle, string? CurrentChapterTitle);

/// <summary>导出对话框结果：Confirmed=true 时 Scope/Encoding/TargetPath 有效。</summary>
public sealed record ExportDialogResult(
    bool Confirmed,
    ExportScope Scope,
    bool Markdown,
    ExportTextEncoding Encoding,
    string TargetPath);

/// <summary>
/// 对话框服务契约：所有 Window / 文件对话框的开合编排收敛于本接口，
/// ViewModel 只依赖接口，不直接触碰视图类型（MVVM 解耦，Architecture/03 §3）。
/// </summary>
public interface IDialogService
{
    /// <summary>弹出"新建项目"表单对话框；用户确认且创建成功时返回 Confirmed=true 与项目信息。</summary>
    NewProjectResult ShowNewProjectDialog();

    /// <summary>弹出"删除项目"确认对话框（需输入项目名）；返回用户是否确认删除。</summary>
    bool ShowDeleteProjectDialog(string projectName, string dbPath);

    /// <summary>文件选择：选择 .chajian 项目库文件；用户取消返回 null。</summary>
    string? PickProjectDbFile();

    /// <summary>
    /// 通用选择对话框（确认弹窗/三选一共用，UX/02 §14 480px 模态）。
    /// 返回点击的按钮序号；Esc/关窗 = -1（取消语义）。
    /// </summary>
    /// <param name="title">弹窗标题。</param>
    /// <param name="message">正文消息（含影响面说明）。</param>
    /// <param name="danger">true 时主按钮使用危险主样式（删除类确认）。</param>
    /// <param name="buttons">按钮文案（首个=主操作，末个=取消语义）。</param>
    int ShowChoice(string title, string message, bool danger, params string[] buttons);

    /// <summary>确认弹窗便捷封装（确定/取消）；danger=true 时确定键为危险主样式。</summary>
    bool Confirm(string title, string message, string confirmText = "确定", bool danger = false);

    /// <summary>通用输入对话框（新建卷/章、重命名、快照命名共用）；withNote=true 时带备注输入行。</summary>
    PromptResult ShowPrompt(string title, string label, string defaultValue = "", bool withNote = false, string noteLabel = "备注");

    /// <summary>添加批注对话框（选类型 + 输入内容，UX/04 §1 行内批注框）。</summary>
    AnnotationResult ShowAnnotationDialog(AnnotationKind defaultKind, string selectedText);

    /// <summary>
    /// 导出稿件对话框（UX/02 §14 表单弹窗 640px）：范围三档（全部/当前卷/当前章）+ 格式（TXT/Markdown）
    /// + TXT 编码（UTF-8/GB18030）+ 保存路径（SaveFileDialog）；取消返回 Confirmed=false。
    /// </summary>
    ExportDialogResult ShowExportDialog(ExportDialogContext context);
}

/// <summary>
/// 对话框服务实现（所属 Mojing.App/Services）：负责创建对话框窗口、设置属主、模态展示并回读结果。
/// 对话框内的业务校验在各自的 VM；本类不做业务判断，只做视图编排。
/// </summary>
public sealed class DialogService : IDialogService
{
    private readonly IProjectService _projects; // 传入对话框 VM 的项目服务
    private readonly ILogWriter _log;           // 传入对话框 VM 的日志器

    /// <param name="projects">项目生命周期服务。</param>
    /// <param name="log">应用日志器。</param>
    public DialogService(IProjectService projects, ILogWriter log)
    {
        _projects = projects;
        _log = log;
    }

    /// <inheritdoc />
    public NewProjectResult ShowNewProjectDialog()
    {
        var vm = new NewProjectDialogViewModel(_projects, _log);
        var window = new NewProjectDialog
        {
            DataContext = vm,
            Owner = Application.Current.MainWindow, // 模态属主：锁定在主窗口前
        };
        // 成功即关窗的联动在窗口 code-behind 订阅 VM 属性（纯视图编排，不含业务逻辑）；
        // 关窗依赖 VM.Success 发 PropertyChanged（DialogViewModels.cs，缺陷修复后已生效）
        window.ShowDialog();
        return new NewProjectResult(vm.Success, vm.CreatedProject);
    }

    /// <inheritdoc />
    public bool ShowDeleteProjectDialog(string projectName, string dbPath)
    {
        var vm = new DeleteProjectDialogViewModel(_projects, _log, projectName, dbPath);
        var window = new DeleteProjectDialog
        {
            DataContext = vm,
            Owner = Application.Current.MainWindow,
        };
        window.ShowDialog();
        return vm.Success;
    }

    /// <inheritdoc />
    public string? PickProjectDbFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开项目库",
            Filter = "茶间项目库 (*.chajian;*.chajian)|*.chajian;*.chajian|所有文件 (*.*)|*.*",
            CheckFileExists = true, // 选择即校验存在，避免把不存在路径交给 OpenAsync
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <inheritdoc />
    public int ShowChoice(string title, string message, bool danger, params string[] buttons)
    {
        var window = new ChoiceDialog(title, message, danger, buttons)
        {
            Owner = Application.Current.MainWindow, // 模态属主：锁定在主窗口前
        };
        window.ShowDialog();
        return window.SelectedIndex; // Esc/关窗时为 -1（取消语义）
    }

    /// <inheritdoc />
    public bool Confirm(string title, string message, string confirmText = "确定", bool danger = false)
        => ShowChoice(title, message, danger, confirmText, "取消") == 0;

    /// <inheritdoc />
    public PromptResult ShowPrompt(string title, string label, string defaultValue = "", bool withNote = false, string noteLabel = "备注")
    {
        var window = new PromptDialog(title, label, defaultValue, withNote, noteLabel)
        {
            Owner = Application.Current.MainWindow,
        };
        window.ShowDialog();
        return new PromptResult(window.Confirmed, window.Value, window.Note);
    }

    /// <inheritdoc />
    public AnnotationResult ShowAnnotationDialog(AnnotationKind defaultKind, string selectedText)
    {
        var window = new AnnotationDialog(defaultKind, selectedText)
        {
            Owner = Application.Current.MainWindow,
        };
        window.ShowDialog();
        return new AnnotationResult(window.Confirmed, window.Kind, window.Note);
    }

    /// <inheritdoc />
    public ExportDialogResult ShowExportDialog(ExportDialogContext context)
    {
        var window = new ExportDialog(context)
        {
            Owner = Application.Current.MainWindow, // 模态属主：锁定在主窗口前
        };
        window.ShowDialog();
        return window.Result;
    }
}
