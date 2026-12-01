using System.Windows.Controls;

namespace Mojing.App.Modules.Settings;

/// <summary>
/// 软件设置视图 code-behind（所属 Mojing.App/Modules/Settings）。
/// 仅承载纯视图初始化；设置读写与校验全部在 SettingsViewModel（MVVM 纪律，Development/02）。
/// </summary>
public partial class SettingsView : UserControl
{
    /// <summary>构造：组件初始化（业务编排全部经 DataContext 绑定完成，无事件挂接需求）。</summary>
    public SettingsView()
    {
        InitializeComponent();
    }
}
