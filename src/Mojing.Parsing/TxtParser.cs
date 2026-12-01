using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Core.Parsing;
using Mojing.Parsing.Internal;

namespace Mojing.Parsing;

/// <summary>
/// TXT 解析器（Archive_M0/05 §1.1 编码探测链）：BOM → 严格 UTF-8（前 64KB 校验）→ 严格 GB18030 →
/// Replacement 兜底（U+FFFD &gt;5% 抛 EncodingDetectFailed）；CRLF→LF；20 MB 上限；1 MB 分块读。
/// </summary>
public sealed class TxtParser : IFileParser
{
    /// <summary>TXT 文件字节上限（M0 §4.1）。</summary>
    private const long MaxBytes = 20L * 1024 * 1024;

    /// <summary>上限话术显示值。</summary>
    private const string LimitDisplay = "20 MB";

    /// <inheritdoc/>
    public SourceType SupportedType => SourceType.Txt;

    static TxtParser()
    {
        EncodingDetector.EnsureCodePages(); // GB18030 依赖 CodePages 提供方（AD-015），类型加载时确保注册
    }

    /// <summary>
    /// 解析 TXT：整读（分块，上限内）→ 编码探测链解码 → 清洗 → 按切分选项组织章节。
    /// </summary>
    /// <exception cref="ParseMojingException">FileEmpty / FileTooLarge / EncodingDetectFailed / Cancelled。</exception>
    public async Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct)
    {
        var data = await ParserIo.ReadAllCappedAsync(request.Content, MaxBytes, LimitDisplay, ct);
        if (data.Length == 0)
        {
            // 空文件前置判定：0 字节直接拒绝，不进入编码链（M0 §4.2）
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var decoded = EncodingDetector.Decode(data); // 探测链：BOM→UTF-8→GB18030→兜底（乱码/兜底内部处理）
        ct.ThrowIfCancellationRequested();           // 解码完成后再次确认未被取消

        var text = decoded.Text;
        if (ParserIo.IsBlank(text))
        {
            throw new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        var chapters = ChapterSplitter.Split(text, TitleFromFileName(request.FileName), request.SplitOptions);
        var status = decoded.Degraded ? ParseStatus.Degraded : ParseStatus.Ok;
        var warnings = decoded.Warning is null ? Array.Empty<string>() : [decoded.Warning];
        return new ParsedDocument(TitleFromFileName(request.FileName), null, chapters,
            new ParseDiagnostics(status, decoded.EncodingName, warnings));
    }

    /// <summary>标题推导：文件名去扩展名；缺失时回退"未命名文本"。</summary>
    internal static string TitleFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "未命名文本";
        }

        return System.IO.Path.GetFileNameWithoutExtension(fileName.Trim());
    }
}
