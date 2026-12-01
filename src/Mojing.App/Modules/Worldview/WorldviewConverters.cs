using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 画刷资源键 → 画刷转换器（所属 Mojing.App/Modules/Worldview，Agent06 M4 视图层基础件）：
/// VM 只暴露画刷资源键字符串（禁止私定色值），经本转换器查应用级设计令牌画刷；查不到退次级文字色（不出未登记色）。
/// </summary>
public sealed class BrushKeyToBrushConverter : IValueConverter
{
    /// <summary>资源键（如 "AccentBrush"）→ 应用级画刷；未命中回退 TextSecondaryBrush。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value as string is string key ? Application.Current.TryFindResource(key) as Brush : null)
           ?? Application.Current.TryFindResource("TextSecondaryBrush") as Brush
           ?? Brushes.Gray;

    /// <summary>不支持反向转换（单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("BrushKeyToBrushConverter 不支持双向绑定。");
}

/// <summary>
/// 词条类型值 → 中文显示名转换器（下拉/徽标直接绑定 EntryDto.Type 时使用）。
/// </summary>
public sealed class EntryTypeTextConverter : IValueConverter
{
    /// <summary>类型枚举名（如 "Character"）→ 中文（如 "人物"）。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => WorldviewTexts.TypeText(value as string ?? "");

    /// <summary>不支持反向转换（单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("EntryTypeTextConverter 不支持双向绑定。");
}
