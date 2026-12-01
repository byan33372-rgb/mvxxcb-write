using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Mojing.App.ViewModels;

namespace Mojing.App.Modules.Workbench;

/// <summary>
/// 删除项目危险确认弹窗视图（所属 Mojing.App/Modules/Workbench）。
/// code-behind 仅做视图编排：拦截 Esc（危险确认必须显式点击，UX/06 §2.5）、
/// 订阅 VM.Success 关窗、取消按钮关窗；删除业务在 VM。
/// </summary>
public partial class DeleteProjectDialog : Window
{
    public DeleteProjectDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>危险确认弹窗不响应 Esc 关闭（UX/06 §2.5：必须显式点击）。</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true; // 吞掉 Esc，用户只能"取消"或"永久删除"
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>DataContext 变化时换接 VM 属性订阅（避免旧 VM 泄漏监听）。</summary>
    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is DeleteProjectDialogViewModel old)
        {
            old.PropertyChanged -= OnVmPropertyChanged;
        }
        if (e.NewValue is DeleteProjectDialogViewModel vm)
        {
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    /// <summary>删除成功（Success=true）→ 关闭对话框，把结果交回 DialogService。</summary>
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeleteProjectDialogViewModel.Success)
            && ((DeleteProjectDialogViewModel)DataContext).Success)
        {
            Close();
        }
    }

    /// <summary>取消按钮：关闭即视为放弃删除。</summary>
    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
