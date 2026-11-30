using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 设定库页视图（所属 Mojing.App/Modules/Worldview）：只承载手势编排（双击/回车进详情、页面卸载退订），
/// 业务逻辑全部经 DataContext 绑定完成（MVVM 边界）。
/// </summary>
public partial class WorldviewView : UserControl
{
    /// <summary>构造：组件初始化 + 页面卸载钩子（变更广播退订纪律：EntriesChanged 订阅页面关闭必须退订）。</summary>
    public WorldviewView()
    {
        InitializeComponent();
        Unloaded += (_, _) => (DataContext as WorldviewViewModel)?.Deactivate();
    }

    /// <summary>词条列表双击 → 打开详情（视图编排：手势转命令，选中行作为参数）。</summary>
    private void OnEntriesListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is WorldviewViewModel vm && EntriesList.SelectedItem is EntryRowViewModel row)
        {
            vm.OpenEntryCommand.Execute(row);
        }
    }

    /// <summary>词条列表回车 → 打开详情（同双击入口）。</summary>
    private void OnEntriesListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorldviewViewModel vm && EntriesList.SelectedItem is EntryRowViewModel row)
        {
            vm.OpenEntryCommand.Execute(row);
            e.Handled = true;
        }
    }

    /// <summary>新建词条名称框回车 → 触发创建命令（输入手势编排）。</summary>
    private void OnNewEntryNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is WorldviewViewModel vm)
        {
            vm.CreateEntryCommand.Execute(null);
            e.Handled = true;
        }
    }
}
