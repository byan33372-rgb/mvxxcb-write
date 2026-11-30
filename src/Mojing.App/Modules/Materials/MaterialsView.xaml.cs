using System.Windows.Controls;

namespace Mojing.App.Modules.Materials;

/// <summary>
/// 素材中心视图 code-behind（纯视图编排）：Loaded / Unloaded 时挂接与退订导入队列事件。
/// QueueChanged 事件源是单例服务，页面关闭必须退订防泄漏（A08 观察点，任务纪律）；
/// 事件挂接本身无业务逻辑，属视图生命周期编排，收敛在 code-behind。
/// </summary>
public partial class MaterialsView : UserControl
{
    /// <summary>构造：初始化组件并挂 Loaded/Unloaded 生命周期钩子。</summary>
    public MaterialsView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as MaterialsViewModel)?.AttachQueueEvents();   // 切回本页恢复队列监听
        Unloaded += (_, _) => (DataContext as MaterialsViewModel)?.DetachQueueEvents(); // 离开本页退订（防泄漏）
    }
}
