using System.IO.Compression;
using System.Text;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;
using Mojing.Parsing;
using Xunit;

namespace Mojing.Tests.Parsing;

/// <summary>
/// 解析层边界用例（Quality 计划 TC-P03b/P03c/P04/P10b/P11/P12，D14~D16 缺口清偿）：
/// EPUB 结构畸形/截断/加密、PDF 损坏字节、HTML 超限与恶意脚本清洗、MHTML 非 MIME 字节。
/// 样本全部程序化构造（无外部资源）；统一经 ParserRegistry 端到端驱动，断言基于解析器真实异常路径。
/// </summary>
public sealed class ParserEdgeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // ==================== EPUB 样本构造 ====================

    /// <summary>
    /// 构造最小 EPUB ZIP 字节流（mimetype + container.xml + OPF + 单 XHTML 章节，结构合法可成功解析）；
    /// 各部件可按需去除/追加，用于派生畸形样本（缺 OPF 入口 / 加密声明）。
    /// </summary>
    /// <param name="withContainer">是否写入 META-INF/container.xml。</param>
    /// <param name="withOpf">是否写入 container 指向的 OPF 与章节 XHTML。</param>
    /// <param name="withEncryptionXml">是否写入 EPUB 标准加密声明 META-INF/encryption.xml。</param>
    private static byte[] BuildEpubZip(bool withContainer = true, bool withOpf = true, bool withEncryptionXml = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            // 单条目写文本（无 BOM UTF-8，与真实 EPUB 条目一致）
            void AddText(string path, string text)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            AddText("mimetype", "application/epub+zip"); // EPUB 规范标识文件（本解析器不校验，按规范补齐）

            if (withContainer)
            {
                // META-INF/container.xml：指向 OPF 的唯一入口（EpubParser.ReadOpfPathAsync 读取）
                AddText("META-INF/container.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\">" +
                    "<rootfiles><rootfile full-path=\"OEBPS/content.opf\" " +
                    "media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
            }

            if (withEncryptionXml)
            {
                // EPUB 标准加密声明（M0 §4.2：检测到该文件即按 EpubEncrypted 拒绝，不做解密）
                AddText("META-INF/encryption.xml",
                    "<encryption xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\">" +
                    "<enc:encryptedData xmlns:enc=\"http://www.w3.org/2001/04/xmlenc#\">" +
                    "<enc:EncryptionMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#aes128-cbc\"/>" +
                    "</enc:encryptedData></encryption>");
            }

            if (withOpf)
            {
                // OPF：元数据 + manifest + spine（单 XHTML 章节）；章题取 XHTML 内 title
                AddText("OEBPS/content.opf",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"uid\">" +
                    "<metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
                    "<dc:title>边缘的城</dc:title><dc:creator>测试作者</dc:creator></metadata>" +
                    "<manifest><item id=\"c1\" href=\"chapter1.xhtml\" media-type=\"application/xhtml+xml\"/></manifest>" +
                    "<spine><itemref idref=\"c1\"/></spine></package>");
                AddText("OEBPS/chapter1.xhtml",
                    "<html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>第一章 铜镜</title></head>" +
                    "<body><p>青州城外的马帮带着盐巴归来。</p></body></html>");
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// TC-P03 控制组：程序化构造的合法 EPUB（container + OPF + spine 单章）应成功解析，
    /// 证明畸形样本的失败均由结构缺陷引起而非样本构造错误（D14 正向路径同步覆盖）。
    /// </summary>
    [Fact]
    public async Task EpubValidSample_ParsesWithSpineStructure()
    {
        using var host = new ParserTestHost();
        var path = await host.WriteFileAsync("valid.epub", BuildEpubZip());

        var parsed = await host.Registry.ParseFileAsync(path, Ct);

        Assert.Equal("边缘的城", parsed.Title);      // 标题 = OPF dc:title
        Assert.Equal("测试作者", parsed.Author);    // 作者 = OPF dc:creator
        var chapter = Assert.Single(parsed.Chapters); // spine 单章
        Assert.Equal("第一章 铜镜", chapter.Title);
        Assert.Contains("青州城外的马帮带着盐巴归来。", chapter.BodyText);
        Assert.Equal(ParseStatus.Ok, parsed.Diagnostics.Status);
    }

    /// <summary>
    /// TC-P03b：合法 ZIP 但缺 META-INF/container.xml（或 container 指向的 OPF 条目缺失）→ EpubInvalid（M0 §4.2）。
    /// </summary>
    [Fact]
    public async Task EpubMissingStructure_IsRejectedWithEpubInvalid()
    {
        using var host = new ParserTestHost();

        // 样本 1：合法 ZIP 但无 META-INF/container.xml（缺 OPF 入口）
        var noContainer = await host.WriteFileAsync("no-container.epub", BuildEpubZip(withContainer: false));
        var ex1 = await Assert.ThrowsAsync<ParseMojingException>(
            () => host.Registry.ParseFileAsync(noContainer, Ct));
        Assert.Equal(ParseErrorCode.EpubInvalid, ex1.ParseCode);
        Assert.Contains("EPUB", ex1.UserMessage); // M0 §4.2 中文话术

        // 样本 2：container.xml 存在，但指向的 OPF 条目缺失 → 同为 EpubInvalid
        var noOpf = await host.WriteFileAsync("no-opf.epub", BuildEpubZip(withOpf: false));
        var ex2 = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(noOpf, Ct));
        Assert.Equal(ParseErrorCode.EpubInvalid, ex2.ParseCode);
    }

    /// <summary>
    /// TC-P03c：EPUB ZIP 截断损坏（砍掉后半段，EOCD 中央目录缺失）→ ZipCorrupt（M0 §4.2"结构损坏一律转 ZipCorrupt"）。
    /// </summary>
    [Fact]
    public async Task EpubTruncatedZip_IsRejectedWithZipCorrupt()
    {
        using var host = new ParserTestHost();

        var full = BuildEpubZip();
        var truncated = full.Take(full.Length / 2).ToArray(); // EOCD 位于 ZIP 尾部，截断即结构损坏
        Assert.True(truncated.Length > 0, "截断样本不应为空");
        var path = await host.WriteFileAsync("truncated.epub", truncated);

        var ex = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(path, Ct));
        Assert.Equal(ParseErrorCode.ZipCorrupt, ex.ParseCode);
        Assert.Contains("压缩包", ex.UserMessage);
    }

    /// <summary>
    /// TC-P04：含 META-INF/encryption.xml 加密声明的 EPUB → EpubEncrypted（M0 §4.2：检测到加密即拒绝，不做解密）。
    /// </summary>
    [Fact]
    public async Task EpubWithEncryptionDeclaration_IsRejectedWithEpubEncrypted()
    {
        using var host = new ParserTestHost();
        var path = await host.WriteFileAsync("encrypted.epub", BuildEpubZip(withEncryptionXml: true));

        var ex = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(path, Ct));
        Assert.Equal(ParseErrorCode.EpubEncrypted, ex.ParseCode);
        Assert.Contains("加密", ex.UserMessage);
    }

    /// <summary>
    /// TC-P10b：损坏 PDF（仅 "%PDF-1.4" 头 + 无 xref/对象/页树）→ PdfCorrupt（实测裁决：PdfPig 抛
    /// PdfDocumentFormatException，解析器转译为 PdfCorrupt 并保留中文话术；非扫描件路径 PdfNoTextLayer）。
    /// </summary>
    [Fact]
    public async Task CorruptPdfBytes_AreRejectedWithPdfCorrupt()
    {
        using var host = new ParserTestHost();

        // 样本：只有 PDF 魔数与空页尾注释，无任何对象与 xref
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n");
        var path = await host.WriteFileAsync("corrupt.pdf", bytes);

        var ex = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(path, Ct));
        Assert.Equal(ParseErrorCode.PdfCorrupt, ex.ParseCode); // PdfPig PdfDocumentFormatException 的真实转译路径
        Assert.Contains("损坏", ex.UserMessage);               // M0 §4.2 中文话术
        Assert.NotNull(ex.InnerException);                     // 原始异常保留供日志排查（不展示用户）
    }

    /// <summary>
    /// TC-P11 超限：&gt;10 MB 的 HTML 文件 → FileTooLarge（M0 §4.1 HTML 上限，读入分块计数即时拒绝）。
    /// </summary>
    [Fact]
    public async Task HtmlOverSizeLimit_IsRejectedWithFileTooLarge()
    {
        using var host = new ParserTestHost();

        var oversize = new byte[10 * 1024 * 1024 + 1]; // 上限 10 MB + 1 字节
        Array.Fill(oversize, (byte)'a');
        var path = await host.WriteFileAsync("oversize.html", oversize);

        var ex = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(path, Ct));
        Assert.Equal(ParseErrorCode.FileTooLarge, ex.ParseCode);
        Assert.Contains("10 MB", ex.UserMessage); // 话术含上限显示值
    }

    /// <summary>
    /// TC-P11 清洗：含 script/style/noscript/iframe 的 HTML → 提取文本不含脚本/样式/嵌入内容，仅保留正文（M0 §1.4 移除清单）。
    /// </summary>
    [Fact]
    public async Task HtmlScriptAndStyle_AreStrippedFromExtractedText()
    {
        using var host = new ParserTestHost();

        // 样本：script 内嵌脚本载荷、style 内嵌样式规则、noscript/iframe 内嵌兜底文本，正文与 title 为普通内容
        const string html =
            "<html><head><title>清洗样本</title>" +
            "<style>p { color: red; font-size: 14px; }</style>" +
            "<script>var stolen = 'evil-payload-should-not-appear';</script>" +
            "<noscript>兜底提示也不应出现</noscript></head>" +
            "<body><p>青州城外的马帮带着盐巴归来。</p>" +
            "<iframe src=\"evil\">内嵌框架兜底内容</iframe></body></html>";
        var path = await host.WriteFileAsync("dirty.html", Encoding.UTF8.GetBytes(html));

        var parsed = await host.Registry.ParseFileAsync(path, Ct);

        var chapter = Assert.Single(parsed.Chapters);
        Assert.Contains("青州城外的马帮带着盐巴归来。", chapter.BodyText); // 正文保留
        Assert.DoesNotContain("evil-payload-should-not-appear", chapter.BodyText); // script 载荷被移除
        Assert.DoesNotContain("font-size", chapter.BodyText);                      // style 规则被移除
        Assert.DoesNotContain("兜底提示", chapter.BodyText);                       // noscript 内容被移除
        Assert.DoesNotContain("内嵌框架", chapter.BodyText);                       // iframe 内容被移除
        Assert.Equal("清洗样本", parsed.Title); // title 文本节点保留（head 未整删，仅移除清单内标签）
    }

    /// <summary>
    /// TC-P12：非 MIME 字节流（二进制垃圾 / 无 RFC822 头结构的 ASCII 垃圾）→ MimeParseFailed
    /// （MimeKit 抛 FormatException 转译，或消息无 text/html part 时按同码拒绝——两者同属真实防线）。
    /// </summary>
    [Fact]
    public async Task CorruptMhtmlBytes_AreRejectedWithMimeParseFailed()
    {
        using var host = new ParserTestHost();

        // 样本 1：确定性二进制垃圾（覆盖 0x00/0xFF 等非文本字节，非 MIME 结构）
        var binaryGarbage = Enumerable.Range(0, 256).Select(i => (byte)(i * 7 + 3)).ToArray();
        var p1 = await host.WriteFileAsync("garbage.mhtml", binaryGarbage);
        var ex1 = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(p1, Ct));
        Assert.Equal(ParseErrorCode.MimeParseFailed, ex1.ParseCode);

        // 样本 2：ASCII 垃圾（无冒号分隔的非法头字段，MimeKit 按非法 RFC822 头拒绝）
        var asciiGarbage = Encoding.ASCII.GetBytes("this is not a mime document at all!!");
        var p2 = await host.WriteFileAsync("ascii-garbage.mht", asciiGarbage);
        var ex2 = await Assert.ThrowsAsync<ParseMojingException>(() => host.Registry.ParseFileAsync(p2, Ct));
        Assert.Equal(ParseErrorCode.MimeParseFailed, ex2.ParseCode);
    }
}
