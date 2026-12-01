using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Mojing.App.Converters;

/// <summary>
/// 通用字符串可见性转换器（所属 Mojing.App/Converters，视图层基础件）。
/// 职责：把"文本是否为空"翻译为可见性，用于错误提示显隐与输入框水印显隐。
/// </summary>
public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    /// <summary>非空/非 null → Visible；空串或 null → Collapsed。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("StringNotEmptyToVisibilityConverter 不支持双向绑定。");
}

/// <summary>空字符串/null → Visible（水印场景）；非空 → Collapsed。与上一转换器互为反相。</summary>
public sealed class StringEmptyToVisibilityConverter : IValueConverter
{
    /// <summary>空串或 null → Visible；非空 → Collapsed。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => string.IsNullOrEmpty(value as string) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("StringEmptyToVisibilityConverter 不支持双向绑定。");
}

/// <summary>
/// 反向布尔可见性转换器（视图层基础件）：true → Collapsed / false → Visible，
/// 用于"开关为真时隐藏"的场景（如卷行隐藏章数字、沉浸模式隐藏面板装饰）。
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    /// <summary>true → Collapsed；false（含 null）→ Visible。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("InverseBoolToVisibilityConverter 不支持双向绑定。");
}

/// <summary>
/// 逆向布尔转换器（Visibility 无关）：true → false / false → true，
/// 用于同一属性派生互斥展示文本（如"展开/折叠"按钮文案）。
/// </summary>
public sealed class InverseBoolConverter : IValueConverter
{
    /// <summary>布尔取反；null 视为 false。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;

    /// <summary>布尔取反（对称）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not true;
}

/// <summary>
/// 计数为零可见性转换器：0（含 null）→ Visible / 非 0 → Collapsed，
/// 用于"列表为空才显示"的空态文案。
/// </summary>
public sealed class CountZeroToVisibilityConverter : IValueConverter
{
    /// <summary>计数为 0 → Visible；非 0 或非数值 → Collapsed。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int count && count > 0 ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("CountZeroToVisibilityConverter 不支持双向绑定。");
}

/// <summary>
/// null → Collapsed 转换器：引用非空 → Visible / 为 null → Collapsed。
/// 用于"选中了对象才显示详情面板"的场景（素材详情等）。
/// </summary>
public sealed class NullToCollapsedVisibilityConverter : IValueConverter
{
    /// <summary>value 非 null → Visible；null → Collapsed。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("NullToCollapsedVisibilityConverter 不支持双向绑定。");
}

/// <summary>
/// null → Visible 转换器：引用为 null → Visible / 非 null → Collapsed（与上一转换器互为反相）。
/// 用于"未选中时显示空态引导"的场景。
/// </summary>
public sealed class NullToVisibleVisibilityConverter : IValueConverter
{
    /// <summary>value 为 null → Visible；非 null → Collapsed。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("NullToVisibleVisibilityConverter 不支持双向绑定。");
}

/// <summary>
/// 相等可见性转换器：value 的文本表示与 ConverterParameter 相等 → Visible，否则 Collapsed。
/// 用于"按索引/枚举值切换页签面板"的场景（素材详情页签、设置页签等），避免引入 TabControl 重样式。
/// </summary>
public sealed class EqualToVisibilityConverter : IValueConverter
{
    /// <summary>value 文本 == parameter → Visible；不等 → Collapsed（value 为 null 视为不匹配）。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
        {
            return Visibility.Collapsed;
        }
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>不支持反向转换（本转换器只服务单向展示绑定）。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("EqualToVisibilityConverter 不支持双向绑定。");
}
