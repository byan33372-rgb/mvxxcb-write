using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Mojing.App.Services;

namespace Mojing.App.Modules.WritingDesk;

/// <summary>
/// 写作台视图 code-behind（所属 Mojing.App/Modules/WritingDesk）。
/// 承载纯视图手势与视觉编排：素材抽屉双击插入、卷章树拖拽手势（DoDragDrop/落点比例）、左/右栏分隔条拖宽、
/// 沉浸"深夜书房"覆盖层呈现（Popup 覆盖整窗、浮条 3s 淡出、上缘热区唤回、进出 160ms 淡入淡出、编辑器整体重挂）。
/// 全部业务逻辑（排序计算/服务调用/偏好写库/保存环）在 WritingDeskViewModel（MVVM 纪律，Development/02）；
/// 本类只消费 VM 的公开状态与方法（拖宽 Begin/Drag/End、命令），绝不触碰文档与自动保存链路。
/// </summary>
public partial class WritingDeskView : UserControl
{
    /// <summary>拖拽起始锚点（按下时记录，超过系统拖拽阈值才发起 DoDragDrop）。</summary>
    private Point? _dragAnchor;

    /// <summary>右栏分隔条拖宽进行中（捕获鼠标期间为 true）。</summary>
    private bool _isRightSplitterDragging;

    /// <summary>左栏分隔条拖宽进行中（捕获鼠标期间为 true；与右栏互斥，各自独立跟踪）。</summary>
    private bool _isLeftSplitterDragging;

    // ============ 沉浸覆盖层（"深夜书房"）视图状态 ============

    /// <summary>编辑器在桌面三栏中的原宿主面板（构造期捕获；退出沉浸时按原索引重挂回去，保证浮层 z 序不变）。</summary>
    private Panel? _editorHomePanel;

    /// <summary>沉浸期间跟踪的宿主窗口（尺寸变化同步给 Popup 根；退出时解除订阅）。</summary>
    private Window? _immersiveWindow;

    /// <summary>沉浸浮条 3s 无输入自动淡出计时器（UI 线程；打字/鼠标移动/热区唤回都会重置）。</summary>
    private readonly DispatcherTimer _immersiveBarTimer;

    /// <summary>浮条当前是否可见（避免重复动画；隐藏中的一切输入类活动都会重新唤起）。</summary>
    private bool _immersiveBarsShown;

    /// <summary>沉浸浮条淡出间隔（任务规格 3 秒无输入淡出）。</summary>
    private static readonly TimeSpan ImmersiveBarHideDelay = TimeSpan.FromSeconds(3);

    /// <summary>构造：组件初始化、编辑器原宿主捕获、VM 状态订阅（业务编排全部经 DataContext 绑定完成）。</summary>
    public WritingDeskView()
    {
        InitializeComponent();

        // 捕获编辑器原宿主（桌面三栏中央网格；初始子序：编辑器/骨架/选区条/查找浮层，退出沉浸须插回索引 0）
        _editorHomePanel = BodyEditor.Parent as Panel;

        // VM 状态订阅：IsImmersive 变化 → 覆盖层进出场（VM 只持状态，视觉编排收敛在本视图）
        DataContextChanged += OnViewDataContextChanged;
        Unloaded += OnViewUnloaded;

        // 浮条淡出计时器（Tick 即隐藏；ShowImmersiveBars 每次重置）
        _immersiveBarTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = ImmersiveBarHideDelay,
        };
        _immersiveBarTimer.Tick += (_, _) => HideImmersiveBars();

