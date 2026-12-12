using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Mojing.App.Bridge;
using Mojing.App.Modules.WritingDesk;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;
using Mojing.Data.Storage;

namespace Mojing.App;

/// <summary>
/// v0.6.0 混合路由主窗口（批次 2 路由级混合架构；旧版 MainWindow 经启动参数 --legacy 保留回退）。
/// 职责：
///   1) 交给 BridgeHost 初始化 WebView2（app.local 虚拟主机映射/WebMessage 回路/导航管控）；
///   2) 路由级混合架构：React 层（WebView2，十页）与 WPF 原生层（WritingDeskView 写作台页）
///      按 Visibility 互斥切换——JS 经 Bridge "App.Navigate" 请求（BridgeDispatcher.NavigationRequested），
///      WPF 侧经 NavigateFromHost 反向通知（BridgeHost.PushNavigation → 事件 'app.navigate' → React HashRouter）；
///   3) 窗口关闭时停用 Bridge 分发器（取消在途请求）并注销事件推送桥订阅。
/// 边界：不含业务逻辑；白名单方法分发全部在 BridgeDispatcher，页面内容由 React 前端渲染。
/// </summary>
public partial class HostWindow : Window
{
    /// <summary>写作台路由（React HashRouter 路径；切到该页显示 WPF 原生层，其余页显示 WebView2 层）。</summary>
    private const string WritingDeskRoute = "/writing-desk";

    /// <summary>
    /// 全局搜索快捷键的存储键（数据根 settings.json 全局键；前端 lib/shortcut.ts 的
    /// GLOBAL_SEARCH_SHORTCUT_KEY 同名，两层共读同一配置）。
    /// </summary>
    private const string GlobalSearchShortcutKey = "ui.globalSearchShortcut";

    /// <summary>
    /// 与前端 HashRouter 对齐的路由白名单（frontend/src/App.tsx Route path 清单）；
    /// 未知路由拒绝切换并留证（防 JS 侧传错值导致两层全空屏）。
    /// </summary>
    private static readonly string[] KnownRoutes =
    {
        "/workbench",        // 工作台（= 路由根 "/"，React 侧重定向）
        WritingDeskRoute,    // 写作台（WPF 原生层唯一宿主页）
        "/annotations",      // 批注
        "/materials",        // 素材参考
        "/worldbuilding",    // 设定库
        "/relation-graph",   // 关系图
        "/timeline",         // 时间线
        "/plot-planning",    // 剧情规划
        "/statistics",       // 统计与进度
        "/global-search",    // 全局搜索
        "/data-management",  // 数据管理
        "/settings",         // 软件设置
    };

    private readonly BridgeHost _bridgeHost;
    private readonly BridgeDispatcher _dispatcher;
    private readonly BridgeEventPusher _eventPusher;
    private readonly MainWindowViewModel _shellVm;
    private readonly IProjectService _projectService;
    private readonly ILogWriter _log;

    /// <summary>当前生效路由（默认工作台；仅 UI 线程读写）。</summary>
    private string _currentRoute = "/workbench";

    /// <summary>全局搜索快捷键去抖时间戳（PreProcessInput 对同一按键可能分预览/冒泡两阶段送达）。</summary>
    private DateTime _lastGlobalSearchShortcutAt = DateTime.MinValue;

    /// <summary>全局搜索快捷键组合（v0.6.3 P2-2 可配置；启动从数据根 settings.json 装载，默认 Ctrl+Shift+F）。</summary>
    private ShortcutCombo _globalSearchShortcut = new(true, false, true, false, "F");

    /// <summary>主题全局键（v0.6.4：与前端 App.SetGlobalSetting 同源；原生层令牌据此热切换）。</summary>
    private const string ThemeSettingKey = "ui.theme";

    /// <summary>全局搜索快捷键展示串（日志留证用；与 _globalSearchShortcut 同步更新）。</summary>
    private string _globalSearchShortcutText = "Ctrl+Shift+F";

    /// <summary>当前选中词条 id（v0.6.3 P2-1：前端 App.Navigate 携带 entryId 时记录；仅 UI 线程读写，内存态）。</summary>
    private long? _selectedEntryId;

