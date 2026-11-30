using System.Windows.Controls;

namespace Mojing.App.Views;

/// <summary>
/// "模块建设中"占位页视图（所属 Mojing.App/Views）。
/// DataContext 为 PlaceholderViewModel；code-behind 仅 InitializeComponent，无逻辑。
/// </summary>
public partial class ModulePlaceholderView : UserControl
{
    public ModulePlaceholderView()
    {
        InitializeComponent();
    }
}
