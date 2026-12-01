using System.Globalization;

namespace Mojing.Core;

/// <summary>
/// 解析后的快捷键组合（v0.6.3 P2-2 快捷键可配置）。
/// Key 为主键规范名：单个大写字母 / 数字 0-9 / F1–F24 / 命名键（Space/Enter/Escape/Tab/…）。
/// </summary>
public sealed record ShortcutCombo(bool Ctrl, bool Alt, bool Shift, bool Win, string Key)
{
    /// <summary>规范化展示串（Ctrl→Alt→Shift→Win→Key 顺序；与前端 lib/shortcut.ts formatShortcut 同序）。</summary>
    public string ToDisplayString()
    {
        var parts = new List<string>(5);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(Key);
        return string.Join('+', parts);
    }
}

/// <summary>
/// 快捷键组合串解析器（Mojing.Core 纯字符串语义，不依赖 WPF；HostWindow 把主键名映射到
/// System.Windows.Input.Key 枚举）。组合串格式："Ctrl+Shift+F" / "Ctrl+Alt+G" / "Alt+F3"。
/// 解析规则（与 frontend/src/lib/shortcut.ts 同一协议）：
///   - 以 '+' 分段；【段序无关】——修饰键可任意排列，主键可位于任意位置（录制器产出为"修饰键+主键"规范序）；
///   - 段分类：Ctrl/Control、Alt、Shift、Win/Meta/Cmd 记为修饰键；能识别为主键的段（字母/数字/F1–F24/
///     命名键）记为主键；既非修饰键也非主键的段、或出现两个主键段 → 整串非法（返回 null）；
///   - 修饰键必须含 Ctrl/Alt/Win 至少一个（仅 Shift 会与打字冲突，拒绝）。
/// 存储位置：数据根 settings.json 全局键 ui.globalSearchShortcut（AppPaths.Get/SetGlobalSetting）。
/// </summary>
public static class ShortcutParser
{
    /// <summary>命名键别名 → 规范名（兼容用户手输与 WPF 键名差异）。</summary>
    private static readonly Dictionary<string, string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SPACE"] = "Space",
        ["ENTER"] = "Enter",
        ["RETURN"] = "Enter",
        ["ESC"] = "Escape",
        ["ESCAPE"] = "Escape",
        ["TAB"] = "Tab",
        ["BACKSPACE"] = "Backspace",
        ["DELETE"] = "Delete",
        ["DEL"] = "Delete",
        ["INSERT"] = "Insert",
        ["INS"] = "Insert",
        ["HOME"] = "Home",
        ["END"] = "End",
        ["PAGEUP"] = "PageUp",
        ["PAGEDOWN"] = "PageDown",
        ["UP"] = "Up",
        ["ARROWUP"] = "Up",
        ["DOWN"] = "Down",
        ["ARROWDOWN"] = "Down",
        ["LEFT"] = "Left",
        ["ARROWLEFT"] = "Left",
        ["RIGHT"] = "Right",
        ["ARROWRIGHT"] = "Right",
    };

    /// <summary>
    /// 解析组合串；非法/为空返回 null（调用方回退默认组合，不抛异常——设置值来自外部文件）。
    /// </summary>
    public static ShortcutCombo? TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var tokens = raw.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            return null; // 至少一个修饰键 + 主键
        }
        var ctrl = false;
        var alt = false;
        var shift = false;
        var win = false;
        string? key = null;
        foreach (var token in tokens)
        {
            // 段序无关：先按修饰键名分类；非修饰键的段尝试识别为主键（仅允许一个）。
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase)
                     || token.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                     || token.Equals("Cmd", StringComparison.OrdinalIgnoreCase))
            {
                win = true;
            }
            else if (key is null)
            {
                key = NormalizeKey(token);
                if (key is null)
                {
                    return null; // 既非修饰键也非可识别主键 → 整串非法
                }
            }
            else
            {
                return null; // 出现第二个主键段（如 Ctrl+F1+G）→ 歧义，整串非法
            }
        }
        if (key is null)
        {
            return null; // 全部为修饰键、无主键
        }
        if (!ctrl && !alt && !win)
        {
            return null; // 仅 Shift：与打字冲突，拒绝
        }
        return new ShortcutCombo(ctrl, alt, shift, win, key);
    }

    /// <summary>
    /// 规范化展示形式（非法返回 null）：统一修饰键顺序与主键大小写。
    /// </summary>
    public static string? Format(string? raw) => TryParse(raw)?.ToDisplayString();

    /// <summary>规范化主键名（单字母/数字/F 键/命名键）；非法返回 null。</summary>
    private static string? NormalizeKey(string token)
    {
        if (token.Length == 1)
        {
            var upper = char.ToUpperInvariant(token[0]);
            if ((upper >= 'A' && upper <= 'Z') || (upper >= '0' && upper <= '9'))
            {
                return upper.ToString(CultureInfo.InvariantCulture);
            }
            return token == " " ? "Space" : null;
        }
        // F 功能键：F1–F24
        if (token.Length is >= 2 and <= 3
            && (token[0] == 'F' || token[0] == 'f')
            && int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var fn)
            && fn >= 1 && fn <= 24)
        {
            return $"F{fn.ToString(CultureInfo.InvariantCulture)}";
        }
        return NamedKeys.TryGetValue(token, out var named) ? named : null;
    }
}
