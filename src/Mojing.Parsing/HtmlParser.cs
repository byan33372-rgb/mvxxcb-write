using Mojing.Core;
using HtmlAgilityPack;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// HTML 解析器（Archive_M0/05 §1.4，HtmlAgilityPack）：移除 script/style/noscript/svg/iframe 与注释；
/// 块级标签转换行；&amp;nbsp; 归一；折叠连续空行；标题取 &lt;title&gt; 或首个 h1；10 MB 上限。
/// </summary>
public sealed class HtmlParser : IFileParser
{
    /// <summary>HTML 文件字节上限（M0 §4.1）。</summary>
    private const long MaxBytes = 10L * 1024 * 1024;

    private const string LimitDisplay = "10 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Html;

    /// <summary>
    /// 解析 HTML：编码探测链解码 → HtmlAgilityPack 容错解析 → 清洗抽文本。
    /// </summary>
    /// <exception cref="ParseMojingException">FileEmpty / FileTooLarge / HtmlParseFailed / EncodingDetectFailed / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        var data = await ParserIo.ReadAllCappedAsync(request.Content, MaxBytes, LimitDisplay, ct);
        if (data.Length == 0)
        {
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var decoded = EncodingDetector.Decode(data); // 本地 HTML 常见 GBK/UTF-8 混存：复用 TXT 探测链
        ct.ThrowIfCancellationRequested();

        HtmlDocument doc;
        try
        {
            doc = HtmlTextExtractor.Parse(decoded.Text); // 容错解析（未闭合标签不抛）
        }
        catch (Exception ex)
        {
            // 解析器自身崩溃（极端畸形输入）→ HtmlParseFailed
            throw new ParseMojingException(ParseErrorCode.HtmlParseFailed, "文件格式无法解析。", ex);
        }

        var text = HtmlTextExtractor.ExtractText(doc);
        if (ParserIo.IsBlank(text))
        {
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var title = HtmlTextExtractor.ExtractTitle(doc) ?? TxtParser.TitleFromFileName(request.FileName);
        var chapters = ChapterSplitter.Split(text, title, request.SplitOptions);
        return new ParsedDocument(title, null, chapters,
            new ParseDiagnostics(
                decoded.Degraded ? ParseStatus.Degraded : ParseStatus.Ok,
                decoded.EncodingName,
                decoded.Warning is null ? Array.Empty<string>() : [decoded.Warning]));
    }
}