        // 编辑器输入活动 → 浮条计时重置（打字 = 输入；非沉浸时直接短路）
        BodyEditor.Editor.TextChanged += (_, _) => OnImmersiveActivity();
        BodyEditor.Editor.TextArea.Caret.PositionChanged += (_, _) => OnImmersiveActivity();
    }

    // ============ 快捷键隧道分派（GUI 验收缺陷修复，与 UserControl.InputBindings 组成双保险） ============

    /// <summary>
    /// PreviewKeyDown 隧道快捷键分派（Ctrl+Alt+M 批注 / F11 沉浸 / Esc 分级退出 / Ctrl+S 保存 / Ctrl+F 查找 / Ctrl+H 替换）。
    /// 目的：AvalonEdit TextArea 等编辑器子控件持有键盘焦点时会先于气泡路由消化按键，UserControl.InputBindings
    /// 的 KeyBinding 因此在"编辑器聚焦"场景下失效（GUI 验收实测：Ctrl+Alt+M 无法唤起批注对话框）。本隧道处理器
    /// 在事件到达编辑器之前显式调用 VM 命令，对编辑器任何子控件持有焦点均生效；命中即置 e.Handled=true，
    /// 抑制后续气泡 KeyDown，避免与 InputBindings 的 KeyBinding 重复执行（未命中一律放行，不干扰编辑器自身按键）。
    /// </summary>
    private void OnDeskPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is WritingDeskViewModel vm)
        {
            DispatchDeskShortcuts(vm, e);
        }
    }

    /// <summary>
    /// 沉浸覆盖层内的快捷键隧道分派：Popup 与主视觉树分离，主窗/UserControl 的 PreviewKeyDown 不会路由进来，
    /// 因此覆盖层根节点自带同一组分派（共享 <see cref="DispatchDeskShortcuts"/>，保证 F11/Esc/Ctrl+S 等在沉浸内同效）。
    /// </summary>
    private void OnImmersivePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is WritingDeskViewModel vm)
        {
            DispatchDeskShortcuts(vm, e);
        }
    }

    /// <summary>桌面与沉浸覆盖层共用的快捷键分派（命中置 e.Handled；逻辑与 WritingDesk InputBindings 注释互为双保险）。</summary>
    private void DispatchDeskShortcuts(WritingDeskViewModel vm, KeyEventArgs e)
    {
        // Alt 组合键（含 Ctrl+Alt=AltGr 场景）下 WPF 把 e.Key 报为 Key.System，真实键位在 e.SystemKey；
        // 中文输入法激活时字符键可能报为 Key.ImeProcessed，真实键位在 e.ImeProcessedKey——两类都须统一取真实键
        //（v0.6.2 实机：编辑器聚焦时 Ctrl+Shift+M 曾因 ImeProcessed 整键落空）。
        var key = e.Key == Key.System ? e.SystemKey
                : e.Key == Key.ImeProcessed ? e.ImeProcessedKey
                : e.Key;
        var modifiers = Keyboard.Modifiers;
        var ctrl = (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        var alt = (modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
        var shift = (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        // Ctrl+Alt+M 添加批注：选区起点/长度由编辑器 SelectionChanged 实时回写 VM（NovelTextEditor 双向绑定），
        // 命令内部直接消费该值，聚焦状态不影响取数；无选区时 VM 自行 Toast 提示。
        // 批次 5（B2）：Ctrl+Shift+M 为等价别名——本机 Ctrl+Alt+M 可能被第三方全局热键占用（RegisterHotKey=203 实证），
        // 应用内隧道能收到时两条都生效；若前者被系统级占用而收不到，用户可用后者。
        if (ctrl && ((alt && !shift) || (shift && !alt)) && key == Key.M)
        {
            vm.AddAnnotationCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // F11 沉浸写作切换（视图级状态，编辑器不消费该键，覆盖层内外均生效）
        if (key == Key.F11)
        {
            vm.ToggleImmersiveCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Esc 分级退出：仅在确有可退出层级（查找浮层/沉浸模式）时拦截，避免吞掉
        // ComboBox 下拉等子控件的默认 Esc 语义（VM 的 HandleEscape 也只处理这两个层级）
        if (key == Key.Escape && (vm.IsFindOpen || vm.IsImmersive))
        {
            vm.HandleEscapeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Ctrl+S 手动保存：与 MainWindow 级 Ctrl+S KeyBinding 同一终点（SaveNowAsync，内部自处理异常与 Toast）；
        // 此处置 Handled 防止两路重复保存
        if (ctrl && !alt && !shift && key == Key.S)
        {
            _ = vm.SaveNowAsync(); // 异步落盘，异常与用户反馈均在 VM 内闭环
            e.Handled = true;
            return;
        }

        // Ctrl+F / Ctrl+H：查找/替换浮层开关（与 InputBindings 同命令；沉浸内按下会先退沉浸再开浮层，VM 处理）
        if (ctrl && !alt && !shift && key == Key.F)
        {
            vm.OpenFindCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (ctrl && !alt && !shift && key == Key.H)
        {
            vm.OpenReplaceCommand.Execute(null);
            e.Handled = true;
            return;
        }
    }

    // ============ 沉浸覆盖层（"深夜书房"）进出场编排 ============

    /// <summary>VM DataContext 变化：挂/摘 VM 状态监听；若装配即处于沉浸（换页返回/窗口重建）立即呈现覆盖层。</summary>
    private void OnViewDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is WritingDeskViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        if (e.NewValue is WritingDeskViewModel newVm)
        {
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            ApplyImmersiveVisual(newVm.IsImmersive);
        }
    }

    /// <summary>VM 属性变化：仅关心 IsImmersive（沉浸状态的视觉出口）。</summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(WritingDeskViewModel.IsImmersive), StringComparison.Ordinal) &&
            sender is WritingDeskViewModel vm)
        {
            ApplyImmersiveVisual(vm.IsImmersive);
        }
    }

    /// <summary>视图卸载兜底：换页/窗口重建时若覆盖层仍开着，立即无声收场（关闭 Popup + 编辑器归位），防悬空 Popup 残留。</summary>
    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (ImmersivePopup.IsOpen)
        {
            TeardownImmersiveVisual(restoreFocus: false);
        }
        if (DataContext is WritingDeskViewModel vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    /// <summary>按 VM 沉浸状态分派进/出场（重复同向调用为幂等空操作）。</summary>
    private void ApplyImmersiveVisual(bool entering)
    {
        if (entering)
        {
            EnterImmersiveVisual();
        }
        else if (ImmersivePopup.IsOpen)
        {
            ExitImmersiveVisual();
        }
    }

    /// <summary>
    /// 进场：择深一档纸色 → 接回 VM 绑定 → 同步窗口尺寸 → 编辑器整体重挂入覆盖层（同一实例，TextDocument/
    /// 撤销栈/自动保存计时全不动）→ 开 Popup → 160ms 淡入 → 焦点跟入正文 → 呈现浮条（3s 后自动淡出）。
    /// </summary>
    private void EnterImmersiveVisual()
    {
        if (ImmersivePopup.IsOpen)
        {
            return; // 已在沉浸（幂等保护）
        }
        var win = Window.GetWindow(this);
        if (win is null)
        {
            return; // 视图未挂窗（装配瞬态）：跳过，等下一次状态通知
        }

        // 深夜书房背景 = 深一档纸色：浅色主题按批次规格 #EFE9DD；深色主题取深色纸 #33302A 再深一档 #2B2924（同法派生）
        ImmersiveRoot.Background = ThemeManager.IsDark ? MakeSolidBrush(0xFF2B2924) : MakeSolidBrush(0xFFEFE9DD);
        ImmersiveRoot.DataContext = DataContext; // Popup 与主视觉树分离：手动接回 VM 绑定

        // 窗口尺寸同步（初值 + 订阅后续变化；Popup 不能经视觉树继承窗口绑定）
        _immersiveWindow = win;
        win.SizeChanged += OnImmersiveWindowSizeChanged;
        SyncImmersiveSize(win);

        // 编辑器整体重挂：从桌面中央摘出放入覆盖层宿主（依赖属性与绑定不变，光标/选区/撤销栈天然保留）
        _editorHomePanel?.Children.Remove(BodyEditor);
        ImmersiveEditorHost.Content = BodyEditor;

        ImmersivePopup.IsOpen = true;
        AnimateOpacity(ImmersiveRoot, from: 0, to: 1); // 进场 160ms 淡入（AnimDurationMedium 令牌）
        ShowImmersiveBars();                            // 浮条先呈现，3s 无输入自动淡出
        BodyEditor.Editor.TextArea.Focus();             // 焦点跟入覆盖层：光标位置保持，可直接续写
    }

    /// <summary>出场：160ms 淡出完成后关闭 Popup、编辑器按原索引归位、焦点返还正文（详见 Teardown）。</summary>
    private void ExitImmersiveVisual()
    {
        if (!ImmersivePopup.IsOpen)
        {
            return; // 已退出（幂等保护）
        }
        _immersiveBarTimer.Stop();
        _immersiveBarsShown = false;

        // 出场 160ms 淡出（AnimDurationMedium 令牌），动画完成后再做结构回滚，避免跳变
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, ImmersiveFadeTime);
        fade.Completed += (_, _) => TeardownImmersiveVisual(restoreFocus: true);
        ImmersiveRoot.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>结构回滚：关 Popup、清动画值、解除尺寸订阅、编辑器插回桌面中央原索引 0、焦点返还。</summary>
    private void TeardownImmersiveVisual(bool restoreFocus)
    {
        _immersiveBarTimer.Stop();
        _immersiveBarsShown = false;
        ImmersiveRoot.BeginAnimation(OpacityProperty, null);
        ImmersiveRoot.Opacity = 1; // 清除动画残留值，下一次进场从 0 重新淡入
        ImmersivePopup.IsOpen = false;

        if (_immersiveWindow is not null)
        {
            _immersiveWindow.SizeChanged -= OnImmersiveWindowSizeChanged;
            _immersiveWindow = null;
        }

        // 编辑器归位：插回原宿主索引 0（初始子序第一位），保证骨架/选区条/查找浮层的上层 z 序不变
        ImmersiveEditorHost.Content = null;
        if (_editorHomePanel is not null && !_editorHomePanel.Children.Contains(BodyEditor))
        {
            _editorHomePanel.Children.Insert(0, BodyEditor);
        }

        if (restoreFocus)
        {
            BodyEditor.Editor.TextArea.Focus(); // 退出即回到桌面写作位
        }
    }

    /// <summary>窗口尺寸变化 → 覆盖层根同步（跟随窗口缩放，保持整窗覆盖）。</summary>
    private void OnImmersiveWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Window win)
        {
            SyncImmersiveSize(win);
        }
    }

    /// <summary>
    /// 把覆盖层根尺寸对齐宿主窗口"客户区"：
    /// 注意 Window.ActualHeight/ActualWidth 含非客户区标题栏，而 Popup 的 Relative 定位锚在客户区原点——
    /// 直接用会令覆盖层底部超出窗口底缘（底部浮条被裁出窗外）。故以窗口 Content（客户区填充元素）的
    /// 实际尺寸为准，未加载时回退 ActualWidth/ActualHeight。
    /// </summary>
    private void SyncImmersiveSize(Window win)
    {
        if (win.Content is FrameworkElement client && client.ActualHeight > 0 && client.ActualWidth > 0)
        {
            ImmersiveRoot.Width = client.ActualWidth;
            ImmersiveRoot.Height = client.ActualHeight;
            return;
        }
        ImmersiveRoot.Width = win.ActualWidth;
        ImmersiveRoot.Height = win.ActualHeight;
    }

    // ============ 沉浸浮条（3s 无输入淡出 + 上缘热区唤回） ============

    /// <summary>呈现上/下浮条并重置 3s 淡出计时（已可见时仅重置计时，不重复动画）。</summary>
    private void ShowImmersiveBars()
    {
        _immersiveBarTimer.Stop();
        _immersiveBarTimer.Start();
        if (_immersiveBarsShown)
        {
            return;
        }
        _immersiveBarsShown = true;
        ImmersiveTopBar.IsHitTestVisible = true;
        ImmersiveBottomBar.IsHitTestVisible = true;
        AnimateOpacity(ImmersiveTopBar, from: 0, to: 1);
        AnimateOpacity(ImmersiveBottomBar, from: 0, to: 1);
    }

    /// <summary>隐藏上/下浮条（160ms 淡出；完成后关闭命中，避免透明浮条拦截正文点击）。</summary>
    private void HideImmersiveBars()
    {
        _immersiveBarTimer.Stop();
        if (!_immersiveBarsShown)
        {
            return;
        }
        _immersiveBarsShown = false;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, ImmersiveFadeTime);
        fade.Completed += (_, _) =>
        {
            if (!_immersiveBarsShown)
            {
                ImmersiveTopBar.IsHitTestVisible = false;
                ImmersiveBottomBar.IsHitTestVisible = false;
            }
        };
        ImmersiveTopBar.BeginAnimation(OpacityProperty, fade);
        ImmersiveBottomBar.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>编辑器输入活动（打字/光标移动）：沉浸中即视为"有输入"，唤回浮条并重置淡出计时。</summary>
    private void OnImmersiveActivity()
    {
        if (ImmersivePopup.IsOpen)
        {
            ShowImmersiveBars();
        }
    }

    /// <summary>覆盖层内鼠标移动：同输入语义，重置浮条淡出计时。</summary>
    private void OnImmersiveRootMouseMove(object sender, MouseEventArgs e)
    {
        OnImmersiveActivity();
    }

    /// <summary>顶部 24px 热区：鼠标进入即唤回顶浮条（任务规格"鼠标上缘 24px 热区唤回"）。</summary>
    private void OnImmersiveHotZoneEnter(object sender, MouseEventArgs e)
    {
        if (ImmersivePopup.IsOpen)
        {
            ShowImmersiveBars();
        }
    }

    // ============ 沉浸编排公共小件 ============

    /// <summary>淡入淡出时长：引用设计令牌 AnimDurationMedium（160ms，AD-071 动画档）；缺资源时回退同值。</summary>
    private System.TimeSpan ImmersiveFadeTime
    {
        get
        {
            var token = TryFindResource("AnimDurationMedium") as Duration?;
            return token?.TimeSpan ?? System.TimeSpan.FromMilliseconds(160);
        }
    }

    /// <summary>对元素做 160ms 级 Opacity 过渡（进场/浮条唤起共用；时长取 AnimDurationMedium 令牌）。</summary>
    private void AnimateOpacity(UIElement target, double from, double to)
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(from, to, ImmersiveFadeTime);
        target.BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>按 ARGB 整数构造冻结纯色画刷（沉浸纸色专用；色值登记于 EnterImmersiveVisual 注释）。</summary>
    private static SolidColorBrush MakeSolidBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF)));
        brush.Freeze();
        return brush;
    }

    /// <summary>素材抽屉结果行双击 → 委托 VM 的 InsertDrawerSelectionCommand（视图编排：把"双击"手势转成命令，
    /// 业务校验与插入在 VM；无选中项时 VM 自行 Toast 提示）。</summary>
    private void OnDrawerResultsDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is WritingDeskViewModel vm && vm.InsertDrawerSelectionCommand.CanExecute(null))
        {
            vm.InsertDrawerSelectionCommand.Execute(null);
        }
    }

    // ============ 卷章树拖拽排序手势（Modules/01 §3.2 拖动排序；排序业务在 VM） ============

    /// <summary>树行按下：记录锚点（可管理节点才允许发起拖拽；展开箭头区不记）。</summary>
    private void OnTreeItemPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragAnchor = null;
        if (sender is not TreeViewItem item || e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        if (item.DataContext is not ChapterTreeNodeViewModel node || !node.CanManage)
        {
            return; // 虚拟分组/异常节点不可拖
        }
        if (IsInsideExpander(e.OriginalSource as DependencyObject))
        {
            return; // 展开箭头：留给折叠切换，不发起拖拽
        }
        _dragAnchor = e.GetPosition(ChapterTree);
    }

    /// <summary>树行移动：超过系统拖拽阈值 → 发起 DoDragDrop（拖拽光标反馈由 DragOver 的 Effects 决定）。</summary>
    private void OnTreeItemMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragAnchor is not { } anchor)
        {
            return;
        }
        var delta = e.GetPosition(ChapterTree) - anchor;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return; // 阈值内：视为点击/选择，不发起拖拽
        }
        if (sender is not TreeViewItem item || item.DataContext is not ChapterTreeNodeViewModel node || !node.CanManage)
        {
            return;
        }
        if (DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        _dragAnchor = null; // 只发起一次
        vm.PrepareNodeDrag(node);
        try
        {
            // 阻塞式拖放循环；成功落定由 Drop 处理，Esc/落空在返回后统一清态回弹
            DragDrop.DoDragDrop(item, new DataObject(typeof(ChapterTreeNodeViewModel).FullName ?? "MojingTreeNode", node), DragDropEffects.Move);
        }
        finally
        {
            vm.FinishNodeDrag();
        }
    }

    /// <summary>树行悬停：计算行内落点比例（行高取模板 Row 实际高度，不含子级）并转发 VM 判定。</summary>
    private void OnTreeItemDragOver(object sender, DragEventArgs e)
    {
        if (sender is not TreeViewItem item || item.DataContext is not ChapterTreeNodeViewModel target)
        {
            return;
        }
        if (DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        var row = item.Template?.FindName("Row", item) as Border;
        var height = row?.ActualHeight ?? item.ActualHeight;
        IInputElement relative = (IInputElement?)row ?? item;
        var ratio = height > 0 ? Math.Clamp(e.GetPosition(relative).Y / height, 0, 1) : 0.5;
        vm.HandleNodeDragOver(target, ratio, e);
        e.Handled = true;
    }

    /// <summary>树行离开：清该行指示（换目标时由 VM 维护旧目标）。</summary>
    private void OnTreeItemDragLeave(object sender, DragEventArgs e)
    {
        if (sender is TreeViewItem item && item.DataContext is ChapterTreeNodeViewModel target &&
            DataContext is WritingDeskViewModel vm)
        {
            vm.ClearNodeDropTarget(target);
        }
    }

    /// <summary>树行落定：执行移动（含跨卷"移动到"，失败 Toast + 重载回弹）。</summary>
    private void OnTreeItemDrop(object sender, DragEventArgs e)
    {
        if (sender is TreeViewItem item && item.DataContext is ChapterTreeNodeViewModel target &&
            DataContext is WritingDeskViewModel vm)
        {
            _ = vm.HandleNodeDropAsync(target, e); // 异步提交；指示清理在 VM finally 内
        }
        e.Handled = true;
    }

    /// <summary>树空白区悬停：无目标节点，一律禁放（光标反馈禁放）。</summary>
    private void OnTreeBackgroundDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>树空白区落定：仅清态回弹，不产生移动。</summary>
    private void OnTreeBackgroundDrop(object sender, DragEventArgs e)
    {
        (DataContext as WritingDeskViewModel)?.FinishNodeDrag();
        e.Handled = true;
    }

    /// <summary>判断命中点是否位于行首展开箭头（折叠切换语义优先于拖拽）。</summary>
    private static bool IsInsideExpander(DependencyObject? source)
    {
        while (source is not null and not TreeViewItem)
        {
            if (source is ToggleButton)
            {
                return true;
            }
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    // ============ 左栏分隔条拖宽手势（宽度范围与持久化在 VM：230~280，写 ui.left_width） ============

    /// <summary>左栏分隔条按下：捕获鼠标并记录拖宽锚点。</summary>
    private void OnLeftSplitterMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border splitter || DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        _isLeftSplitterDragging = true;
        splitter.CaptureMouse();
        vm.BeginLeftPanelResize(e.GetPosition(this).X);
        e.Handled = true;
    }

    /// <summary>左栏分隔条拖动：实时更新左栏宽度（不落库，释放时统一写）。</summary>
    private void OnLeftSplitterMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isLeftSplitterDragging || e.LeftButton != MouseButtonState.Pressed || DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        vm.DragLeftPanelResize(e.GetPosition(this).X);
        e.Handled = true;
    }

    /// <summary>左栏分隔条释放/移出：结束拖宽并写入 ui.left_width。</summary>
    private void OnLeftSplitterMouseUp(object sender, MouseEventArgs e)
    {
        if (!_isLeftSplitterDragging)
        {
            return;
        }
        _isLeftSplitterDragging = false;
        if (sender is Border splitter)
        {
            splitter.ReleaseMouseCapture();
        }
        (DataContext as WritingDeskViewModel)?.EndLeftPanelResize();
        e.Handled = true;
    }

    // ============ 右栏分隔条拖宽手势（宽度范围与持久化在 VM：300~340，写 ui.right_width） ============

    /// <summary>分隔条按下：捕获鼠标并记录拖宽锚点。</summary>
    private void OnRightSplitterMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border splitter || DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        _isRightSplitterDragging = true;
        splitter.CaptureMouse();
        vm.BeginRightPanelResize(e.GetPosition(this).X);
        e.Handled = true;
    }

    /// <summary>分隔条拖动：实时更新右栏宽度（不落库，释放时统一写）。</summary>
    private void OnRightSplitterMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isRightSplitterDragging || e.LeftButton != MouseButtonState.Pressed || DataContext is not WritingDeskViewModel vm)
        {
            return;
        }
        vm.DragRightPanelResize(e.GetPosition(this).X);
        e.Handled = true;
    }

    /// <summary>分隔条释放/移出：结束拖宽并写入 ui.right_width。</summary>
    private void OnRightSplitterMouseUp(object sender, MouseEventArgs e)
    {
        if (!_isRightSplitterDragging)
        {
            return;
        }
        _isRightSplitterDragging = false;
        if (sender is Border splitter)
        {
            splitter.ReleaseMouseCapture();
        }
        (DataContext as WritingDeskViewModel)?.EndRightPanelResize();
        e.Handled = true;
    }
}
