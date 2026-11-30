using System.Windows;
using System.Windows.Controls;
using Mojing.App.Services;
using Mojing.App.ViewModels;

namespace Mojing.App.Modules.Timeline;

/// <summary>
/// 时间线视图 code-behind（纯视图编排）：Loaded/Unloaded 生命周期钩子、三视图/分组切换 RadioButton 状态转发。
/// 业务逻辑全部在 TimelineViewModel（MVVM 边界）；此文件只做事件 → VM 的机械转发。
/// </summary>
public partial class TimelineView : UserControl
{
    /// <summary>构造：初始化组件并挂 Loaded/Unloaded 生命周期钩子（消息订阅随页面开关配对）。</summary>
    public TimelineView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as TimelineViewModel)?.Activate();   // 切回本页恢复订阅并刷新
        Unloaded += (_, _) => (DataContext as TimelineViewModel)?.Deactivate(); // 离开本页退订（防泄漏纪律）
    }

    /// <summary>视图切换 RadioButton 选中 → 转发 VM 的 SelectedViewIndex（0 线性/1 列表/2 分组）。</summary>
    private void ViewRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radio && radio.Tag is string tagText
            && DataContext is TimelineViewModel vm && int.TryParse(tagText, out var index))
        {
            vm.SelectedViewIndex = index;
        }
    }

    /// <summary>分组模式 RadioButton 选中 → 转发 VM 的 GroupModeIndex（0 按故事线/1 按人物）。</summary>
    private void GroupModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radio && radio.Tag is string tagText
            && DataContext is TimelineViewModel vm && int.TryParse(tagText, out var index))
        {
            vm.GroupModeIndex = index;
        }
    }
}
