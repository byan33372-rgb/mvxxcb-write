using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mojing.Core.Enums;

namespace Mojing.App.Modules.PlotBoard;

/// <summary>
/// 剧情板视图 code-behind（纯视图编排）：Loaded/Unloaded 生命周期、卡片拖拽（DoDragDrop）、列 Drop 落库转发、
/// 右键"移到…"目标卡记录。业务全部在 PlotBoardViewModel（MVVM 边界）；此文件只做拖放事件 → VM 的机械转发。
/// </summary>
public partial class PlotBoardView : UserControl
{
    /// <summary>拖放数据格式名（DataObject 键；只传卡片 id，不携带卡片内容）。</summary>
    private const string CardDragFormat = "MojingPlotCardId";

    /// <summary>构造：初始化组件并挂 Loaded/Unloaded 生命周期钩子（消息订阅随页面开关配对）。</summary>
    public PlotBoardView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as PlotBoardViewModel)?.Activate();   // 切回本页恢复订阅并刷新
        Unloaded += (_, _) => (DataContext as PlotBoardViewModel)?.Deactivate(); // 离开本页退订（防泄漏纪律）
    }

    /// <summary>卡片按下左键并移动 → 启动拖拽（携带卡片 id；虚影由系统默认光标表达）。</summary>
    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || sender is not FrameworkElement fe
            || fe.DataContext is not PlotCardItemVm card
            || DataContext is not PlotBoardViewModel vm)
        {
            return;
        }
        // 拖拽数据：只传 id（消息登记表纪律：不携带内容），目标列按 id 调 MoveCardAsync 单事务落库
        var data = new DataObject(CardDragFormat, card.Id);
        _ = DragDrop.DoDragDrop(fe, data, DragDropEffects.Move);
    }

    /// <summary>卡片右键按下 → 记录"移到…"菜单的目标卡（等价操作的状态载体）。</summary>
    private void Card_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is PlotCardItemVm card && DataContext is PlotBoardViewModel vm)
        {
            vm.ContextCard = card; // 菜单项命令（MoveSelectedToCommand）使用该卡执行流转
        }
    }

    /// <summary>列 Drop：解析拖拽卡片 id → 调 VM 流转（MoveCardAsync 单事务；失败 VM 内 Toast 回弹）。</summary>
    private void Column_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(CardDragFormat)
            && sender is FrameworkElement fe
            && fe.DataContext is PlotColumnVm column
            && DataContext is PlotBoardViewModel vm
            && e.Data.GetData(CardDragFormat) is long cardId)
        {
            _ = vm.MoveCardToStatusAsync(cardId, column.Status);
        }
        e.Handled = true;
    }

    /// <summary>列 DragOver：允许 Move 效果（视觉反馈由系统光标承担）。</summary>
    private void Column_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(CardDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }
}
