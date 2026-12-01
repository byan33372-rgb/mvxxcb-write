using System.Text.RegularExpressions;
using Mojing.Core.Parsing;

namespace Mojing.Parsing.Internal;

/// <summary>
/// 章节切分启发式（Archive_M0/05 §3 权威底稿）：5 组行首锚定正则 + 启用判定
/// （同组全文命中 ≥3 次且首个命中位于全文前 20%，才执行切分；否则整篇单章）。
/// </summary>
internal static class ChapterSplitter
{
    /// <summary>启用判定的命中次数下限（M0 §3：同组模式全文命中 ≥3 次）。</summary>
    private const int MinHits = 3;

    /// <summary>启用判定的首个命中位置上限（M0 §3：位于全文前 20%）。</summary>
    private const double FirstHitPositionRatio = 0.2;

    /// <summary>
    /// 内置正则库（M0 §3 原样：Multiline 行首锚定，按优先级自上而下）。编译缓存供全生命周期复用。
    /// </summary>
    private static readonly (string Name, Regex Pattern)[] DefaultGroups =
    [
        // P1 结构型：第X章/卷/回/部/篇/集（标题同行可选括注）
        ("P1", new Regex(@"^\s*第\s*[0-9〇零一二三四五六七八九十百千万两]{1,12}\s*[章节卷回部篇集]\s*([\(（][^\)）\n]{0,30}[\)）])?\s*$",
            RegexOptions.Multiline | RegexOptions.Compiled)),
        // P2 结构型带标题：第X章 标题文字
        ("P2", new Regex(@"^\s*第\s*[0-9〇零一二三四五六七八九十百千万两]{1,12}\s*[章节回]\s*\S.{0,40}$",
            RegexOptions.Multiline | RegexOptions.Compiled)),
        // P3 英文：Chapter n（IgnoreCase）
        ("P3", new Regex(@"^\s*Chapter\s+\d{1,4}\b.{0,60}$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        // P4 数字编号：123、 / 123. / 123．标题
        ("P4", new Regex(@"^\s*\d{1,4}\s*[、\.．]\s*\S.{0,40}$",
            RegexOptions.Multiline | RegexOptions.Compiled)),
        // P5 括号序号：（一）/(1) 标题
        ("P5", new Regex(@"^\s*[\(（][0-9一二三四五六七八九十]{1,4}[\)）]\s*\S.{0,40}$",
            RegexOptions.Multiline | RegexOptions.Compiled)),
    ];

    /// <summary>
    /// 执行章节切分（供 TXT 等纯文本来源）。
    /// </summary>
    /// <param name="text">已完成清洗与行尾归一的全文。</param>
    /// <param name="docTitle">文档标题（前置内容成章时的章题；无前置内容时忽略）。</param>
    /// <param name="options">切分选项（Enabled=false 直接单章；CustomPatterns 优先级最高）。</param>
    /// <returns>章节列表（不启用或无合格组时返回单章承载全文）。</returns>
    public static IReadOnlyList<ParsedChapter> Split(string text, string docTitle, ChapterSplitOptions options)
    {
        if (!options.Enabled || string.IsNullOrEmpty(text))
        {
            return [new ParsedChapter(docTitle, text)]; // 整篇单章
        }

        // 组装候选组：自定义正则（各自成组、最高优先级）→ 内置 P1~P5
        var groups = new List<(string Name, Regex Pattern)>();
        if (options.CustomPatterns is not null)
        {
            foreach (var raw in options.CustomPatterns)
            {
                try
                {
                    // 自定义正则合法性即时校验；非法正则跳过（预览页可发现切分未生效，不中断导入）
                    groups.Add(("Custom", new Regex(raw, RegexOptions.Multiline | RegexOptions.Compiled)));
                }
                catch (ArgumentException)
                {
                    // 非法正则：忽略并继续（不抛异常——切分是启发式，失败=单章）
                }
            }
        }

        groups.AddRange(DefaultGroups);

        // 启用判定：取第一个满足「命中 ≥3 且首命中位于前 20%」的组（按优先级）
        MatchCollection? chosen = null;
        foreach (var (_, pattern) in groups)
        {
            var matches = pattern.Matches(text);
            if (matches.Count >= MinHits && matches[0].Index <= text.Length * FirstHitPositionRatio)
            {
                chosen = matches; // 命中即选定（高优先级组优先，M0 §3）
                break;
            }
        }

        if (chosen is null)
        {
            return [new ParsedChapter(docTitle, text)]; // 无合格组：整篇记为单章
        }

        return SplitByMatches(text, docTitle, chosen);
    }

    /// <summary>
    /// 按命中行切分：命中行 = 章题；两命中行之间的内容 = 章正文；首个命中前的内容按文档标题成章。
    /// </summary>
    /// <remarks>
    /// 关键细节：底稿正则 ^\s* 中的 \s 会吞掉标题前的空行——命中起点可能落在【前置空行】的行首
    /// （^ 在空行处命中后 \s* 跨行吃到"第"字），因此须把每个命中回定位到"首个非空白字符所在行"的行首，
    /// 否则标题会被切成空串、正文误含上一章标题。
    /// </remarks>
    private static IReadOnlyList<ParsedChapter> SplitByMatches(string text, string docTitle, MatchCollection matches)
    {
        // 逐命中定位真实标题行行首：跳过命中前被 \s* 吞掉的换行/空白，回退到所在行行首
        var titleStarts = new List<int>(matches.Count);
        foreach (Match m in matches)
        {
            int p = m.Index;
            while (p < m.Index + m.Length && char.IsWhiteSpace(text[p]))
            {
                p++; // 跳过 ^\s* 吞掉的换行与空白，直达"第/Chapter/数字"等首个实义字符
            }

            int lineStart = p;
            while (lineStart > 0 && text[lineStart - 1] != '\n')
            {
                lineStart--; // 回退到所在行行首（标题行自身的行首缩进保留，由 Trim 统一去除）
            }

            titleStarts.Add(lineStart);
        }

        var chapters = new List<ParsedChapter>(titleStarts.Count + 1);

        // 首个标题行之前的前置内容（版权页/序言等）：以文档标题成章，避免内容丢失
        string leading = titleStarts[0] > 0 ? text[..titleStarts[0]].Trim() : string.Empty;
        if (leading.Length > 0)
        {
            chapters.Add(new ParsedChapter(docTitle, leading));
        }

        // 逐标题行生成章节：标题 = 标题行（去首尾空白）；正文 = 到下一标题行行首之间（不含标题行）
        for (int i = 0; i < titleStarts.Count; i++)
        {
            int titleStart = titleStarts[i];
            int titleEnd = LineEnd(text, titleStart);
            int bodyStart = titleEnd < text.Length ? titleEnd + 1 : text.Length; // 跳过标题行的换行符
            int bodyEnd = i + 1 < titleStarts.Count ? titleStarts[i + 1] : text.Length;

            string title = text[titleStart..titleEnd].Trim();
            string body = bodyStart < bodyEnd ? text[bodyStart..bodyEnd].Trim() : string.Empty;
            chapters.Add(new ParsedChapter(title, body));
        }

        return chapters;
    }

    /// <summary>取行尾下标（不含换行符本身；文本末尾无换行时返回 Length）。</summary>
    private static int LineEnd(string text, int lineStart)
    {
        int idx = text.IndexOf('\n', lineStart);
        return idx < 0 ? text.Length : idx;
    }
}
