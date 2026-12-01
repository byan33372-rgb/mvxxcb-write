using System.Globalization;
using System.Windows.Data;

namespace Mojing.App.Converters;

/// <summary>
/// 首字锚点转换器：取标题第一个有效字符作为导航"文字图标"。
/// 背景：Segoe MDL2/Fluent 图标字形在本机应用内渲染为缺字方框（实测，字体文件虽含字形），
/// 故 AD-074 黑白撞色版导航改用"首字锚点"——微软雅黑首字 + 选中左缘白条构成视觉锚点，零字体依赖。
/// </summary>
public sealed class FirstCharConverter : IValueConverter
{
    /// <summary>取字符串首字符；空值返回空串（UIA 观测到 Glyph 为空时退化为纯文字导航）。</summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string s && s.Length > 0 ? s.Substring(0, 1) : string.Empty;

    /// <summary>不支持反向转换。</summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
