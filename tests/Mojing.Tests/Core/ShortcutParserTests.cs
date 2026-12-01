using Mojing.Core;
using Xunit;

namespace Mojing.Tests.Core;

/// <summary>
/// 快捷键组合串解析器用例（v0.6.3 P2-2 快捷键可配置；Quality 计划 TC-SC01）。
/// 覆盖：默认组合往返 / 修饰键顺序无关与规范化 / 大小写与别名 / F 键与命名键 /
/// 仅 Shift 拒绝 / 未知词整串拒绝 / 空值与单段拒绝 / 数字与字母边界。
/// 纯字符串零 IO：直接驱动 <see cref="ShortcutParser"/>（Mojing.Core，不依赖 WPF）。
/// </summary>
public sealed class ShortcutParserTests
{
    // ============ 合法组合 ============

    /// <summary>TC-SC01-A：默认组合 "Ctrl+Shift+F" 往返一致（Format(TryParse) 幂等）。</summary>
    [Fact]
    public void DefaultCombo_RoundTrips()
    {
        var combo = ShortcutParser.TryParse("Ctrl+Shift+F");
        Assert.NotNull(combo);
        Assert.True(combo.Ctrl);
        Assert.False(combo.Alt);
        Assert.True(combo.Shift);
        Assert.False(combo.Win);
        Assert.Equal("F", combo.Key);
        Assert.Equal("Ctrl+Shift+F", combo.ToDisplayString());
    }

    /// <summary>TC-SC01-B：修饰键顺序无关，规范化统一为 Ctrl→Alt→Shift→Win→主键。</summary>
    [Theory]
    [InlineData("Shift+Ctrl+F", "Ctrl+Shift+F")]
    [InlineData("F+Ctrl+Shift", "Ctrl+Shift+F")]
    [InlineData("alt+g+Ctrl", "Ctrl+Alt+G")]
    public void ModifierOrder_Normalized(string raw, string expected)
    {
        Assert.Equal(expected, ShortcutParser.Format(raw));
    }

    /// <summary>TC-SC01-C：大小写不敏感与 Control 别名。</summary>
    [Theory]
    [InlineData("control+shift+f", "Ctrl+Shift+F")]
    [InlineData("CTRL+ALT+G", "Ctrl+Alt+G")]
    [InlineData("Ctrl+Shift+f", "Ctrl+Shift+F")] // 主键字母统一大写
    public void CaseAndAliases_Normalized(string raw, string expected)
    {
        Assert.Equal(expected, ShortcutParser.Format(raw));
    }

    /// <summary>TC-SC01-D：F 功能键 F1–F24 与数字主键。</summary>
    [Theory]
    [InlineData("Alt+F3", "Alt+F3")]
    [InlineData("Ctrl+F24", "Ctrl+F24")]
    [InlineData("Ctrl+Alt+5", "Ctrl+Alt+5")]
    public void FunctionAndDigitKeys_Parse(string raw, string expected)
    {
        Assert.Equal(expected, ShortcutParser.Format(raw));
    }

    /// <summary>TC-SC01-E：命名键与别名归一（Space/Enter/Escape/箭头）。</summary>
    [Theory]
    [InlineData("Ctrl+Space", "Ctrl+Space")]
    [InlineData("Ctrl+Return", "Ctrl+Enter")]   // Return → Enter
    [InlineData("Alt+Esc", "Alt+Escape")]       // Esc → Escape
    [InlineData("Ctrl+Alt+ArrowUp", "Ctrl+Alt+Up")]
    public void NamedKeys_Normalized(string raw, string expected)
    {
        Assert.Equal(expected, ShortcutParser.Format(raw));
    }

    /// <summary>TC-SC01-F：Win/Meta/Cmd 皆视为徽标键（至少一个非 Shift 修饰键）。</summary>
    [Fact]
    public void WinAlias_Parses()
    {
        var combo = ShortcutParser.TryParse("Meta+K");
        Assert.NotNull(combo);
        Assert.True(combo.Win);
        Assert.Equal("Win+K", combo.ToDisplayString());
    }

    // ============ 非法组合（返回 null，调用方回退默认） ============

    /// <summary>TC-SC01-G：仅 Shift（与打字冲突）拒绝。</summary>
    [Theory]
    [InlineData("Shift+F")]
    [InlineData("Shift+A")]
    public void ShiftOnly_Rejected(string raw)
    {
        Assert.Null(ShortcutParser.TryParse(raw));
    }

    /// <summary>TC-SC01-H：未知词整串拒绝（修饰键区与主键区皆然）。</summary>
    [Theory]
    [InlineData("Ctrl+Shift+")]      // 主键缺失
    [InlineData("Ctrl+F25")]         // F 键越界（F1–F24 之外）
    [InlineData("Ctrl+Foo")]         // 主键不可识别
    [InlineData("Hyper+F")]          // 修饰键区未知词
    [InlineData("Ctrl+Shift+F1+G")]  // 修饰键区出现主键词
    public void UnknownTokens_Rejected(string raw)
    {
        Assert.Null(ShortcutParser.TryParse(raw));
    }

    /// <summary>TC-SC01-I：空值与单段拒绝（null/空白/仅主键）。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("F")]
    [InlineData("Ctrl")]
    public void EmptyOrSingle_Rejected(string? raw)
    {
        Assert.Null(ShortcutParser.TryParse(raw));
    }

    // ============ Format 边界 ============

    /// <summary>TC-SC01-J：Format 对非法输入返回 null（TryParse 语义一致，展示层统一回退默认组合）。</summary>
    [Fact]
    public void Format_Invalid_ReturnsNull()
    {
        Assert.Null(ShortcutParser.Format("Shift+F"));
        Assert.Null(ShortcutParser.Format(null));
    }
}
