using System.Windows.Controls;

namespace Mojing.App.Modules.Settings;

/// <summary>
/// 项目数据管理视图 code-behind（所属 Mojing.App/Modules/Settings）。
/// 仅承载纯视图初始化；备份/恢复/检查编排全部在 DataManagementViewModel（MVVM 纪律，Development/02）。
/// </summary>
public partial class DataManagementView : UserControl
{
    /// <summary>构造：组件初始化（业务编排全部经 DataContext 绑定完成，无事件挂接需求）。</summary>
    public DataManagementView()
    {
        InitializeComponent();
    }
}
