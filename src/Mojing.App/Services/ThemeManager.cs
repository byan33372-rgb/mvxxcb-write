using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Mojing.App.ViewModels;

namespace Mojing.App.Services;

/// <summary>
/// 主题管理器（所属 Mojing.App/Services，UX/02 §5 深色映射的运行时开关）。
/// 机制：WPF 画刷装载进 Source 资源字典后会被冻结（无法就地改色），样式/模板又经 StaticResource
/// 固化了画刷实例引用——因此深色/浅色采用"完整并行令牌字典 + 整字典替换 + 主窗口重建"：
/// 换字典后重建主窗口（页面视图随隐式模板重新装配），全部界面即按新令牌呈现；
/// 各页 ViewModel 均为 DI 单例，重建窗口不丢业务状态（Toast/导航/当前章等保持）。
/// 深色值唯一真相源 = Themes/DesignTokens.Dark.xaml（完整并行字典，仅 Color 取 §5 深色映射）。
/// </summary>
public static class ThemeManager
{
    /// <summary>浅色主题键（数据根 settings.json 全局键 ui.theme 取值，AppPaths.GetGlobalSetting 读取；默认主题）。</summary>
    public const string Light = "light";

    /// <summary>深色主题键（数据根 settings.json 全局键 ui.theme 取值；不再随项目库 Preference 存储）。</summary>
    public const string Dark = "dark";

    private static ResourceDictionary? _darkDictionary;  // 深色令牌字典缓存（挂载/摘除同一实例，避免重复加载）

    private static readonly object _lock = new(); // Apply 可能在启动与设置页并发调用，换字典互斥

    /// <summary>当前主题键（light/dark；仅反映最近一次 Apply 的结果，启动默认浅色）。</summary>
    public static string CurrentTheme { get; private set; } = Light;

    /// <summary>当前是否深色主题（设置页回填与诊断用）。</summary>
    public static bool IsDark => string.Equals(CurrentTheme, Dark, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 应用主题到应用资源（换合并字典）。启动阶段（主窗口创建前）直接调用即可；
    /// 运行期热切换请用 <see cref="ApplyWithWindowRefresh"/>（重建主窗口使已装配视图按新令牌重绘）。
    /// </summary>
    /// <param name="theme">主题键（light/dark；未知值按浅色处理）。</param>
    public static void Apply(string? theme)
    {
        var wantDark = string.Equals(theme, Dark, StringComparison.OrdinalIgnoreCase);
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            CurrentTheme = wantDark ? Dark : Light; // 应用尚未装配：只记录意图（启动顺序保证先装配再 Apply）
            return;
        }
        lock (_lock)
        {
            var merged = resources.MergedDictionaries;
            // 浅色字典 = App.xaml 首个合并字典（ Themes/DesignTokens.xaml）；深色字典挂载/摘除于其后
            var darkIndex = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                if (ReferenceEquals(merged[i], _darkDictionary))
                {
                    darkIndex = i;
                    break;
                }
            }
            if (wantDark && darkIndex < 0)
            {
                _darkDictionary ??= new ResourceDictionary
                {
                    Source = new Uri("Themes/DesignTokens.Dark.xaml", UriKind.Relative),
                };
                merged.Add(_darkDictionary); // 后挂载优先：完整并行字典整体覆盖浅色令牌
            }
            else if (!wantDark && darkIndex >= 0)
            {
                merged.RemoveAt(darkIndex); // 摘除深色字典即回浅色
            }
            CurrentTheme = wantDark ? Dark : Light;
        }
    }

    /// <summary>
    /// 热切换主题（设置页"外观"单选的运行期入口，--legacy 旧壳路径）：
    /// 先换令牌字典，再按当前主窗口类型刷新视觉树——HostWindow（v0.6.0+ 默认主窗）只重建原生层
    /// （WebView2 由 React 自行换肤，重建窗口会丢路由）；MainWindow（--legacy）重建窗口。
    /// 缺陷修复（v0.6.3 实机取证）：原守卫 `ReferenceEquals(CurrentTheme, theme)` 倒置——主题真正变化时
    /// 早退不重建、无变化时反而重建窗口；且重建目标写死 MainWindow，混合宿主下会弹出旧壳。
    /// </summary>
    /// <param name="theme">主题键（light/dark）。</param>
    public static void ApplyWithWindowRefresh(string theme)
    {
        var app = Application.Current;
        if (app is null)
        {
            Apply(theme); // 应用尚未装配：只记录意图（启动顺序保证先装配再 Apply）
            return;
        }
        if (IsDarkMatch(theme))
        {
            Apply(theme); // 主题未变化：字典幂等对齐即可，无需刷新视觉树
            return;
        }
        Apply(theme); // 先换字典：后续新建视图按新令牌解析
        var old = app.MainWindow;
        if (old is null)
        {
            return; // 启动阶段无主窗口：字典已切换，后续窗口自然按新令牌装配
        }
        if (old is HostWindow host)
        {
            host.RefreshNativeTheme(theme); // 混合宿主：仅重建原生层，避免 WebView2 重载与路由丢失
            return;
        }
        // 旧壳 MainWindow：整窗重建（MainWindow 在 DI 中为单例，重复 Resolve 会拿到已关闭实例）
        // 壳层 VM 为 DI 单例，导航/Toast/当前章等状态跨窗口重建保留
        var fresh = new MainWindow(App.Services.GetRequiredService<MainWindowViewModel>());
        app.MainWindow = fresh;
        fresh.Show();
        old.Close();
    }

    /// <summary>判定给定主题键与当前主题是否一致（判断是否需要重建窗口）。</summary>
    private static bool IsDarkMatch(string theme)
        => string.Equals(theme, Dark, StringComparison.OrdinalIgnoreCase) == IsDark;
}