    /// <param name="bridgeHost">WebView2 宿主初始化器（DI 构造注入）。</param>
    /// <param name="dispatcher">Bridge 分发器（DI 构造注入；订阅其 NavigationRequested 路由事件）。</param>
    /// <param name="eventPusher">事件推送桥（DI 构造注入；关窗时注销订阅）。</param>
    /// <param name="shellVm">壳层视图模型（DI 构造注入）——其工厂构造时对写作台 VM 执行 SetShell 回填，
    /// 注入本参数即确保装配根关联完成（写作台 Activate 依赖 shell.CurrentProjectName 判定项目状态）。</param>
    /// <param name="writingDeskVm">写作台视图模型（DI 单例；进出写作台时 Activate 刷新，状态跨导航保留）。</param>
    /// <param name="projectService">项目生命周期服务（v0.6.4：原生顶栏项目切换下拉的最近列表/打开入口）。</param>
    /// <param name="log">日志写入器（DI 构造注入；宿主生命周期留证）。</param>
    public HostWindow(
        BridgeHost bridgeHost,
        BridgeDispatcher dispatcher,
        BridgeEventPusher eventPusher,
        MainWindowViewModel shellVm,
        IProjectService projectService,
        ILogWriter log)
    {
        InitializeComponent();
        _bridgeHost = bridgeHost;
        _dispatcher = dispatcher;
        _eventPusher = eventPusher;
        _shellVm = shellVm;
        _projectService = projectService;
        _log = log;


        // v0.6.3 P2-2：启动装载全局搜索快捷键（数据根 settings.json 全局键，AppPaths 静态口径；
        // 解析失败回退默认 Ctrl+Shift+F 并留证，不阻断启动）
        ApplyGlobalSearchShortcut(AppPaths.GetGlobalSetting(GlobalSearchShortcutKey), source: "启动装载");

        // JS→WPF 路由请求：事件可能从后台分发线程引发，统一调度回 UI 线程切层
        _dispatcher.NavigationRequested += OnNavigationRequestedFromJs;
        _dispatcher.WindowControlRequested += OnWindowControlRequested; // 集成式标题栏（v1.0.1）
        // 批次 5：项目打开后把 attachments 目录映射到 assets.local（词条图片直显）
        _dispatcher.ProjectOpened += OnProjectOpenedFromJs;
        // 批次 6（v0.6.2）：React 页跳章定位请求（全局搜索/时间线/出场记录 → 写作台编辑器）
        _dispatcher.ChapterJumpRequested += OnChapterJumpFromJs;
        // v0.6.3 P2-2：全局设置热更新（设置页保存快捷键后无需重启即生效）
        _dispatcher.GlobalSettingChanged += OnGlobalSettingChanged;
        // v0.6.3 P2-1：词条选中导航记录（前端设定库/关系图深链联动）
        _dispatcher.EntryNavigationRequested += OnEntryNavigationFromJs;
        // 全局快捷键在输入预处理阶段截获：AvalonEdit 聚焦时会自行消费 Ctrl+Shift+字母，
        // 路由隧道到不了 Window.PreviewKeyDown（v0.6.2 实机：编辑器聚焦时快捷键整键落空，
        // 章节树聚焦时正常）；PreProcessInput 早于任何控件路由，两层行为一致。
        InputManager.Current.PreProcessInput += OnHostPreProcessInput;

        Loaded += OnLoadedAsync;
        Closed += OnClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = (HwndSource)HwndSource.FromVisual(this);
        src.AddHook(WndProcHook);

        // v1.0.11：无边框窗口的缩放前提——向 HWND 注入 WS_THICKFRAME。
        // WindowStyle=None 的 WPF 窗口是 WS_POPUP（无 THICKFRAME），此时 WM_NCHITTEST
        // 返回 HTLEFT/HTRIGHT 等方向码也不会进入原生缩放循环（DefWindowProc 校验样式）。
        // 注入后配合 WM_NCCALCSIZE 返回 0（客户区=全窗）即实现无边框但可缩放的标准配方。
        var hwnd = new WindowInteropHelper(this).Handle;
        const int GWL_STYLE = -16;
        const int WS_THICKFRAME = 0x00040000;
        const int WS_CAPTION = 0x00C00000;
        var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_STYLE, (IntPtr)(style | WS_THICKFRAME | WS_CAPTION));
        _log.Info("Host", "WS_THICKFRAME 已注入（无边框可缩放配方）");

