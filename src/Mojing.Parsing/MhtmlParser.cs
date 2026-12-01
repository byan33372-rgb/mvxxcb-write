using MimeKit;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// MHTML 解析器（Archive_M0/05 §1.5，MimeKit）：MimeMessage.Load → multipart/related 定位 text/html
/// 主部分 → 按 part charset 解码 → HTML 清洗；二进制 part 仅记 Warning；50 MB 上限。
/// </summary>
public sealed class MhtmlParser : IFileParser
{
    /// <summary>MHTML 文件字节上限（M0 §4.1）。</summary>
    private const long MaxBytes = 50L * 1024 * 1024;

    private const string LimitDisplay = "50 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Mhtml;

    /// <summary>
    /// 解析 MHTML：定位 text/html 主 part（multipart/related 根优先，其次遍历全 part）。
    /// </summary>
    /// <exception cref="ParseMojingException">FileEmpty / FileTooLarge / MimeParseFailed / HtmlParseFailed / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        ParserIo.EnsureSizeLimit(request.Content, MaxBytes, LimitDisplay);

        MimeMessage message;
        try
        {
            // MimeKit 全托管离线解析（MIT，M0 §7）；boundary/quoted-printable/base64 细节由其兜底
            message = await MimeMessage.LoadAsync(request.Content, ct);
        }
        catch (Exception ex) when (ex is FormatException or IOException or ArgumentException)
        {
            // MIME 结构无法解析 → MimeParseFailed（M0 §4.2）
            throw new ParseMojingException(ParseErrorCode.MimeParseFailed, "文件格式无法解析。", ex);
        }

        // ---- 定位 text/html 主部分：multipart/related 的 root 优先 ----
        TextPart? htmlPart = null;
        int binaryCount = 0;
        if (message.Body is MultipartRelated related)
        {
            if (related.Root is TextPart root && root.ContentType.MimeType == "text/html")
            {
                htmlPart = root; // related root 即主文档（MHTML 规范）
            }
        }

        foreach (var part in message.BodyParts.OfType<MimePart>())
        {
            ct.ThrowIfCancellationRequested();
            if (part is TextPart tp && tp.ContentType.MimeType == "text/html")
            {
                htmlPart ??= tp; // 无 related root 时取首个 text/html part
            }
            else if (part.ContentType.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                     || part.ContentType.MimeType.StartsWith("font/", StringComparison.OrdinalIgnoreCase)
                     || part.ContentType.MimeType == "application/octet-stream")
            {
                binaryCount++; // 图片/字体等二进制 part 忽略（M0 §1.5：仅记 Warning）
            }
        }

        if (htmlPart is null)
        {
            throw new ParseMojingException(ParseErrorCode.MimeParseFailed, "文件格式无法解析。");
        }

        // GetText 自动按 part 的 charset 参数解码（传入 UTF-8 仅作声明缺失时的回退，M0 §1.5"按 part charset 解码"）
        string html;
        try
        {
            html = htmlPart.GetText(System.Text.Encoding.UTF8) ?? string.Empty;
        }
        catch (Exception ex)
        {
            throw new ParseMojingException(ParseErrorCode.MimeParseFailed, "文件格式无法解析。", ex);
        }

        var doc = HtmlTextExtractor.Parse(html);
        var text = HtmlTextExtractor.ExtractText(doc);
        if (ParserIo.IsBlank(text))
        {
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var warnings = new List<string>();
        if (binaryCount > 0)
        {
            warnings.Add($"已忽略 {binaryCount} 个二进制部分（图片/字体等）。");
        }

        var title = HtmlTextExtractor.ExtractTitle(doc) ?? TxtParser.TitleFromFileName(request.FileName);
        return new ParsedDocument(title, null,
            [new ParsedChapter(title, text)],
            new ParseDiagnostics(ParseStatus.Ok, null, warnings));
    }
}
