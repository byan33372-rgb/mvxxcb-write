using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Document;

namespace Mojing.App.Controls;

/// <summary>
/// 正文编辑器封装控件（所属 Mojing.App/Controls，A03 编辑器视图件，M2 写作台中央编辑器）。
/// 职责：包装 AvalonEdit TextEditor，向 MVVM 层暴露正文/光标/选区/IME 状态的依赖属性绑定面；
/// 渲染规格（Display 模式、折行、禁超链接）、IME 组合冻结、打字机滚动、跳转定位属纯视图行为，收敛在本控件。
/// 边界：不含任何业务规则——保存/字数统计/批注/查找替换的业务编排全部在 WritingDeskViewModel。
/// </summary>
public partial class NovelTextEditor : UserControl
{
    // ============ 依赖属性定义（对外唯一绑定面） ============

    /// <summary>正文全文（双向：VM 改 → 文档整体替换；编辑器改 → 回写 VM）。</summary>
    public static readonly DependencyProperty BodyTextProperty = DependencyProperty.Register(
        nameof(BodyText), typeof(string), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBodyTextChanged));

    /// <summary>光标字符偏移（UTF-16 char 索引 0 基，AD-007 口径；双向同步）。</summary>
    public static readonly DependencyProperty CaretOffsetProperty = DependencyProperty.Register(
        nameof(CaretOffset), typeof(int), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnCaretOffsetChanged));

    /// <summary>选区起点偏移（双向同步）。</summary>
    public static readonly DependencyProperty SelectionStartProperty = DependencyProperty.Register(
        nameof(SelectionStart), typeof(int), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectionStartChanged));

    /// <summary>选区长度（双向同步）。</summary>
    public static readonly DependencyProperty SelectionLengthProperty = DependencyProperty.Register(
        nameof(SelectionLength), typeof(int), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectionLengthChanged));

    /// <summary>光标所在行号（1 基，只读回读，状态栏"行:列"展示用）。</summary>
    public static readonly DependencyProperty CaretLineProperty = DependencyProperty.Register(
        nameof(CaretLine), typeof(int), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>光标所在列号（1 基，只读回读）。</summary>
    public static readonly DependencyProperty CaretColumnProperty = DependencyProperty.Register(
        nameof(CaretColumn), typeof(int), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>IME 是否处于组合中（输入法正在拼字；组合期间 VM 冻结字数快照回读，Modules/01 §10 性能红线）。</summary>
    public static readonly DependencyProperty IsComposingProperty = DependencyProperty.Register(
        nameof(IsComposing), typeof(bool), typeof(NovelTextEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>打字机滚动开关（沉浸模式开启：光标行保持视口中线）。</summary>
    public static readonly DependencyProperty TypewriterScrollProperty = DependencyProperty.Register(
        nameof(TypewriterScroll), typeof(bool), typeof(NovelTextEditor), new PropertyMetadata(false));

    /// <summary>编辑器只读（章节状态 Locked 时禁改）。</summary>
    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(
        nameof(IsReadOnly), typeof(bool), typeof(NovelTextEditor), new PropertyMetadata(false));

    /// <summary>正文字号 px（UI/UX 重构·写作台批次定稿默认 18px；设置页 editor.fontSize 可覆盖，Modules/01 §4.2）。</summary>
    public static readonly DependencyProperty EditorFontSizeProperty = DependencyProperty.Register(
        nameof(EditorFontSize), typeof(double), typeof(NovelTextEditor),
        new PropertyMetadata(18.0, OnEditorFontSizeChanged));

    /// <summary>正文行距倍率（设置页 editor.lineSpacing 消费点；行高 = 字号 × 行距，默认 1.8，Modules/01 §4.1）。</summary>
    public static readonly DependencyProperty EditorLineSpacingProperty = DependencyProperty.Register(
        nameof(EditorLineSpacing), typeof(double), typeof(NovelTextEditor),
        new PropertyMetadata(1.8, OnEditorLineSpacingChanged));

    /// <summary>正文页宽 px（设置页 editor.pageWidth 消费点；应用于控件自身 Width，页宽居中由外部容器对齐完成——
    /// 禁止 RenderTransform 缩放整版心。默认/上限 780px = 写作台批次"最大阅读宽 780"规格，Modules/01 §4.1）。</summary>
    public static readonly DependencyProperty PageWidthProperty = DependencyProperty.Register(
        nameof(PageWidth), typeof(double), typeof(NovelTextEditor),
        new PropertyMetadata(780.0, OnPageWidthChanged));

    /// <summary>正文字体族（设置页 editor.fontFamily 消费点；按名回退链写法与 DesignTokens 一致，UX/02 §6）。</summary>
    public static readonly DependencyProperty EditorFontFamilyProperty = DependencyProperty.Register(
        nameof(EditorFontFamily), typeof(string), typeof(NovelTextEditor),
        new PropertyMetadata(null, OnEditorFontFamilyChanged));

    /// <summary>跳转目标偏移（配合 ScrollTargetToken 实现"跳到指定偏移并滚动"）。</summary>
    public static readonly DependencyProperty ScrollTargetOffsetProperty = DependencyProperty.Register(
        nameof(ScrollTargetOffset), typeof(int), typeof(NovelTextEditor), new PropertyMetadata(0));

    /// <summary>跳转请求令牌：每次自增触发一次滚动（同一偏移重复跳转也能生效）。</summary>
    public static readonly DependencyProperty ScrollTargetTokenProperty = DependencyProperty.Register(
        nameof(ScrollTargetToken), typeof(int), typeof(NovelTextEditor),
        new PropertyMetadata(0, OnScrollTargetTokenChanged));

    /// <summary>正文全文（见 BodyTextProperty）。</summary>
    public string BodyText
    {
        get => (string)GetValue(BodyTextProperty);
        set => SetValue(BodyTextProperty, value);
    }

    /// <summary>光标字符偏移（见 CaretOffsetProperty）。</summary>
    public int CaretOffset
    {
        get => (int)GetValue(CaretOffsetProperty);
        set => SetValue(CaretOffsetProperty, value);
    }

    /// <summary>选区起点偏移（见 SelectionStartProperty）。</summary>
    public int SelectionStart
    {
        get => (int)GetValue(SelectionStartProperty);
        set => SetValue(SelectionStartProperty, value);
    }

    /// <summary>选区长度（见 SelectionLengthProperty）。</summary>
    public int SelectionLength
    {
        get => (int)GetValue(SelectionLengthProperty);
        set => SetValue(SelectionLengthProperty, value);
    }

    /// <summary>光标所在行号（1 基）。</summary>
    public int CaretLine
    {
        get => (int)GetValue(CaretLineProperty);
        set => SetValue(CaretLineProperty, value);
    }

    /// <summary>光标所在列号（1 基）。</summary>
    public int CaretColumn
    {
        get => (int)GetValue(CaretColumnProperty);
        set => SetValue(CaretColumnProperty, value);
    }

    /// <summary>IME 是否处于组合中。</summary>
    public bool IsComposing
    {
        get => (bool)GetValue(IsComposingProperty);
        set => SetValue(IsComposingProperty, value);
    }

    /// <summary>打字机滚动开关。</summary>
    public bool TypewriterScroll
    {
        get => (bool)GetValue(TypewriterScrollProperty);
        set => SetValue(TypewriterScrollProperty, value);
    }

    /// <summary>编辑器只读。</summary>
    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    /// <summary>正文字号 px。</summary>
    public double EditorFontSize
    {
        get => (double)GetValue(EditorFontSizeProperty);
        set => SetValue(EditorFontSizeProperty, value);
    }

    /// <summary>正文行距倍率（行高 = 字号 × 行距；见 EditorLineSpacingProperty）。</summary>
    public double EditorLineSpacing
    {
        get => (double)GetValue(EditorLineSpacingProperty);
        set => SetValue(EditorLineSpacingProperty, value);
    }

    /// <summary>正文页宽 px（应用于控件自身 Width，页宽居中由外部布局对齐）。</summary>
    public double PageWidth
    {
        get => (double)GetValue(PageWidthProperty);
        set => SetValue(PageWidthProperty, value);
    }

    /// <summary>正文字体族（WPF FontFamily 回退链字符串；null/空 = 保留 XAML 默认衬线链）。</summary>
    public string? EditorFontFamily
    {
        get => (string?)GetValue(EditorFontFamilyProperty);
        set => SetValue(EditorFontFamilyProperty, value);
    }

    /// <summary>跳转目标偏移。</summary>
    public int ScrollTargetOffset
    {
        get => (int)GetValue(ScrollTargetOffsetProperty);
        set => SetValue(ScrollTargetOffsetProperty, value);
    }

    /// <summary>跳转请求令牌（自增触发）。</summary>
    public int ScrollTargetToken
    {
        get => (int)GetValue(ScrollTargetTokenProperty);
        set => SetValue(ScrollTargetTokenProperty, value);
    }

    // ============ 同步护栏（防 DP ↔ 文档 相互回写形成死循环） ============

    private bool _syncingFromDocument; // 编辑器→DP 回写中（DP 变更处理直接跳过）
    private bool _applyingBody;        // DP→文档整体替换中
    private bool _applyingSelection;   // DP→编辑器选区设置中

    /// <summary>构造：完成渲染规格与事件接线（渲染参数属视图行为，允许在 code-behind）。</summary>
    public NovelTextEditor()
    {
        InitializeComponent();

        // 禁用超链接/邮箱解析（Modules/01 §4.1 无装饰原则：正文不做链接着色与点击）
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        // 光标色随正文墨色；选区底色 = 主操作色 35% 叠加（UI/UX 重构·写作台批次规格"选区用主操作色 35% 叠加"，
        // 取代此前令牌 EditorSelectionBrush 的 22% 叠加值——令牌库回归 35% 后可换回直接引用）。
        // 以 alpha 通道实现叠加：跟随浅/深主题的 AccentBrush 取值自动换算，无需另派生合成色。
        Editor.TextArea.Caret.CaretBrush = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        Editor.TextArea.SelectionBrush = BuildSelectionBrush();
        Editor.Document = new TextDocument(string.Empty); // 初始空文档；章节装载走 BodyText 整体替换

        // 初始外观：页宽由 MeasureOverride 计算（批次 5：改为“min(PageWidth, 可用宽度)”响应式，
        // 修复窗口较窄时固定 780 DIP 超出中间栏、正文左右被裁切的问题）
        ApplyLineSpacing();

        // 编辑器 → 依赖属性：文本/光标/选区三条回读通道
        Editor.TextChanged += OnEditorTextChanged;
        Editor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
        Editor.TextArea.SelectionChanged += OnTextAreaSelectionChanged;

        // IME 组合监测（输入法拼字期间冻结字数快照回读，Modules/01 §10 性能红线）：
        // 组合开始/更新经 TextCompositionManager 附加事件；组合结束以 TextInput（提交文本到达）判定，
        // AvalonEdit 的类处理器会将该事件标记为已处理，因此必须 handledEventsToo:true 才能收到。
        TextCompositionManager.AddTextInputStartHandler(Editor.TextArea, OnCompositionStarted);
        TextCompositionManager.AddTextInputUpdateHandler(Editor.TextArea, OnCompositionUpdated);
        Editor.TextArea.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(OnCompositionCommitted), handledEventsToo: true);
        // 焦点丢失兜底：组合被强制取消（如点击别处）时解除冻结，避免字数回读永久停摆
        Editor.TextArea.LostKeyboardFocus += OnTextAreaLostFocus;
    }

    // ============ 编辑器事件 → 依赖属性回读 ============

    /// <summary>文档文本变化 → 回写 BodyText（护栏期内不回写，避免循环）。</summary>
    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_applyingBody)
        {
            return;
        }
        _syncingFromDocument = true;
        try
        {
            SetCurrentValue(BodyTextProperty, Editor.Document.Text);
        }
        finally
        {
            _syncingFromDocument = false;
        }
    }

    /// <summary>光标移动 → 回写偏移与行:列；打字机滚动开启时把光标行滚到视口中线。</summary>
    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        var caret = Editor.TextArea.Caret;
        var location = Editor.Document.GetLocation(caret.Offset); // 行列换算以文档为权威
        SetCurrentValue(CaretOffsetProperty, caret.Offset);
        SetCurrentValue(CaretLineProperty, location.Line);
        SetCurrentValue(CaretColumnProperty, location.Column);

        if (TypewriterScroll)
        {
            Editor.ScrollTo(location.Line, location.Column); // 打字机滚动：光标行保持视口中线（Modules/01 §6）
        }
    }

    /// <summary>选区变化 → 回写起点与长度。</summary>
    private void OnTextAreaSelectionChanged(object? sender, EventArgs e)
    {
        if (_applyingSelection)
        {
            return;
        }
        SetCurrentValue(SelectionStartProperty, Editor.SelectionStart);
        SetCurrentValue(SelectionLengthProperty, Editor.SelectionLength);
    }

    /// <summary>IME 组合开始：置组合标记（VM 据此冻结字数/锚点回读）。</summary>
    private void OnCompositionStarted(object? sender, TextCompositionEventArgs e)
        => SetCurrentValue(IsComposingProperty, true);

    /// <summary>IME 组合更新：维持标记。</summary>
    private void OnCompositionUpdated(object? sender, TextCompositionEventArgs e)
        => SetCurrentValue(IsComposingProperty, true);

    /// <summary>IME 组合提交（TextInput 到达）：解除冻结（正常输入同样会触发，标志本就为 false 无副作用）。</summary>
    private void OnCompositionCommitted(object? sender, TextCompositionEventArgs e)
        => SetCurrentValue(IsComposingProperty, false);

    /// <summary>编辑器焦点丢失：解除组合冻结（兜底组合被取消的场景）。</summary>
    private void OnTextAreaLostFocus(object? sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        => SetCurrentValue(IsComposingProperty, false);

    // ============ 依赖属性变更 → 应用到编辑器 ============

    /// <summary>BodyText 外部变更 → 文档整体替换（单次 Replace = 单一撤销单元，"全部替换"语义依赖此点）。</summary>
    private static void OnBodyTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NovelTextEditor)d;
        if (control._syncingFromDocument || control._applyingBody)
        {
            return; // 编辑器自身引发的回读，不再倒灌文档
        }
        control.ApplyBodyText(e.NewValue as string);
    }

    /// <summary>执行正文整体替换：内容一致时跳过（保留撤销栈与光标）。</summary>
    private void ApplyBodyText(string? text)
    {
        var target = text ?? string.Empty;
        if (string.Equals(Editor.Document.Text, target, StringComparison.Ordinal))
        {
            return; // 内容相同不重建文档（Modules/01 §7：避免无谓的全量替换）
        }
        _applyingBody = true;
        try
        {
            Editor.Document.Text = target; // 整体替换为单一 Replace 调用（单一撤销单元）
            // 光标钳制到新文档末尾，避免越界异常
            Editor.CaretOffset = Math.Min(Editor.CaretOffset, Editor.Document.TextLength);
        }
        finally
        {
            _applyingBody = false;
        }
    }

    /// <summary>CaretOffset 外部变更 → 移动光标（护栏期内跳过）。</summary>
    private static void OnCaretOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NovelTextEditor)d;
        if (control._applyingBody || control._syncingFromDocument)
        {
            return;
        }
        var offset = Math.Clamp((int)e.NewValue, 0, control.Editor.Document.TextLength);
        if (control.Editor.TextArea.Caret.Offset != offset)
        {
            control.Editor.CaretOffset = offset; // 移动光标（PositionChanged 会把行:列回读）
        }
    }

    /// <summary>SelectionStart 外部变更 → 应用选区。</summary>
    private static void OnSelectionStartChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ApplySelection((NovelTextEditor)d);

    /// <summary>SelectionLength 外部变更 → 应用选区。</summary>
    private static void OnSelectionLengthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ApplySelection((NovelTextEditor)d);

    /// <summary>把 SelectionStart/SelectionLength 两个 DP 合并应用到编辑器选区。</summary>
    private static void ApplySelection(NovelTextEditor control)
    {
        if (control._applyingBody || control._syncingFromDocument || control._applyingSelection)
        {
            return;
        }
        var start = Math.Clamp(control.SelectionStart, 0, control.Editor.Document.TextLength);
        var length = Math.Clamp(control.SelectionLength, 0, control.Editor.Document.TextLength - start);
        if (control.Editor.SelectionStart == start && control.Editor.SelectionLength == length)
        {
            return; // 目标选区与当前一致，跳过（避免循环触发）
        }
        control._applyingSelection = true;
        try
        {
            control.Editor.Select(start, length);
        }
        finally
        {
            control._applyingSelection = false;
        }
    }

    /// <summary>跳转令牌变更 → 滚动到 ScrollTargetOffset（批注卡片跳转用；滚动 + 光标落位）。</summary>
    private static void OnScrollTargetTokenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NovelTextEditor)d;
        var offset = Math.Clamp(control.ScrollTargetOffset, 0, control.Editor.Document.TextLength);
        var location = control.Editor.Document.GetLocation(offset);
        control.Editor.ScrollTo(location.Line, location.Column); // 滚动使目标行可见
        control.Editor.CaretOffset = offset;                     // 光标落位，保证后续输入位置正确
    }

    // ============ 编辑器外观偏好应用（软件设置 editor.* 的消费端，Modules/01 §4.1/§4.2） ============

    /// <summary>字号变更 → 行距换算联动（行高 = 字号 × 行距，两参共同决定）。</summary>
    private static void OnEditorFontSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NovelTextEditor)d).ApplyLineSpacing();

    /// <summary>行距倍率变更 → 重新换算行高。</summary>
    private static void OnEditorLineSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NovelTextEditor)d).ApplyLineSpacing();

    /// <summary>页宽变更 → 重新测量（响应式宽度由 MeasureOverride 计算，外层 HorizontalAlignment=Center 居中）。</summary>
    private static void OnPageWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NovelTextEditor)d).InvalidateMeasure();

    /// <summary>
    /// 响应式版心（批次 5，B5 后续修复）：内部 TextEditor 宽度 = min(PageWidth, 可用宽度)，上限仍为 780。
    /// 原因：此前直接 Width=PageWidth，窗口 1280 + 右侧 300 面板时中间栏不足 780 DIP，
    /// 固定宽度导致正文左右两侧被裁切（截图 32 首字缺失实证）。
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var pageWidth = Math.Clamp(PageWidth, 320, 780);
        var width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? pageWidth
            : Math.Min(pageWidth, availableSize.Width);
        Editor.Width = width; // 内层编辑器受约束；外层 UserControl 以 DesiredSize 居中
        return base.MeasureOverride(availableSize);
    }

    /// <summary>
    /// 构造正文选区底色：主操作色（AccentBrush）35% alpha 叠加于纸面之上。
    /// alpha 合成 = 与下方纸色直接混色，浅/深主题均随令牌 AccentBrush 自适应；冻结后挂到 TextArea。
    /// </summary>
    private System.Windows.Media.Brush BuildSelectionBrush()
    {
        var accent = ((System.Windows.Media.SolidColorBrush)FindResource("AccentBrush")).Color;
        var brush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb((byte)Math.Round(0.35 * 255), accent.R, accent.G, accent.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>字体族变更 → 应用到编辑器（空值保留 XAML 默认衬线回退链）。</summary>
    private static void OnEditorFontFamilyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NovelTextEditor)d;
        if (string.IsNullOrWhiteSpace(control.EditorFontFamily))
        {
            return; // 空/未设置：保留默认（XAML 内 FontFamily="{StaticResource FontSerif}"）
        }
        try
        {
            control.Editor.FontFamily = new System.Windows.Media.FontFamily(control.EditorFontFamily);
        }
        catch (System.ArgumentException)
        {
            // 非法族名：WPF FontFamily 构造按名回退一般不抛；防御性保留原值（UX/02 §6 未安装字体静默回退精神）
        }
    }

    /// <summary>
    /// 应用行距偏好（editor.lineSpacing）。
    /// 批次 5（B5 收口）：AvalonEdit 6.3 的 TextView.DefaultLineHeight 为公开只读、非公开可写
    /// （内部用于字体度量缓存）。此处经反射调用其非公开 setter，把行高设为 字号 × 行距，
    /// 随后 Redraw 强制重算可视行——当前版本唯一不改编辑器源码即可生效的行距落点。
    /// 防御：反射失败/属性改名时静默回退字体度量行高（Debug 留痕），不影响正文编辑与保存。
    /// </summary>
    private void ApplyLineSpacing()
    {
        var spacing = EditorLineSpacing;
        if (double.IsNaN(spacing) || spacing <= 0)
        {
            return; // 非法倍率：保留默认字体度量行高
        }

        var target = Math.Round(EditorFontSize * spacing, 1);
        try
        {
            var prop = typeof(ICSharpCode.AvalonEdit.Rendering.TextView).GetProperty(
                "DefaultLineHeight",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var setter = prop?.GetSetMethod(nonPublic: true);
            if (setter is not null)
            {
                var view = Editor.TextArea.TextView;
                setter.Invoke(view, new object[] { target });
                view.Redraw(); // 行高变化后强制重算可视行（否则滚动/插入符位置沿用旧缓存）
                return;
            }
        }
        catch (Exception ex)
        {
            // 反射路径失效：保留字体度量行高（不抛给 UI，不影响编辑）
            System.Diagnostics.Debug.WriteLine($"行距落渲染失败（已回退字体度量）：{ex.Message}");
            return;
        }
        System.Diagnostics.Debug.WriteLine($"行距属性不可写（AvalonEdit 版本变化）：{spacing:F2} 倍未生效");
    }

}
