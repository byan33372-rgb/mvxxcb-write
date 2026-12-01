using HtmlAgilityPack;

namespace Mojing.Parsing.Internal;

/// <summary>
/// HTML→纯文本抽取器（Archive_M0/05 §1.4 权威规则，HtmlAgilityPack 实现）。
/// EPUB XHTML / HTML / MHTML / 剪贴板 CF_HTML 四路共用本清洗。
/// </summary>
internal static class HtmlTextExtractor
{
    /// <summary>整棵移除的节点（M0 §1.4：script/style/noscript/svg/iframe 与注释）。</summary>
    private static readonly string[] RemovedTags = ["script", "style", "noscript", "svg", "iframe"];

    /// <summary>块级标签集合：出现即断行（M0 §1.4：p/div/br/h1-h6/li/tr 等）。</summary>
    private static readonly System.Collections.Generic.HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "h1", "h2", "h3", "h4", "h5", "h6", "li", "tr", "ul", "ol", "table",
        "thead", "tbody", "section", "article", "header", "footer", "blockquote", "pre", "hr",
        "dd", "dt", "dl", "figure", "figcaption", "main", "nav", "aside", "address",
    };

    /// <summary>
    /// 容错解析 HTML（HtmlAgilityPack 对未闭合标签容错好；不抛常规错误）。
    /// </summary>
    /// <param name="html">HTML/XHTML 源文本。</param>
    /// <returns>解析后的文档对象。</returns>
    public static HtmlDocument Parse(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html); // 容错模式：标签未闭合不抛异常，按尽力修复解析
        return doc;
    }

    /// <summary>
    /// 抽取纯文本：移除 script/style/noscript/svg/iframe 与注释；块级标签转换行；
    /// &nbsp;(U+00A0) 归一为空格；折叠连续空行。
    /// </summary>
    /// <param name="doc">已解析文档。</param>
    /// <returns>纯文本（CRLF 已归一、控制字符已清洗）。</returns>
    public static string ExtractText(HtmlDocument doc)
    {
        var root = doc.DocumentNode;
        if (root is null)
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(root.InnerText.Length / 2 + 64);
        AppendNode(root, sb);

        // 后处理：&nbsp; 归一 → 控制字符清洗 → 折叠连续空行（3+ 个 \n 压成 1 个空行）
        var text = sb.ToString().Replace('\u00A0', ' ');
        text = TextSanitizer.NormalizeNewlines(text);
        text = TextSanitizer.Sanitize(text);
        return FoldBlankLines(text).Trim();
    }

    /// <summary>
    /// 抽取文档标题：&lt;title&gt; 优先，缺失取首个 h1（M0 §1.4）。
    /// </summary>
    /// <returns>标题文本（trim；均缺失返回 null）。</returns>
    public static string? ExtractTitle(HtmlDocument doc)
    {
        var titleNode = doc.DocumentNode?.SelectSingleNode("//title");
        var fromTitle = titleNode?.InnerText.Trim();
        if (!string.IsNullOrWhiteSpace(fromTitle))
        {
            return CleanTitle(fromTitle);
        }

        var h1 = doc.DocumentNode?.SelectSingleNode("//h1");
        var fromH1 = h1?.InnerText.Trim();
        return string.IsNullOrWhiteSpace(fromH1) ? null : CleanTitle(fromH1);
    }

    /// <summary>递归拼接节点文本：注释/移除标签跳过；块级标签输出换行；文本节点带实体解码后写入。</summary>
    private static void AppendNode(HtmlNode node, System.Text.StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child.NodeType)
            {
                case HtmlNodeType.Comment:
                    continue; // 注释节点整体跳过（M0 §1.4）
                case HtmlNodeType.Text:
                    sb.Append(child.InnerText); // InnerText 已完成 HTML 实体解码
                    break;
                case HtmlNodeType.Element:
                    if (RemovedTags.Contains(child.Name))
                    {
                        continue; // script/style/noscript/svg/iframe 整棵移除
                    }

                    if (string.Equals(child.Name, "br", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append('\n'); // br 单独换行
                        continue;
                    }

                    AppendNode(child, sb);
                    if (BlockTags.Contains(child.Name))
                    {
                        sb.Append('\n'); // 块级标签结尾断行（配合 FoldBlankLines 折叠）
                    }

                    break;
            }
        }
    }

    /// <summary>折叠连续空行：3 个及以上换行压成 2 个（保留一个空行，M0 §1.4"折叠连续空行"）。</summary>
    private static string FoldBlankLines(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        int run = 0;
        foreach (var c in text)
        {
            if (c == '\n')
            {
                run++;
                if (run <= 2)
                {
                    sb.Append(c); // 最多保留连续两个换行
                }
            }
            else
            {
                run = 0;
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>标题清洗：压缩内部空白并限制长度（防超长 title 撑爆列表 UI）。</summary>
    private static string CleanTitle(string raw)
    {
        var compact = System.Text.RegularExpressions.Regex.Replace(raw, @"\s+", " ").Trim();
        return compact.Length <= 100 ? compact : compact[..100]; // 截 100 字符防御
    }
}
