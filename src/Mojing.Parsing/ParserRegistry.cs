using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;
using Mojing.Core.Services;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// 解析器注册表（IParserRegistry 实现）：内置注册 TXT/EPUB/PDF/HTML/MHTML/剪贴板六种解析器，
/// 用 Resolve 分发（M0 §8"未注册类型抛 MojingException"）；ParseFileAsync 为 探测→开流→解析 组合入口。
/// </summary>
public sealed class ParserRegistry : IParserRegistry
{
    /// <summary>分发表（实现无状态可全局复用；键 = SourceType）。</summary>
    private readonly Dictionary<SourceType, IFileParser> _parsers;

    /// <summary>构造注册表并注册全部内置解析器（注册即触发 CodePages 编码提供方就绪）。</summary>
    public ParserRegistry()
    {
        EncodingDetector.EnsureCodePages(); // GB18030 依赖（AD-015），构造期一次性注册
        var txt = new TxtParser();
        var epub = new EpubParser();
        var pdf = new PdfParser();
        var html = new HtmlParser();
        var mhtml = new MhtmlParser();
        var clipboard = new ClipboardParser();
        _parsers = new Dictionary<SourceType, IFileParser>
        {
            [txt.SupportedType] = txt,
            [epub.SupportedType] = epub,
            [pdf.SupportedType] = pdf,
            [html.SupportedType] = html,
            [mhtml.SupportedType] = mhtml,
            [clipboard.SupportedType] = clipboard,
        };
    }

    /// <summary>
    /// 按来源类型取解析器；未注册类型（Manual/未知）抛 InvalidArgument（M0 §8 契约）。
    /// </summary>
    public IFileParser Resolve(SourceType sourceType)
    {
        if (_parsers.TryGetValue(sourceType, out var parser))
        {
            return parser; // 分发命中
        }

        throw new MojingException(ErrorCode.InvalidArgument,
            $"不支持的素材来源类型：{sourceType}（仅支持 TXT/EPUB/PDF/HTML/MHTML/剪贴板导入）。");
    }

    /// <summary>
    /// 按扩展名探测来源类型（.txt/.epub/.pdf/.html/.htm/.mhtml/.mht）。
    /// </summary>
    /// <exception cref="MojingException">无法识别的扩展名 → InvalidArgument。
    /// 偏差登记：底稿约定"未知扩展名返回 Unknown"，但 SourceType 枚举未登记 Unknown 值且
    /// 本任务禁止修改 Mojing.Core 既有文件（InfraEnums.cs），故改为抛出异常；待 A00 裁决回填。</exception>
    public SourceType DetectFromFileExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".txt" => SourceType.Txt,
            ".epub" => SourceType.Epub,
            ".pdf" => SourceType.Pdf,
            ".html" or ".htm" => SourceType.Html,
            ".mhtml" or ".mht" => SourceType.Mhtml,
            _ => throw new MojingException(ErrorCode.InvalidArgument,
                $"无法识别的文件类型「{ext}」：仅支持 TXT/EPUB/PDF/HTML/MHTML。"),
        };
    }

    /// <summary>
    /// 组合入口：存在性校验 → 扩展名探测 → 打开文件流 → 解析（切分选项默认启用内置五组正则）。
    /// </summary>
    /// <exception cref="MojingException">文件不存在 → InvalidArgument；探测失败 → InvalidArgument；解析失败 → ParseMojingException。</exception>
    public async Task<ParsedDocument> ParseFileAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath))
        {
            throw new MojingException(ErrorCode.InvalidArgument,
                $"文件不存在或已被移动：{filePath}。");
        }

        var sourceType = DetectFromFileExtension(filePath); // 未知扩展名在入队前即拒绝（话术见 DetectFromFileExtension）
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            ParserIo.ChunkSize, useAsync: true); // 顺序读 + 1MB 缓冲，与分块读取口径一致
        var parser = Resolve(sourceType);
        return await parser.ParseAsync(
            new ParseRequest(sourceType, stream, Path.GetFileName(filePath), new ChapterSplitOptions(Enabled: true)),
            ct);
    }
}
