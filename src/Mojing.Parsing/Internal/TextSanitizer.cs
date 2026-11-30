namespace Mojing.Parsing.Internal;

/// <summary>
/// 文本清洗器（Archive_M0/05 §4.3 权威规则）：控制字符与特殊字符剔除，全解析器共用。
/// 目的：避免零宽字符/控制字符污染查找结果与 UTF-16 偏移口径（偏移口径 AD-007）。
/// </summary>
internal static class TextSanitizer
{
    /// <summary>
    /// 归一行尾：CRLF→LF；孤立 CR（旧 Mac 行尾）→LF。保留 \t 与全角空格（M0 §4.3"保留"项）。
    /// </summary>
    public static string NormalizeNewlines(string text)
    {
        // 先归一 CRLF，再把残余的孤立 CR 转为 LF（两步避免 \r\n 被拆成两个 \n）
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>
    /// 控制字符清洗（M0 §4.3）：删除 U+0000–0008、U+000B、U+000C、U+000E–001F、U+007F、U+FEFF、
    /// 零宽字符 U+200B–200D 与 U+2060；保留 \n、\t、全角空格。
    /// </summary>
    /// <param name="text">待清洗文本。</param>
    /// <returns>清洗后文本（无删除发生时返回原引用，避免大字符串拷贝）。</returns>
    public static string Sanitize(string text)
    {
        // 单遍扫描定位首个需删除字符；无删除则零拷贝返回（大文本常见路径）
        int firstDirty = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (IsForbidden(text[i]))
            {
                firstDirty = i;
                break;
            }
        }

        if (firstDirty < 0)
        {
            return text; // 全文干净：直接返回原串
        }

        // 从首个脏字符开始用 StringBuilder 重建（只在确有删除时付出拷贝成本）
        var sb = new System.Text.StringBuilder(text.Length);
        sb.Append(text, 0, firstDirty);
        for (int i = firstDirty; i < text.Length; i++)
        {
            char c = text[i];
            if (!IsForbidden(c))
            {
                sb.Append(c); // 逐字复制，禁删字符直接跳过
            }
        }

        return sb.ToString();
    }

    /// <summary>判定单个字符是否属于删除集合（M0 §4.3 清单）。</summary>
    private static bool IsForbidden(char c)
    {
        return c <= 0x08                     // U+0000–0008
            || (c >= 0x0B && c <= 0x0C)      // U+000B / U+000C
            || (c >= 0x0E && c <= 0x1F)      // U+000E–001F（含孤立 CR 由归一先行处理）
            || c == 0x7F                     // DEL
            || c == 0xFEFF                   // BOM/零宽不换行
            || (c >= 0x200B && c <= 0x200D)  // 零宽空格/连接符
            || c == 0x2060;                  // 词连接符
    }
}
