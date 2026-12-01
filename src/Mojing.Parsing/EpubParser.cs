using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// EPUB 解析器（Archive_M0/05 §1.2）：ZipArchive 按需开条目（不整包落盘）→ container.xml →
/// OPF manifest/spine → HtmlAgilityPack 逐条抽文本（spine 顺序）。损坏 ZIP→ZipCorrupt；加密→EpubEncrypted；
/// 缺 OPF→EpubInvalid；解压累计 200MB / 条目 20MB / 条目数 10000 上限（ZIP 炸弹防护）。
/// </summary>
public sealed class EpubParser : IFileParser
{
    /// <summary>压缩包字节上限（M0 §4.1）。</summary>
    private const long MaxCompressedBytes = 100L * 1024 * 1024;

    /// <summary>解压累计上限（M0 §4.1，ZIP 炸弹防护）。</summary>
    private const long MaxUncompressedTotal = 200L * 1024 * 1024;

    /// <summary>单条目解压上限（M0 §4.1）。</summary>
    private const long MaxEntryUncompressed = 20L * 1024 * 1024;

    /// <summary>条目数上限（M0 §4.1）。</summary>
    private const int MaxEntries = 10000;

    private const string LimitDisplay = "100 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Epub;

    /// <summary>
    /// 解析 EPUB：按 spine 顺序抽取各 XHTML 条目为章；二进制条目忽略并记 Warning。
    /// </summary>
    /// <exception cref="ParseMojingException">FileEmpty / FileTooLarge / ZipCorrupt / EpubInvalid / EpubEncrypted / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        ParserIo.EnsureSizeLimit(request.Content, MaxCompressedBytes, LimitDisplay);

        // 打开 ZIP（Read 模式、留流给调用方关闭）；结构损坏一律转 ZipCorrupt
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(request.Content, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
        {
            throw new ParseMojingException(ParseErrorCode.ZipCorrupt, "文件已损坏或不是有效的压缩包。", ex);
        }

        using (archive)
        {
            var warnings = new List<string>();
            if (archive.Entries.Count > MaxEntries)
            {
                throw new ParseMojingException(ParseErrorCode.FileTooLarge,
                    $"压缩包内条目数超过上限（{MaxEntries}），无法导入。"); // ZIP 炸弹防护之一
            }

            // 加密检测：EPUB 标准加密声明文件 encryption.xml 存在即拒绝（M0 §4.2）
            if (archive.GetEntry("META-INF/encryption.xml") is not null)
            {
                throw new ParseMojingException(ParseErrorCode.EpubEncrypted, "该文件已加密，请先解除密码保护再导入。");
            }

            // ---- container.xml → rootfile（OPF 路径）----
            var opfPath = await ReadOpfPathAsync(archive, ct);
            var opfEntry = FindEntry(archive, opfPath)
                ?? throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。");

            string opfText;
            using (var opfStream = opfEntry.Open())
            {
                opfText = await ReadTextAsync(opfStream, opfEntry.Length, ct); // OPF 本体按 XML 直接读
            }

            XDocument opf;
            try
            {
                opf = XDocument.Parse(opfText); // OPF 必须是合法 XML：损坏 → EpubInvalid
            }
            catch (Exception ex) when (ex is XmlException or InvalidOperationException)
            {
                throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。", ex);
            }

            // ---- manifest / spine / 元数据（用 LocalName 匹配，兼容任意默认命名空间前缀）----
            var manifest = Descendant(opf, "manifest");
            var spine = Descendant(opf, "spine");
            if (manifest is null || spine is null)
            {
                throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。");
            }

            var items = manifest.Elements().Where(e => e.Name.LocalName == "item")
                .ToDictionary(e => (string?)e.Attribute("id") ?? string.Empty,
                    e => (Href: (string?)e.Attribute("href") ?? string.Empty,
                          MediaType: (string?)e.Attribute("media-type") ?? string.Empty));

            var idrefs = spine.Elements().Where(e => e.Name.LocalName == "itemref")
                .Select(e => (string?)e.Attribute("idref")).ToList();
            if (idrefs.Count == 0)
            {
                throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。");
            }

            var title = Descendant(opf, "title")?.Value.Trim();
            var author = Descendant(opf, "creator")?.Value.Trim();

            // ---- 按 spine 顺序抽取正文（OPF 目录为 href 解析基准）----
            var opfDir = GetDirectory(opfPath);
            var chapters = new List<ParsedChapter>();
            long totalUncompressed = 0; // 解压累计字节（ZIP 炸弹防护）
            var sb = new System.Text.StringBuilder();

            for (int i = 0; i < idrefs.Count; i++)
            {
                ct.ThrowIfCancellationRequested(); // 条目间响应取消
                var idref = idrefs[i];
                if (idref is null || !items.TryGetValue(idref, out var item))
                {
                    warnings.Add($"spine 条目「{idref}」在 manifest 中缺失，已跳过。");
                    continue;
                }

                if (!IsHtml(item.MediaType, item.Href))
                {
                    continue; // 图片等二进制条目忽略（M0 §1.2：记 Warning）
                }

                var entry = FindEntry(archive, ResolveHref(opfDir, item.Href));
                if (entry is null)
                {
                    warnings.Add($"内容条目「{item.Href}」在压缩包中缺失，已跳过。");
                    continue;
                }

                if (entry.Length > MaxEntryUncompressed || totalUncompressed + entry.Length > MaxUncompressedTotal)
                {
                    // 单条目/累计解压超限：拒绝导入（M0 §4.1 ZIP 炸弹防护）
                    throw new ParseMojingException(ParseErrorCode.FileTooLarge,
                        $"压缩包解压体积超过上限（200 MB），无法导入。");
                }

                totalUncompressed += entry.Length;
                string html;
                using (var entryStream = entry.Open())
                {
                    html = await ReadTextAsync(entryStream, entry.Length, ct);
                }

                var doc = HtmlTextExtractor.Parse(html);
                var body = HtmlTextExtractor.ExtractText(doc);
                if (body.Length == 0)
                {
                    continue; // 纯样式页/空白页跳过
                }

                var chapterTitle = HtmlTextExtractor.ExtractTitle(doc) ?? $"第 {chapters.Count + 1} 节";
                chapters.Add(new ParsedChapter(chapterTitle, body));
                sb.Append(chapterTitle).Append("\n\n").Append(body).Append("\n\n"); // M0 §2：每章=标题行+空行+正文
            }

            var fullText = TextSanitizer.Sanitize(sb.ToString()).Trim();
            if (ParserIo.IsBlank(fullText))
            {
                throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
            }

            int binaryCount = archive.Entries.Count(e => IsBinary(e.FullName) && e.Length > 0);
            if (binaryCount > 0)
            {
                warnings.Add($"已忽略 {binaryCount} 个非文本条目（图片/字体等）。");
            }

            return new ParsedDocument(
                string.IsNullOrWhiteSpace(title) ? TxtParser.TitleFromFileName(request.FileName) : title,
                string.IsNullOrWhiteSpace(author) ? null : author,
                chapters,
                new ParseDiagnostics(ParseStatus.Ok, null, warnings));
        }
    }