        // v1.0.13：移除 Win11 DWM 强调色描边。注入 WS_THICKFRAME|WS_CAPTION 后 DWM 按普通窗口
        // 描一圈系统强调色边框（本机橙色 4-5px，实测 RGB 255,97,26）——叠在窗口外侧形成「多一层」。
        const int DWMWA_BORDER_COLOR = 34;
        const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        var noneColor = DWMWA_COLOR_NONE;
        try
        {
            var hr = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noneColor, sizeof(int));
            _log.Info("Host", $"DWM 边框色已移除（DWMWA_BORDER_COLOR=NONE）hr={hr}");
        }
        catch (Exception ex)
        {
            _log.Warn("Host", "DWM 边框色移除失败（系统不支持时无碍）：" + ex.Message);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLongPtr32(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLongPtr32(hWnd, nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLongPtr32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLongPtr32(hWnd, nIndex, dwNewLong);

    /// <summary>Loaded 后异步初始化 WebView2：失败写日志并提示（Runtime 缺失等场景，不静默崩溃）。</summary>
    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        ApplyTitleBarTheme(); // v0.6.4：窗口标题栏跟随深色令牌（DWM immersive dark）
        try
        {
            await _bridgeHost.InitializeAsync(WebViewer);
            // 启动冒烟验证锚点（批次 2）：宿主窗口初始化完成 + BridgeHost 另有"app.local 映射成功"行
            _log.Info("Host", $"HostWindow 初始化完成（混合路由就绪）：React 层=WebView2，WPF 层=写作台，当前路由={_currentRoute}");
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            _log.Error("Bridge", "WebView2 Runtime 未就绪（Evergreen 缺失）", ex);
            MessageBox.Show(
                "WebView2 运行时缺失，无法加载新版界面。请安装 Microsoft Edge WebView2 Runtime 后重试，"
                + "或使用 --legacy 参数启动旧版界面。",
                "茶间", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Bridge", "WebView2 宿主初始化失败", ex);
            MessageBox.Show(
                "新版界面初始化失败：" + ex.Message
                + "\n可使用 --legacy 参数启动旧版界面。详情见数据目录 logs/ 应用日志。",
                "茶间", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>窗口关闭：停用分发器（在途请求取消）、注销事件推送桥与路由事件订阅。</summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _dispatcher.NavigationRequested -= OnNavigationRequestedFromJs;
        _dispatcher.WindowControlRequested -= OnWindowControlRequested;
        _dispatcher.ProjectOpened -= OnProjectOpenedFromJs;
        _dispatcher.ChapterJumpRequested -= OnChapterJumpFromJs;
        _dispatcher.GlobalSettingChanged -= OnGlobalSettingChanged;
        _dispatcher.EntryNavigationRequested -= OnEntryNavigationFromJs;
        InputManager.Current.PreProcessInput -= OnHostPreProcessInput;
        _eventPusher.Dispose(); // 注销 WeakReferenceMessenger 订阅（防关窗后继续推送悬空事件）
        _bridgeHost.Shutdown();
    }

    // =====================================================================================
    // 路由级混合架构（批次 2）
    // =====================================================================================

    /// <summary>JS→WPF 路由请求入口（BridgeDispatcher.NavigationRequested；后台线程引发，调度回 UI 线程）。</summary>
    private void OnNavigationRequestedFromJs(string page)
        => Dispatcher.BeginInvoke(() => ApplyRoute(page, notifyJs: false));

    /// <summary>
    /// React 页跳章定位（BridgeDispatcher.ChapterJumpRequested，批次 6）：切到写作台 WPF 层后
    /// 走壳层标准跳章链（JumpToChapterWithOffsetAsync 内部等待章装载完成后 LocateOffset 定位）。
    /// </summary>
    private void OnChapterJumpFromJs(long chapterId, int? offset, int? length)
        => Dispatcher.BeginInvoke(() =>
        {
            ApplyRoute(WritingDeskRoute, notifyJs: false); // 幂等切层（React 层；跳章定位由 React 写作台消费 searchJump）
            _log.Info("Host", $"跳章请求：章 #{chapterId} offset={offset} len={length}（React 写作台定位）");
        });

    /// <summary>项目打开事件（BridgeDispatcher.ProjectOpened）：同步壳层项目名（React 打开的写入路径）。</summary>
    private void OnProjectOpenedFromJs(string dbPath, string projectName)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // React 侧 Project.Open 不经过 WPF 壳层流程，壳层 VM 的项目名需由此同步——
            // 否则写作台 Activate 以 CurrentProjectName=="未打开项目" 判定，切入后显示引导态。
            _shellVm.CurrentProjectName = projectName;
        });
    }

    /// <summary>
    /// 词条选中导航（BridgeDispatcher.EntryNavigationRequested，v0.6.3 P2-1）：
    /// 前端 /worldbuilding/:id 深链把词条 id 交给宿主——此处记录内存态并留痕操作日志；
    /// 当前原生层尚无设定库页，先落内存与日志（未来原生设定库页恢复选中时使用）。
    /// </summary>
    private void OnEntryNavigationFromJs(long entryId)
        => Dispatcher.BeginInvoke(() =>
        {
            _selectedEntryId = entryId;
            _log.Info("Host", $"词条选中导航：entryId={entryId}（宿主内存态已记录）");
        });

    /// <summary>
    /// 全局设置变更（BridgeDispatcher.GlobalSettingChanged，v0.6.3 P2-2）：
    /// 设置页保存 ui.globalSearchShortcut 后热更新宿主层快捷键绑定，无需重启；
    /// ui.theme（v0.6.4 主题双通路修复）热切换原生层令牌——React 层由前端 CSS 类即时换肤。
    /// </summary>
    private void OnGlobalSettingChanged(string key, string value)
        => Dispatcher.BeginInvoke(() =>
        {
            if (string.Equals(key, ThemeSettingKey, StringComparison.OrdinalIgnoreCase))
            {
                RefreshNativeTheme(value);
                return;
            }
            if (!string.Equals(key, GlobalSearchShortcutKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            ApplyGlobalSearchShortcut(value, source: "GlobalSettingChanged 事件");
        });

    /// <summary>
    /// 主题热切换（ui.theme 全局键）：换令牌字典后整体重挂写作台视图。
    /// 为什么是"重挂视图"而不是重建窗口：WPF 画刷装载后冻结、样式经 StaticResource 固化引用，
    /// 已装配的视觉树不会随字典替换改色；而重建 HostWindow 会连带 WebView2 重载（React 侧已自行
    /// 按 CSS 类换肤，重载只会丢路由与滚动位置）。故仅重建原生层内容并以同一 VM 回接 DataContext，
    /// 写作业务状态（当前章/光标/面板宽）零丢失。启动阶段按 settings.json 装载的路径见 ThemeManager.Apply。
    /// </summary>
    /// <param name="theme">主题键（light/dark）。</param>
    public void RefreshNativeTheme(string theme)
    {
        ThemeManager.Apply(theme); // 字典幂等替换（后挂载深色字典优先）
        ApplyTitleBarTheme();      // 系统标题栏跟随深色（DWM）
        _log.Info("Host", $"主题刷新完成（v1.0.19 移除原生写作台层后仅剩令牌与标题栏）：{ThemeManager.CurrentTheme}");
    }

    /// <summary>
    /// 窗口标题栏深浅（v0.6.4 反馈修正：深色主题下系统标题栏仍为白底，与夜色调割裂）：
    /// Win10 1809+ / Win11 的 DWMWA_USE_IMMERSIVE_DARK_MODE（20）；旧系统调用失败静默忽略。
    /// </summary>
    private void ApplyTitleBarTheme()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }
            var dark = ThemeManager.IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        }
        catch
        {
            // 非支持系统（旧版 Windows）：保持系统默认标题栏，不影响主体换肤
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// 装载/热更新全局搜索快捷键：ShortcutParser 解析失败回退默认 Ctrl+Shift+F 并留证（不阻断启动）。
    /// </summary>
    private void ApplyGlobalSearchShortcut(string? raw, string source)
    {
        var combo = ShortcutParser.TryParse(raw);
        if (combo is null)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                _log.Warn("Host", $"全局搜索快捷键 \"{raw}\" 无法解析（{source}），回退默认 Ctrl+Shift+F");
            }
            combo = new ShortcutCombo(true, false, true, false, "F");
        }
        _globalSearchShortcut = combo;
        _globalSearchShortcutText = combo.ToDisplayString();
        _log.Info("Host", $"全局搜索快捷键已生效：{_globalSearchShortcutText}（{source}）");
    }

    /// <summary>把 ShortcutCombo 主键名映射为 WPF Key 枚举（字母/数字/F 功能键/命名键）；不支持的主键返回 null。</summary>
    private static Key? MapComboKey(string keyName)
    {
        if (keyName.Length == 1)
        {
            var upper = char.ToUpperInvariant(keyName[0]);
            if (upper is >= 'A' and <= 'Z')
            {
                return Key.A + (upper - 'A'); // Key 枚举 A–Z 连续
            }
            if (upper is >= '0' and <= '9')
            {
                return Key.D0 + (upper - '0'); // Key 枚举 D0–D9 连续
            }
            return null;
        }
        if (keyName.Length is >= 2 and <= 3
            && (keyName[0] == 'F' || keyName[0] == 'f')
            && int.TryParse(keyName.AsSpan(1), out var fn)
            && fn is >= 1 and <= 24)
        {
            return Key.F1 + (fn - 1); // Key 枚举 F1–F24 连续
        }
        return keyName switch
        {
            "Space" => Key.Space,
            "Enter" => Key.Enter,
            "Escape" => Key.Escape,
            "Tab" => Key.Tab,
            "Backspace" => Key.Back,
            "Delete" => Key.Delete,
            "Insert" => Key.Insert,
            "Home" => Key.Home,
            "End" => Key.End,
            "PageUp" => Key.PageUp,
            "PageDown" => Key.PageDown,
            "Up" => Key.Up,
            "Down" => Key.Down,
            "Left" => Key.Left,
            "Right" => Key.Right,
            _ => null, // ImeProcessed 等宿主不可靠键位不开放（解析器也不接受）
        };
    }

    /// <summary>把 ShortcutCombo 修饰键映射为 WPF ModifierKeys（组合解析器保证至少含 Ctrl/Alt/Win 之一）。</summary>
    private static ModifierKeys MapComboModifiers(ShortcutCombo combo)
    {
        var modifiers = ModifierKeys.None;
        if (combo.Ctrl)
        {
            modifiers |= ModifierKeys.Control;
        }
        if (combo.Alt)
        {
            modifiers |= ModifierKeys.Alt;
        }
        if (combo.Shift)
        {
            modifiers |= ModifierKeys.Shift;
        }
        if (combo.Win)
        {
            modifiers |= ModifierKeys.Windows;
        }
        return modifiers;
    }

    /// <summary>WPF 修饰键全掩码（Keyboard.Modifiers 与之按位与后即"当前实际按下集合"；WPF 无 Modifiers 掩码成员，显式组合）。</summary>
    private const ModifierKeys AllModifierKeysMask =
        ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Windows;

    /// <summary>
    /// 当前键盘修饰键状态是否精确命中已配置组合（KeyBinding Modifiers 语义：多按一个修饰键即不命中）。
    /// 键位归一（System/ImeProcessed 取真实键）由调用方完成后传入。
    /// </summary>
    private bool MatchesGlobalSearchShortcut(Key key)
    {
        var expectedKey = MapComboKey(_globalSearchShortcut.Key);
        if (expectedKey is null || key != expectedKey.Value)
        {
            return false;
        }
        var expectedModifiers = MapComboModifiers(_globalSearchShortcut);
        if (expectedModifiers == ModifierKeys.None)
        {
            return false; // 双保险：组合必须带修饰键（ShortcutParser 已保证）
        }
        return (Keyboard.Modifiers & AllModifierKeysMask) == expectedModifiers;
    }

    /// <summary>
    /// 原生层统一导航入口（侧栏/顶栏右侧按钮，Tag=目标路由）：切 React 层并反向通知路由。
    /// 写作台页自身不参与（已在当前层）；其余入口与 React 侧栏一一对应，保证两套外壳行为一致。
    /// </summary>
    private void OnNativeNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string route } && route.Length > 0)
        {
            NavigateFromHost(route);
        }
    }

    /// <summary>原生顶栏全局搜索入口（与 React 顶栏搜索框同位置）：切到全局搜索页。</summary>
    private void OnNativeSearchClick(object sender, RoutedEventArgs e)
        => NavigateFromHost("/global-search");

    // ==================== 内嵌浏览器侧栏（v0.7.8，学习自 ZCode 侧栏浏览器） ====================

    /// <summary>
    /// 集成式标题栏窗口控制（v1.0.1）：drag=DragMove（须在鼠标按住时同步调用）、
    /// minimize/maximize-toggle=WindowState、close=Close。事件在桥后台线程引发，
    /// 一律 BeginInvoke 回 UI 线程执行。
    /// </summary>
    private void OnWindowControlRequested(WindowDragAction a)
    {
        // v1.0.10：快路径在 UI 线程同步到达 → 立即执行；旧异步路径仍经 BeginInvoke 兜底
        if (Dispatcher.CheckAccess()) ExecuteWindowControl(a);
        else Dispatcher.BeginInvoke((Action)(() => ExecuteWindowControl(a)));
    }

    private void ExecuteWindowControl(WindowDragAction a)
        {
            switch (a.Action)
            {
                case "begin":
                    BeginWindowDrag(a.X, a.Y);
                    break;
                case "move":
                    MoveWindowDrag(a.X, a.Y);
                    break;
                case "end":
                    _windowDragActive = false;
                    break;
                case "resize-begin":
                    BeginWindowResize(a.Edge ?? "", a.X, a.Y);
                    break;
                case "resize-move":
                    MoveWindowResize(a.X, a.Y);
                    break;
                case "resize-end":
                    _resizeActive = false;
                    break;
                case "minimize":
                    WindowState = WindowState.Minimized;
                    break;
                case "maximize-toggle":
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    break;
                case "close":
                    Close();
                    break;
            }
        }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // ---- v1.0.9 手动窗口移动状态 ----
    private bool _windowDragActive;
    private bool _nchittestLogged;
    private bool _nccalcClampLogged; // 最大化钳制一次性日志标记
    private double _dragDpi = 1.0;
    private double _dragStartCursorX, _dragStartCursorY; // DIP（JS screenX 标度，Chromium 按显示器缩放折算）
    private double _dragStartLeft, _dragStartTop;        // DIP

    /// <summary>拖拽开始：最大化先还原并落到光标下；记录拖拽基准（JS screenX/Y 为 DIP，无需换算）。</summary>
    private void BeginWindowDrag(double cursorPhysX, double cursorPhysY)
    {
        double cx = cursorPhysX, cy = cursorPhysY;
        if (WindowState == WindowState.Maximized)
        {
            double w = RestoreBounds.Width, h = RestoreBounds.Height;
            WindowState = WindowState.Normal;
            Left = cx - w / 2;
            Top = Math.Max(0, cy - 30);
        }
        _dragStartCursorX = cx;
        _dragStartCursorY = cy;
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragMoveLogged = false; // v1.0.17
        _windowDragActive = true;
    }

    /// <summary>拖拽移动：Left/Top = 基准 + 光标位移（JS screenX/Y 与 Left/Top 同为 DIP 标度）。</summary>
    private void MoveWindowDrag(double cursorPhysX, double cursorPhysY)
    {
        if (!_windowDragActive) return;
        var nl = _dragStartLeft + (cursorPhysX - _dragStartCursorX);
        var nt = _dragStartTop + (cursorPhysY - _dragStartCursorY);
        Left = nl;
        Top = nt;
        if (!_dragMoveLogged) // v1.0.17：拖拽移动日志降噪——每次拖拽只记首条（此前每 move 一条，活跃用户单日数万行）
        {
            _dragMoveLogged = true;
            _log.Info("Host", $"drag-move：首个目标 Left={nl} Top={nt}");
        }
    }

    /// <summary>边缘 8 物理像素带的命中码（0=不在带内）：父窗口钩子与 WebView2 子窗口转发共用同一判定。</summary>
    private int BandHitTestCode(IntPtr lParam)
    {
        if (WindowState == WindowState.Maximized) return 0;
        var root = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(root, out var r)) return 0;
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        const int edge = 8; // 物理像素
        bool left = x - r.Left < edge, right = r.Right - x <= edge, top = y - r.Top < edge, bottom = r.Bottom - y <= edge;
        if (top && left) return HTTOPLEFT;
        if (top && right) return HTTOPRIGHT;
        if (bottom && left) return HTBOTTOMLEFT;
        if (bottom && right) return HTBOTTOMRIGHT;
        if (left) return HTLEFT;
        if (right) return HTRIGHT;
        if (top) return HTTOP;
        if (bottom) return HTBOTTOM;
        return 0;
    }

    // ---- v1.0.13：前端热区驱动的窗口缩放（零环方案；坐标=DIP，与拖拽同管道） ----
    private bool _dragMoveLogged; // v1.0.17：本次拖拽是否已记过移动日志
    private bool _resizeActive;
    private string _resizeEdge = "";
    private double _resizeStartX, _resizeStartY;
    private double _resizeStartLeft, _resizeStartTop, _resizeStartWidth, _resizeStartHeight;

    private void BeginWindowResize(string edge, double cursorX, double cursorY)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal; // 最大化下缩放 = 先还原
            return;
        }
        _resizeEdge = edge;
        _resizeStartX = cursorX;
        _resizeStartY = cursorY;
        _resizeStartLeft = Left;
        _resizeStartTop = Top;
        _resizeStartWidth = ActualWidth;
        _resizeStartHeight = ActualHeight;
        _resizeActive = true;
    }

    private void MoveWindowResize(double cursorX, double cursorY)
    {
        if (!_resizeActive) return;
        var dx = cursorX - _resizeStartX;
        var dy = cursorY - _resizeStartY;
        var l = _resizeStartLeft;
        var t = _resizeStartTop;
        var w = _resizeStartWidth;
        var h = _resizeStartHeight;
        var e = _resizeEdge;
        if (e.Contains('l')) { l += dx; w -= dx; }
        if (e.Contains('r')) { w += dx; }
        if (e.Contains('t')) { t += dy; h -= dy; }
        if (e.Contains('b')) { h += dy; }
        const double minW = 800, minH = 600;
        if (w < minW) { if (e.Contains('l')) l = _resizeStartLeft + _resizeStartWidth - minW; w = minW; }
        if (h < minH) { if (e.Contains('t')) t = _resizeStartTop + _resizeStartHeight - minH; h = minH; }
        Left = l;
        Top = t;
        Width = w;
        Height = h;
    }

    private const int WM_NCHITTEST = 0x84;
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int WM_NCCALCSIZE = 0x83;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int MONITOR_DEFAULTTONEAREST = 2;
    private const int WM_GETMINMAXINFO = 0x24;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFOPOINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public MINMAXINFOPOINT Reserved;
        public MINMAXINFOPOINT MaxSize;
        public MINMAXINFOPOINT MaxPosition;
        public MINMAXINFOPOINT MinTrack;
        public MINMAXINFOPOINT MaxTrack;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public WinRect rcMonitor;
        public WinRect rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NCCALCSIZE_PARAMS { public WinRect rgrc0, rgrc1, rgrc2; public IntPtr lppos; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public MINMAXINFOPOINT ptMinPosition, ptMaxPosition;
        public WinRect rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    /// <summary>v1.0.11 无边框可缩放标准配方（无 WindowChrome）三补丁：①WS_THICKFRAME 注入（OnSourceInitialized）；
    /// ②WM_NCCALCSIZE 返 0（客户区=全窗，去原生标题栏）；③边缘 8 物理像素 NCHITTEST 方向码 + 最大化钳制工作区。</summary>
    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var src = System.Windows.PresentationSource.FromVisual(this);
            double dpi = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            var wa = SystemParameters.WorkArea; // DIP
            mmi.MaxPosition = new MINMAXINFOPOINT { X = (int)(wa.Left * dpi), Y = (int)(wa.Top * dpi) };
            mmi.MaxSize = new MINMAXINFOPOINT { X = (int)(wa.Width * dpi), Y = (int)(wa.Height * dpi) };
            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_NCCALCSIZE && (int)wParam == 1)
        {
            // v1.0.11 标准配方第二件：客户区=全窗（去掉原生标题栏绘制，同时保留 WS_THICKFRAME 缩放能力）。
            // 缺此分支时原生标题栏会露出（2026-11-23 截图实证：双标题栏）。
            handled = true;
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref wp))
            {
                if (wp.showCmd == SW_SHOWMAXIMIZED)
                {
                    // 最大化悬挂外扩（实测窗口矩形 (-9,-9) 2578×1458：客户区越屏 9px 被裁）→ 客户区钳回工作区。
                    // 本机任务栏为自动隐藏式（rcWork=全屏，SPI_GETWORKAREA 实证），钳制值即正确满屏。
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi))
                    {
                        var p = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
                        p.rgrc0 = mi.rcWork;
                        Marshal.StructureToPtr(p, lParam, true);
                        if (!_nccalcClampLogged)
                        {
                            _nccalcClampLogged = true;
                            _log.Info("Host", $"NCCALCSIZE 最大化客户区已钳回工作区 ({mi.rcWork.Left},{mi.rcWork.Top})-({mi.rcWork.Right},{mi.rcWork.Bottom})");
                        }
                    }
                }
                else
                {
                    _nccalcClampLogged = false;
                }
            }
            return IntPtr.Zero;
        }
        if (msg == WM_NCHITTEST && WindowState != WindowState.Maximized)
        {
            // v1.0.11 标准配方第三件：客户区=全窗后 DefWindowProc 对全窗返回 HTCLIENT，
            // 边缘缩放方向码必须由本钩子返还（8 物理像素带）。
            if (!_nchittestLogged)
            {
                _nchittestLogged = true;
                _log.Info("Host", $"NCHITTEST 钩子已激活（首次命中）hwnd={hwnd}");
            }
            var code = BandHitTestCode(lParam);
            if (code != 0)
            {
                handled = true;
                return (IntPtr)code;
            }
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect r);



    /// <summary>
    /// 全局搜索快捷键的输入预处理通道（v0.6.2 实机修正；v0.6.3 P2-2 组合可配置）：
    /// AvalonEdit 编辑器聚焦时会自行消费 Ctrl+Shift+字母，按键到不了 Window.PreviewKeyDown 隧道
    /// （章节树聚焦时同一按键正常）；PreProcessInput 早于全部控件路由，两层焦点下行为一致。
    /// 命中即标记 Handled 并切到全局搜索；250ms 去抖防同一次按键的预览/冒泡两阶段重复触发。
    /// </summary>
    private void OnHostPreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is not KeyEventArgs keyArgs)
        {
            return;
        }
        var key = keyArgs.Key == Key.System ? keyArgs.SystemKey
                : keyArgs.Key == Key.ImeProcessed ? keyArgs.ImeProcessedKey
                : keyArgs.Key;
        if (!MatchesGlobalSearchShortcut(key))
        {
            return;
        }
        var now = DateTime.UtcNow;
        if ((now - _lastGlobalSearchShortcutAt).TotalMilliseconds < 250)
        {
            return;
        }
        _lastGlobalSearchShortcutAt = now;
        e.StagingItem.Input.Handled = true;
        _log.Info("Host", $"快捷键 {_globalSearchShortcutText}：切到全局搜索");
        NavigateFromHost("/global-search");
    }

    /// <summary>
    /// 全局搜索快捷键 → 全局搜索（批次 6，v0.6.2；v0.6.3 P2-2 组合可配置）：
    /// 恢复旧版壳层 MainWindow.InputBindings 的入口。混合宿主下键盘焦点分属两层：
    /// 焦点在 WPF 原生写作台层时由本 Window 级 PreviewKeyDown 截获（AvalonEdit 会消费大量按键，
    /// 故用 Preview 隧道在编辑器处理前拦截）；焦点在 React 层（WebView2 独立 HWND）时按键不进入
    /// WPF 消息循环，由 App.tsx 的 window keydown 处理，两层互不重复触发。
    /// 修饰键精确匹配（与旧版 KeyBinding Modifiers 语义一致；与 PreProcessInput 共用组合状态）。
    /// </summary>
    private void OnHostPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 键位归一：System（Alt 组合）与 ImeProcessed（输入法激活时 WPF 把字符键报为 ImeProcessed，
        // 真实键位在 ImeProcessedKey）都要取真实键——写作台 AvalonEdit 聚焦且中文输入法激活时，
        // Ctrl+Shift+F 曾整键落空（v0.6.2 实机复现），补 ImeProcessed 分支后可达。
        var key = e.Key == Key.System ? e.SystemKey
                : e.Key == Key.ImeProcessed ? e.ImeProcessedKey
                : e.Key;
        if (!MatchesGlobalSearchShortcut(key))
        {
            return;
        }
        e.Handled = true;
        _log.Info("Host", $"快捷键 {_globalSearchShortcutText}：切到全局搜索");
        NavigateFromHost("/global-search");
    }

    /// <summary>
    /// WPF→JS 路由入口（宿主/WPF 侧主动导航；本批 WPF 层仅写作台一页，留作后续原生页扩展挂载点）：
    /// 切层后经 BridgeHost.PushNavigation 以事件 'app.navigate'（payload {page}）反向通知 React HashRouter 跳转。
    /// </summary>
    public void NavigateFromHost(string page)
        => Dispatcher.BeginInvoke(() => ApplyRoute(page, notifyJs: true));

    /// <summary>
    /// 路由切换核心：按页路由切两层 Visibility（互斥：一层 Visible 则另一层 Collapsed）。
    /// </summary>
    /// <param name="rawPage">请求路由原文（前端 HashRouter 路径，如 /writing-desk；容忍缺省前导斜杠）。</param>
    /// <param name="notifyJs">true 时经事件 'app.navigate' 反向通知 React（WPF→JS 方向）；
    /// JS→WPF 方向传 false——React 发起方自己已完成路由跳转，若再回推事件而前端又在事件里回调
    /// App.Navigate 会形成回声环路，故宿主侧不做二次通知。</param>
    private void ApplyRoute(string rawPage, bool notifyJs)
    {
        var page = NormalizeRoute(rawPage);
        if (page is null)
        {
            _log.Warn("Host", $"混合路由拒绝未知路由：{rawPage}（保持当前路由 {_currentRoute}）");
            return;
        }
        if (string.Equals(page, _currentRoute, StringComparison.Ordinal))
        {
            return; // 幂等：同页重复请求不切层、不触发 Activate（防打断写作台自动保存环）
        }

        // v0.6.4 单一技术栈：写作台已迁移 React（/writing-desk 由 React 完整渲染），
    // 原生层不再参与路由切换；WPF 两层保持 WebView2 常显，彻底消除 airspace/弹层截断类问题。
    // （原生 WritingDeskView 仅保留为 legacy 旧壳 --legacy 的实现，混合宿主不再挂载其交互。）
    WebViewer.Visibility = Visibility.Visible;

    _currentRoute = page;
    _log.Info("Host", $"路由切换：{page}（React WebView2 单层）");

    if (notifyJs)
    {
        _bridgeHost.PushNavigation(page); // WPF→JS 反向通知：React HashRouter 同步跳转
    }
    }

    /// <summary>路由归一化与白名单校验：容忍缺省前导斜杠；'/' 与 '/workbench' 等价；未知路由返回 null（拒绝）。</summary>
    private static string? NormalizeRoute(string rawPage)
    {
        var trimmed = rawPage?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }
        if (trimmed[0] != '/')
        {
            trimmed = "/" + trimmed;
        }
        if (string.Equals(trimmed, "/", StringComparison.Ordinal))
        {
            return "/workbench"; // 路由根等价工作台（前端 Route path="/" 重定向对齐）
        }
        foreach (var known in KnownRoutes)
        {
            if (string.Equals(known, trimmed, StringComparison.Ordinal))
            {
                return known;
            }
        }
        return null;
    }
}
