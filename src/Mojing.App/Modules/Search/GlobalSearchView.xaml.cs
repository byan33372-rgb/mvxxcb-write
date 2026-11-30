using System.Windows;
using System.Windows.Controls;

namespace Mojing.App.Modules.Search;

/// <summary>
/// 全局搜索视图 code-behind（所属 Mojing.App/Modules/Search）。
/// 边界：仅持焦点行为——进入页面时聚焦搜索框（Ctrl+Shift+F 打开即输入，Modules/11 §8 选择态）；
/// 业务逻辑一律在 GlobalSearchViewModel。
/// </summary>
public partial class GlobalSearchView : UserControl
{
    /// <summary>构造：装配组件并挂接"可见即聚焦搜索框"。</summary>
    public GlobalSearchView()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    /// <summary>页面可见时把焦点交给搜索框（跳转返回恢复页面同样生效，Modules/11 §4 返回路径精神）。</summary>
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => SearchInput.Focus());
        }
    }
}
