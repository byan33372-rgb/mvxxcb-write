using System.Windows;
using System.Windows.Controls;

namespace Mojing.App.Behaviors;

/// <summary>
/// TextBox 光标/选区同步附加行为。
/// 背景：TextBox.SelectionStart/SelectionLength 是普通 CLR 属性而非依赖属性，
/// XAML 里直接 SelectionStart="{Binding ...}" 会抛 XamlParseException（GUI 验收 D1 实测缺陷）。
/// 本行为通过附加属性 + SelectionChanged 事件实现等价的双向同步，供 XAML 安全绑定。
/// </summary>
public static class TextBoxCaretBehavior
{
    /// <summary>附加属性：光标起点（双向）。</summary>
    public static readonly DependencyProperty SelectionStartProperty =
        DependencyProperty.RegisterAttached(
            "SelectionStart", typeof(int), typeof(TextBoxCaretBehavior),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnStartChanged));

    /// <summary>附加属性：选区长度（双向）。</summary>
    public static readonly DependencyProperty SelectionLengthProperty =
        DependencyProperty.RegisterAttached(
            "SelectionLength", typeof(int), typeof(TextBoxCaretBehavior),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnLengthChanged));

    /// <summary>读取 SelectionStart 附加属性。</summary>
    public static int GetSelectionStart(DependencyObject d) => (int)d.GetValue(SelectionStartProperty);

    /// <summary>设置 SelectionStart 附加属性。</summary>
    public static void SetSelectionStart(DependencyObject d, int v) => d.SetValue(SelectionStartProperty, v);

    /// <summary>读取 SelectionLength 附加属性。</summary>
    public static int GetSelectionLength(DependencyObject d) => (int)d.GetValue(SelectionLengthProperty);

    /// <summary>设置 SelectionLength 附加属性。</summary>
    public static void SetSelectionLength(DependencyObject d, int v) => d.SetValue(SelectionLengthProperty, v);

    /// <summary>VM→UI：光标起点变化时按当前选区长度套用选区；回写收敛依赖 DP 同值不触发。</summary>
    private static void OnStartChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;                            // 仅支持 TextBox，防御性忽略
        var start = (int)e.NewValue;
        var length = GetSelectionLength(box);
        start = Math.Clamp(start, 0, box.Text.Length);               // 越界夹取，防 VM 侧脏值导致异常
        box.Select(start, Math.Clamp(length, 0, box.Text.Length - start));
    }

    /// <summary>VM→UI：选区长度变化时按当前起点套用选区。</summary>
    private static void OnLengthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        var start = Math.Clamp(GetSelectionStart(box), 0, box.Text.Length);
        box.Select(start, Math.Clamp((int)e.NewValue, 0, box.Text.Length - start));
    }

    /// <summary>静态构造器全局挂钩：任何 TextBox 选区变化时，若挂了本行为则把选区回写 VM（UI→VM 方向）。</summary>
    static TextBoxCaretBehavior()
    {
        EventManager.RegisterClassHandler(typeof(TextBox), TextBox.SelectionChangedEvent,
            (RoutedEventHandler)((s, _) =>
            {
                if (s is not TextBox box) return;
                if (box.GetBindingExpression(SelectionStartProperty) is null) return; // 未挂行为的不回写
                box.SetCurrentValue(SelectionStartProperty, box.SelectionStart);
                box.SetCurrentValue(SelectionLengthProperty, box.SelectionLength);
            }));
    }
}