    /// <summary>读 META-INF/container.xml 并取 rootfile 路径；缺失/损坏 → EpubInvalid。</summary>
    private static async Task<string> ReadOpfPathAsync(ZipArchive archive, CancellationToken ct)
    {
        var containerEntry = archive.GetEntry("META-INF/container.xml")
            ?? throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。");

        string containerText;
        using (var s = containerEntry.Open())
        {
            containerText = await ReadTextAsync(s, containerEntry.Length, ct);
        }

        try
        {
            var container = XDocument.Parse(containerText);
            // rootfile 可能有多个，取第一个 full-path（EPUB 规范：首个为主渲染流）
            var rootfile = container.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile");
            var path = (string?)rootfile?.Attribute("full-path");
            return string.IsNullOrWhiteSpace(path)
                ? throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。")
                : path!;
        }
        catch (Exception ex) when (ex is XmlException or ParseMojingException)
        {
            throw new ParseMojingException(ParseErrorCode.EpubInvalid, "不是有效的 EPUB 文件（缺少元数据清单）。", ex);
        }
    }

    /// <summary>条目查找（EPUB 路径大小写不规范很常见：先精确，再忽略大小写兜底）。</summary>
    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var exact = archive.GetEntry(path);
        if (exact is not null)
        {
            return exact;
        }

        return archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>相对 OPF 目录解析 href（URL 转义归一 + 合并相对路径）。</summary>
    private static string ResolveHref(string opfDir, string href)
    {
        var unescaped = Uri.UnescapeDataString(href); // EPUB href 常含 %20 等 URL 转义
        if (string.IsNullOrEmpty(opfDir))
        {
            return unescaped;
        }

        return $"{opfDir}{unescaped}";
    }

    /// <summary>取路径的目录前缀（含结尾斜杠；根目录返回空串）。</summary>
    private static string GetDirectory(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx < 0 ? string.Empty : path[..(idx + 1)];
    }

    /// <summary>按 media-type 或扩展名判定是否 XHTML/HTML 条目。</summary>
    private static bool IsHtml(string mediaType, string path)
    {
        if (mediaType.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase)
            || mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = System.IO.Path.GetExtension(path);
        return ext is ".xhtml" or ".html" or ".htm";
    }

    /// <summary>按扩展名判定二进制条目（Warning 计数用；图片/字体/音频等，排除结构文件与样式）。</summary>
    private static bool IsBinary(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".svg" or ".bmp"
            or ".ttf" or ".otf" or ".woff" or ".woff2" or ".mp3" or ".m4a" or ".ogg" or ".mp4";
    }

    /// <summary>读条目流为文本（严格 UTF-8 失败回退 GB18030 兜底——EPUB 内容页编码声明可能失真）。</summary>
    private static async Task<string> ReadTextAsync(Stream stream, long entryLength, CancellationToken ct)
    {
        var data = await ParserIo.ReadAllCappedAsync(stream, MaxEntryUncompressed, "20 MB", ct);
        var decoded = EncodingDetector.Decode(data);
        return decoded.Text;
    }

    /// <summary>按 LocalName 找首个后代元素（兼容 OPF 默认命名空间）。</summary>
    private static XElement? Descendant(XDocument doc, string localName)
        => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);
}
