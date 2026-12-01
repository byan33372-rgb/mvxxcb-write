using System.Windows;
using System.Windows.Controls;

namespace Mojing.App.Modules.Statistics;

/// <summary>
/// 统计与进度视图 code-behind（纯视图编排）：Loaded/Unloaded 生命周期钩子（消息订阅随页面开关配对）。
/// 业务逻辑全部在 StatisticsViewModel（MVVM 边界）。
/// </summary>
public partial class StatisticsView : UserControl
{
    /// <summary>构造：初始化组件并挂 Loaded/Unloaded 生命周期钩子。</summary>
    public StatisticsView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as StatisticsViewModel)?.Activate();   // 切回本页恢复订阅并刷新
        Unloaded += (_, _) => (DataContext as StatisticsViewModel)?.Deactivate(); // 离开本页退订（防泄漏纪律）
    }
}
