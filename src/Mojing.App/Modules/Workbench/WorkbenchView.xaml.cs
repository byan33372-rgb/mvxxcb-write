using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Mojing.App.Modules.Workbench;

/// <summary>
/// 项目工作台视图（所属 Mojing.App/Modules/Workbench；UI/UX 重构专项：首页卡片化）。
/// DataContext 为 WorkbenchViewModel；三态切换与卡片统计全部经绑定驱动。
/// code-behind 仅两件事：InitializeComponent 与 ⋯ 按钮的菜单展开（纯视图行为，无业务逻辑）。
/// </summary>
public partial class WorkbenchView : UserControl
{
    public WorkbenchView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 卡片右上角 ⋯ 按钮 Click：左键展开其附加的 ContextMenu（ContextMenu 默认右键触发，
    /// 这里显式置 PlacementTarget/Placement 后打开）。业务命令仍在菜单项绑定上（MVVM 边界不变）。
    /// </summary>
    private void CardMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } button)
        {
            // 批次 5（B3 修复）：ContextMenu 不在可视化树内，不继承按钮的 DataContext，
            // 菜单项 {Binding OpenSelfCommand} 之前恒为 null（点“打开项目”无反应）。
            // 打开前把卡片行 VM 显式赋给菜单，命令绑定即恢复。
            menu.DataContext = button.DataContext;
            menu.PlacementTarget = button; // 定位锚点=⋯按钮（菜单出现在其下方）
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            e.Handled = true; // 阻断事件冒泡，避免误触卡片主体的"单击=打开"
        }
    }
}
