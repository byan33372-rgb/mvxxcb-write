using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 关系图视图（所属 Mojing.App/Modules/Worldview）：承载纯视图态交互——画布拖拽平移、滚轮缩放（以光标为中心，
/// 0.25x~4x，Modules/05 §4.1）、复位视图；节点点击选卡经 MouseBinding 命令完成（VM 侧）。
/// 布局坐标为 VM 视图态，本类只改变换矩阵，绝不回写任何数据。
/// </summary>
public partial class RelationshipGraphView : UserControl
{
    /// <summary>缩放范围（Modules/05 §4.1：0.25x~4x）。</summary>
    private const double MinScale = 0.25;

    private const double MaxScale = 4.0;

    private const double ZoomStep = 1.15; // 滚轮每档缩放步进

    /// <summary>平移拖拽中的光标起点（null=未拖拽）。</summary>
    private Point? _dragOrigin;

    /// <summary>构造：组件初始化 + 复位视图钩子（VM 事件 → 本视图变换矩阵）。</summary>
    public RelationshipGraphView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is RelationshipGraphViewModel vm)
            {
                vm.ResetViewRequested += OnResetViewRequested; // 工具条"复位视图"经 VM 事件回填视图行为
            }
        };
    }

    /// <summary>复位视图事件：变换矩阵归位（缩放 1x、平移 0）。</summary>
    private void OnResetViewRequested(object? sender, EventArgs e) => ResetTransforms();

    /// <summary>复位按钮（Click 直连视图行为，与 VM 事件共用归位逻辑）。</summary>
    private void OnResetViewClick(object sender, RoutedEventArgs e) => ResetTransforms();

    /// <summary>清除节点选择（词条卡按钮）。</summary>
    private void OnClearSelectionClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is RelationshipGraphViewModel vm)
        {
            vm.SelectNodeCommand.Execute(null);
        }
    }

    /// <summary>变换矩阵归位。</summary>
    private void ResetTransforms()
    {
        GraphScale.ScaleX = 1;
        GraphScale.ScaleY = 1;
        GraphTranslate.X = 0;
        GraphTranslate.Y = 0;
    }

    // ============ 平移（MouseDrag） ============

    /// <summary>按下：命中节点则不启动平移（节点点击交由 MouseBinding 命令），空白区开始拖拽。</summary>
    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideNode(source))
        {
            return; // 命中节点：保留点击选卡手势，不进入平移
        }
        _dragOrigin = e.GetPosition(CanvasHost);
        CanvasHost.CaptureMouse();
    }

    /// <summary>拖拽移动：平移矩阵跟随光标位移。</summary>
    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragOrigin is not Point origin)
        {
            return;
        }
        var current = e.GetPosition(CanvasHost);
        GraphTranslate.X += current.X - origin.X;
        GraphTranslate.Y += current.Y - origin.Y;
        _dragOrigin = current; // 增量平移（拖拽平滑跟随）
    }

    /// <summary>松开/移出：结束拖拽。</summary>
    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e) => EndDrag();

    private void OnCanvasMouseLeave(object sender, MouseEventArgs e) => EndDrag();

    /// <summary>结束平移拖拽并释放鼠标捕获。</summary>
    private void EndDrag()
    {
        _dragOrigin = null;
        if (CanvasHost.IsMouseCaptured)
        {
            CanvasHost.ReleaseMouseCapture();
        }
    }

    /// <summary>命中检测：光标是否落在节点卡片内（节点卡 DataContext 为 GraphNodeViewModel）。</summary>
    private static bool IsInsideNode(DependencyObject source)
    {
        while (source is not null)
        {
            if (source is FrameworkElement { DataContext: GraphNodeViewModel })
            {
                return true;
            }
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
            if (source is null)
            {
                return false;
            }
        }
        return false;
    }

    // ============ 缩放（滚轮，以光标为缩放中心） ============

    /// <summary>滚轮缩放：ScaleTransform 以光标为中心（保持光标下画布点不动），Modules/05 §4.1。</summary>
    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? ZoomStep : 1 / ZoomStep;
        var newScale = Math.Clamp(GraphScale.ScaleX * factor, MinScale, MaxScale);
        var p = e.GetPosition(CanvasHost); // 光标相对画布容器的视图坐标
        // 平移归一公式：T' = p - (s'/s)·(p - T)（保持光标点不动，变换组=Scale 后 Translate）
        GraphTranslate.X = p.X - newScale / GraphScale.ScaleX * (p.X - GraphTranslate.X);
        GraphTranslate.Y = p.Y - newScale / GraphScale.ScaleY * (p.Y - GraphTranslate.Y);
        GraphScale.ScaleX = newScale;
        GraphScale.ScaleY = newScale;
        e.Handled = true;
    }
}
