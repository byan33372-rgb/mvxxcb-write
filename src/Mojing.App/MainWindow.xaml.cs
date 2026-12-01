using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using Mojing.App.ViewModels;

namespace Mojing.App;

/// <summary>
/// 主窗口壳（所属 Mojing.App，A03 壳归属，Architecture/03 §2 文件级所有权）。
/// 布局：顶栏 + 左一级导航（可折叠图标条）+ 中央工作区（面包屑/页面主体）+ 右辅助面板 + 状态栏（UX/01 §1 + AD-071 v2）。
/// code-behind 职责（v2 视觉基座）：
///   1) 窗口响应策略（AD-071 任务四）：SizeChanged → VM.ApplyResponsiveLayout（宽 ≥1280 三栏全显；
///      <1280 右面板自动折叠；<1100 左导航折叠为图标条；用户期望态由 VM 写回 Preference ui.* 键）；
///   2) 页面切换淡入：VM.CurrentPage 变化 → PageHost 160ms Opacity 动画（AnimDurationMedium 令牌驱动；
///      仅动透明度，动画期间命中测试照常，不阻塞输入）。
/// 边界：不含任何业务逻辑；导航/布局记忆/状态栏全部由 MainWindowViewModel 驱动。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>页面淡入兜底时长（AnimDurationMedium 令牌不可用时取 160ms）。</summary>
    private static readonly TimeSpan FadeFallback = TimeSpan.FromMilliseconds(160);

    /// <param name="viewModel">壳层 VM（DI 构造注入；导航/面包屑/状态栏/Toast/响应断点均由其驱动）。</param>
    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        _viewModel = viewModel;

        // 响应断点：初始 Loaded 与后续 SizeChanged 都按实际宽度收敛一次（VM 内部做幂等去抖）
        Loaded += (_, _) => viewModel.ApplyResponsiveLayout(ActualWidth);
        SizeChanged += OnWindowSizeChanged;

        // 页面切换淡入：观察 VM.CurrentPage（内容装配完成即启动 160ms 透明度动画）
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        // 换肤会重建主窗口（ThemeManager.ApplyWithWindowRefresh）：旧窗口关闭时解除事件挂接，
        // 避免 VM（DI 单例）长期持有已关闭窗口引用造成泄漏
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            SizeChanged -= OnWindowSizeChanged;
        };
    }

    private readonly MainWindowViewModel? _viewModel;

    /// <summary>窗口尺寸变化 → 应用断点规则（≥1280 三栏 / <1280 折右面板 / <1100 折导航）。</summary>
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        => _viewModel?.ApplyResponsiveLayout(e.NewSize.Width);

    /// <summary>CurrentPage 变化 → 对 PageHost 做 160ms 淡入（只动 Opacity，不阻塞输入/命中）。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(MainWindowViewModel.CurrentPage))
        {
            return;
        }
        var host = PageHost;
        if (host is null)
        {
            return;
        }
        // 动画时长取设计令牌 AnimDurationMedium（160ms）；令牌不可用时兜底 160ms
        var duration = FadeFallback;
        if (Application.Current?.TryFindResource("AnimDurationMedium") is Duration tokenDuration && tokenDuration.HasTimeSpan)
        {
            duration = tokenDuration.TimeSpan;
        }
        host.Opacity = 0;
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(0d, 1d, duration));
    }
}
