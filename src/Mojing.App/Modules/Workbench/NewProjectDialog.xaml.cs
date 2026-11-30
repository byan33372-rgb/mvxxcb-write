using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Mojing.App.ViewModels;

namespace Mojing.App.Modules.Workbench;

/// <summary>
/// 新建项目表单弹窗视图（所属 Mojing.App/Modules/Workbench）。
/// code-behind 仅做视图编排：订阅 VM.Success 关闭窗口、取消按钮关窗；创建业务在 VM。
/// </summary>
public partial class NewProjectDialog : Window
{
    public NewProjectDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged; // DataContext 由 DialogService 注入后再挂接
    }

    /// <summary>DataContext 变化时换接 VM 属性订阅（避免旧 VM 泄漏监听）。</summary>
    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is NewProjectDialogViewModel old)
        {
            old.PropertyChanged -= OnVmPropertyChanged;
        }
        if (e.NewValue is NewProjectDialogViewModel vm)
        {
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    /// <summary>创建成功（Success=true）→ 关闭对话框，把结果交回 DialogService。</summary>
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NewProjectDialogViewModel.Success)
            && ((NewProjectDialogViewModel)DataContext).Success)
        {
            Close();
        }
    }

    /// <summary>取消按钮：直接关闭（创建逻辑不会触发）。</summary>
    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
