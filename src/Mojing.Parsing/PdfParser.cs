using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;
using UglyToad.PdfPig;

namespace Mojing.Parsing;

/// <summary>
/// PDF 解析器（Archive_M0/05 §1.3，PdfPig）：逐页 GetText 页间空行拼接；
/// 全文档去空白平均每页 &lt;10 字符 → PdfNoTextLayer（扫描件，本软件不支持 OCR）；100 MB / 2000 页上限。
/// </summary>
public sealed class PdfParser : IFileParser
{
    /// <summary>PDF 文件字节上限（M0 §4.1）。</summary>
    private const long MaxBytes = 100L * 1024 * 1024;

    /// <summary>页数上限（M0 §4.1）。</summary>
    private const int MaxPages = 2000;

    /// <summary>扫描件判定阈值：去空白后平均每页字符数（M0 §1.3）。</summary>
    private const double MinAvgCharsPerPage = 10;

    private const string LimitDisplay = "100 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Pdf;

    /// <summary>
    /// 解析 PDF：PdfDocument.Open 逐页提取；加密/损坏/扫描件分别转对应错误码。
    /// </summary>
    /// <exception cref="ParseMojingException">FileEmpty / FileTooLarge / EpubEncrypted(PDF 加密) / PdfCorrupt / PdfNoTextLayer / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        ParserIo.EnsureSizeLimit(request.Content, MaxBytes, LimitDisplay);

        string text;
        string? title = null;
        string? author = null;
        int pageCount;
        try
        {
            // PdfPig 全托管离线解析（Apache-2.0，M0 §7 许可核查表）；文档级 using 确保句柄释放
            using var document = PdfDocument.Open(request.Content, null);
            pageCount = document.NumberOfPages;
            if (pageCount > MaxPages)
            {
                throw new ParseMojingException(ParseErrorCode.FileTooLarge,
                    $"文件超过上限（{MaxPages} 页），无法导入。");
            }

            var sb = new System.Text.StringBuilder(64 * 1024);
            for (int i = 1; i <= pageCount; i++)
            {
                ct.ThrowIfCancellationRequested(); // 页间响应取消（M0：PDF 按页上报口径）
                var page = document.GetPage(i);
                var pageText = page.Text; // PdfPig 页文本属性（逐页提取语义，M0 §1.3）
                if (!string.IsNullOrEmpty(pageText))
                {
                    sb.Append(pageText);
                    sb.Append("\n\n"); // 页间以空行拼接（M0 §1.3）
                }
            }

            title = document.Information?.Title; // 元信息取 Information.Title/Author（M0 §1.3）
            author = document.Information?.Author;
            text = TextSanitizer.Sanitize(TextSanitizer.NormalizeNewlines(sb.ToString()));
        }
        catch (ParseMojingException)
        {
            throw; // 上限/取消异常原样上抛
        }
        catch (OperationCanceledException)
        {
            throw; // 页间取消：保持 Cancelled 语义，不得转译为 PdfCorrupt
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException
                                   && IsEncryptedMessage(ex.Message))
        {
            // PdfPig 打开加密文档抛"Password is not provided"等 → EPUB/PDF 共用 EpubEncrypted（Enums 注释口径）
            throw new ParseMojingException(ParseErrorCode.EpubEncrypted, "该文件已加密，请先解除密码保护再导入。", ex);
        }
        catch (Exception ex)
        {
            // 其余解析异常（xref 损坏/页树异常等）→ PdfCorrupt
            throw new ParseMojingException(ParseErrorCode.PdfCorrupt, "文件已损坏或不是有效的 PDF 文档。", ex);
        }

        // ---- 扫描件判定（M0 §1.3）：全文档去空白平均每页 <10 字符 → 拒绝并给话术 ----
        int nonWhitespace = 0;
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                nonWhitespace++; // 去空白计数（不做 LINQ 全量分配）
            }
        }

        double avg = pageCount <= 0 ? 0 : (double)nonWhitespace / pageCount;
        if (avg < MinAvgCharsPerPage)
        {
            throw new ParseMojingException(ParseErrorCode.PdfNoTextLayer,
                "该 PDF 为扫描图片，无法提取文字（本软件不支持 OCR）。请手动复制需要的段落，改用“剪贴板导入”。");
        }

        if (ParserIo.IsBlank(text))
        {
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var chapters = ChapterSplitter.Split(text,
            string.IsNullOrWhiteSpace(title) ? TxtParser.TitleFromFileName(request.FileName) : title.Trim(),
            request.SplitOptions);
        return new ParsedDocument(
            string.IsNullOrWhiteSpace(title) ? TxtParser.TitleFromFileName(request.FileName) : title.Trim(),
            string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            chapters,
            new ParseDiagnostics(ParseStatus.Ok, null, Array.Empty<string>()));
    }

    /// <summary>按消息关键词识别"加密类"异常（PdfPig 不同版本话术有差异，取交集兜底）。</summary>
    private static bool IsEncryptedMessage(string message)
    {
        return message.Contains("password", StringComparison.OrdinalIgnoreCase)
            || message.Contains("encrypt", StringComparison.OrdinalIgnoreCase);
    }
}
