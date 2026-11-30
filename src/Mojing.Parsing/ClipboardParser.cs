using System.Text;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// 剪贴板解析器（Archive_M0/05 §1.6）：CF_HTML 头剥离 → HTML 清洗；纯文本仅控制字符清洗；
/// 5 MB 上限；空 → ClipboardEmpty；不执行章节切分（M0 §1.6）。
/// 调用约定：UI 层（STA 线程）取值后构造流传入；FileName 传 "clipboard-html"（HTML 片段）或
/// "clipboard-text"（纯文本）；CF_HTML 头（Version:...）自动识别优先。
/// </summary>
public sealed class ClipboardParser : IFileParser
{
    /// <summary>剪贴板内容字节上限（M0 §4.1）。</summary>
    private const long MaxBytes = 5L * 1024 * 1024;

    private const string LimitDisplay = "5 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Clipboard;

    /// <summary>
    /// 解析剪贴板内容：CF_HTML 剥头走 HTML 清洗；否则按纯文本清洗。
    /// </summary>
    /// <exception cref="ParseMojingException">ClipboardEmpty / FileTooLarge / EncodingDetectFailed / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        var data = await ParserIo.ReadAllCappedAsync(request.Content, MaxBytes, LimitDisplay, ct);
        if (data.Length == 0)
        {
            throw new ParseMojingException(ParseErrorCode.ClipboardEmpty, "剪贴板中没有可导入的文本。");
        }

        string text;
        var warnings = Array.Empty<string>();
        if (IsCfHtml(data))
        {
            // CF_HTML：剥头取 StartHTML–EndHTML 区间（Windows 剪贴板 HTML 格式头，偏移为字节口径）
            text = HtmlTextExtractor.ExtractText(HtmlTextExtractor.Parse(ExtractCfHtmlBody(data)));
        }
        else if (request.FileName?.Contains("html", StringComparison.OrdinalIgnoreCase) == true)
        {
            // UI 层声明为 HTML 片段（非 CF_HTML 原文）：整段按 HTML 清洗
            var decodedHtml = EncodingDetector.Decode(data);
            text = HtmlTextExtractor.ExtractText(HtmlTextExtractor.Parse(decodedHtml.Text));
        }
        else
        {
            // 纯文本路径：仅控制字符清洗，不执行章节切分、不做块级转换（M0 §1.6）
            var decoded = EncodingDetector.Decode(data);
            text = decoded.Text; // 探测链内已完成清洗与 CRLF→LF
        }

        if (ParserIo.IsBlank(text))
        {
            throw new ParseMojingException(ParseErrorCode.ClipboardEmpty, "剪贴板中没有可导入的文本。");
        }

        var title = FirstLineAsTitle(text, request.FileName);
        return new ParsedDocument(title, null,
            [new ParsedChapter(title, text)], // 单章承载，不切分
            new ParseDiagnostics(ParseStatus.Ok, null, warnings));
    }

    /// <summary>判定是否 CF_HTML 原文（Windows 剪贴板 HTML 格式以 "Version:" 头行开始）。</summary>
    private static bool IsCfHtml(byte[] data)
    {
        // 头部为 ASCII 文本行，取前 16 字节即足以识别 "Version:"
        int probe = Math.Min(data.Length, 16);
        if (probe < 8)
        {
            return false;
        }

        var head = Encoding.ASCII.GetString(data, 0, probe);
        return head.StartsWith("Version:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 剥离 CF_HTML 头：解析 StartHTML/EndHTML 字节偏移并截取 HTML 片段；
    /// 偏移非法时回退为"首个 '&lt;' 起的剩余文本"（容错部分软件写坏头）。
    /// </summary>
    private static string ExtractCfHtmlBody(byte[] data)
    {
        long startHtml = -1;
        long endHtml = -1;
        int lineStart = 0; // 头部逐行扫描（头行为 ASCII，UTF-8/ASCII 逐字节一致）
        while (lineStart < data.Length)
        {
            int lineEnd = Array.IndexOf(data, (byte)'\n', lineStart);
            if (lineEnd < 0)
            {
                break; // 头部应在文本区；无更多行则停止
            }

            var line = Encoding.ASCII.GetString(data, lineStart, lineEnd - lineStart).TrimEnd('\r');
            if (line.StartsWith("StartHTML:", StringComparison.OrdinalIgnoreCase))
            {
                _ = long.TryParse(line["StartHTML:".Length..].Trim(), out startHtml);
            }
            else if (line.StartsWith("EndHTML:", StringComparison.OrdinalIgnoreCase))
            {
                _ = long.TryParse(line["EndHTML:".Length..].Trim(), out endHtml);
            }
            else if (line.StartsWith("<", StringComparison.Ordinal))
            {
                break; // 已进入 HTML 载荷（无偏移行的变体头）
            }

            lineStart = lineEnd + 1;
        }

        // 偏移合法（0 ≤ start ≤ end ≤ 长度）则按字节区间截取（CF_HTML 偏移即字节口径）
        if (startHtml >= 0 && endHtml > startHtml && endHtml <= data.Length)
        {
            return Encoding.UTF8.GetString(data, (int)startHtml, (int)(endHtml - startHtml));
        }

        // 头损坏兜底：从首个 '<' 开始截取剩余内容（宁可多清洗不可丢正文）
        int firstTag = Array.IndexOf(data, (byte)'<');
        if (firstTag >= 0)
        {
            return Encoding.UTF8.GetString(data, firstTag, data.Length - firstTag);
        }

        return Encoding.UTF8.GetString(data); // 无 '<'：交由 HTML 清洗折叠为纯文本
    }

    /// <summary>标题推导：首行 ≤20 字；空白首行时回退文件名提示或默认名。</summary>
    private static string FirstLineAsTitle(string text, string? fileName)
    {
        int lineEnd = text.IndexOf('\n');
        var firstLine = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (firstLine.Length == 0)
        {
            return fileName?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
                ? "剪贴板网页片段"
                : "剪贴板文本"; // 首行为空的默认标题（Modules/03 §8.1 默认取选区首行）
        }

        if (firstLine.Length <= 20)
        {
            return firstLine;
        }

        return firstLine[..20]; // ≤20 字（Modules/03 §8.1：title 默认取首行 ≤20 字）
    }
}
