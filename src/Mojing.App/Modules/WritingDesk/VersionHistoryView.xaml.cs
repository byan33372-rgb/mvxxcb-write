using System.Windows.Controls;

namespace Mojing.App.Modules.WritingDesk;

/// <summary>
/// 版本历史视图 code-behind（所属 Mojing.App/Modules/WritingDesk）。
/// 仅承载组件初始化；列表/对比/恢复业务全部在 VersionHistoryViewModel（MVVM 纪律）。
/// </summary>
public partial class VersionHistoryView : UserControl
{
    /// <summary>构造：组件初始化。</summary>
    public VersionHistoryView()
    {
        InitializeComponent();
    }
}
