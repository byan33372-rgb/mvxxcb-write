using Mojing.Core.Enums;

namespace Mojing.Core.Parsing;

/// <summary>
/// 统一解析输出契约（Archive_M0/05_File_Parsing_Design.md §2 权威底稿）。
/// 所有解析器产出同一模型；解析失败一律抛 <see cref="ParseMojingException"/>，不返回半成品。
/// 所属 Mojing.Core.Parsing；被 Mojing.Parsing 各解析器填充、Mojing.Data 导入队列消费。
/// </summary>
/// <param name="Title">文档标题（TXT=文件名去扩展名；EPUB=dc:title；PDF=Information.Title；HTML=title/首个 h1）。</param>
/// <param name="Author">作者（可空；EPUB=dc:creator、PDF=Information.Author，其余来源为 null）。</param>
/// <param name="Chapters">章节列表（按序；未切分时恰一个元素承载全文）。</param>
/// <param name="Diagnostics">诊断信息（状态/编码/警告集合）。</param>
public sealed record ParsedDocument(
    string Title,
    string? Author,
    IReadOnlyList<ParsedChapter> Chapters,
    ParseDiagnostics Diagnostics);

/// <summary>
/// 解析后的单章内容（Archive_M0/05 §2）。章节结构仅用于导入预览与溯源展示；
/// 「解析结果直接导入正文章节」属 P2 扩展能力（AD-027 暂缓），v1 导入只落素材库。
/// </summary>
/// <param name="Title">章节标题（切分命中的标题行或来源结构标题；单章时与文档标题一致）。</param>
/// <param name="BodyText">章节正文（不含标题行；已完成控制字符清洗与 CRLF→LF 归一）。</param>
public sealed record ParsedChapter(string Title, string BodyText);

/// <summary>
/// 解析诊断信息（Archive_M0/05 §2）：状态、实际使用的编码名、非致命警告集合。
/// </summary>
/// <param name="Status">解析状态（Ok/Degraded；Failed 以异常表达不进入此字段）。</param>
/// <param name="EncodingUsed">实际使用的编码名称（如 UTF-8 / GB18030 / UTF-16LE）；二进制格式解析器为 null。</param>
/// <param name="Warnings">非致命警告（中文话术；如"忽略二进制条目 N 个"、"内容已截断"）。</param>
public sealed record ParseDiagnostics(ParseStatus Status, string? EncodingUsed, IReadOnlyList<string> Warnings);

/// <summary>
/// 章节切分选项（Archive_M0/05 §3）。v1 仅暴露启用开关与自定义正则（优先级最高）；
/// Preference.parsing.chapter_patterns 持久化与内置库增删改属 P2 能力。
/// </summary>
/// <param name="Enabled">是否启用章节切分（false 时整篇记为单章；剪贴板路径恒不切分，M0 §1.6）。</param>
/// <param name="CustomPatterns">调用方追加的自定义正则（行首锚定、Multiline 语义；按优先级排在内置五组之前）。</param>
public sealed record ChapterSplitOptions(bool Enabled = true, IReadOnlyList<string>? CustomPatterns = null);

/// <summary>
/// 解析请求（Archive_M0/05 §8 权威签名）：调用方负责流的生存期与关闭（解析器只读不关闭）。
/// </summary>
/// <param name="SourceType">素材来源类型（决定分发到哪个解析器）。</param>
/// <param name="Content">待解析内容流（位置应为 0）。</param>
/// <param name="FileName">原始文件名（用于标题推导与类型提示；剪贴板路径传 "clipboard-html"/"clipboard-text"）。</param>
/// <param name="SplitOptions">章节切分选项（TXT 生效；EPUB 按 spine 结构成章；其余单章）。</param>
public sealed record ParseRequest(
    SourceType SourceType,
    Stream Content,
    string? FileName,
    ChapterSplitOptions SplitOptions);

/// <summary>
/// 解析专用业务异常（Architecture/06：第三方/解析异常必须转译为错误码 + 中文话术，禁止裸抛）。
/// </summary>
/// <remarks>
/// 偏差登记（待 A00 裁决）：底稿约定"解析错误一律转 MojingException(ParseErrorCode)"，但
/// <see cref="Mojing.MojingException"/> 为 sealed 且构造器仅接受通用 <see cref="ErrorCode"/> 枚举——
/// 既无法派生也无法承载独立的 ParseErrorCode 枚举，且本任务禁止修改 Mojing.Core 既有文件。
/// 故解析错误改抛本类（直接派生 Exception，携带 <see cref="ParseCode"/> + 中文话术），
/// 导入队列对 ParseMojingException 与 MojingException 均收口为 Failed 态；VM 层直接展示 UserMessage。
/// </remarks>
public sealed class ParseMojingException : Exception
{
    /// <summary>解析专用错误码（权威枚举：ParseErrorCode，Architecture/04 §2 登记）。</summary>
    public ParseErrorCode ParseCode { get; }

    /// <summary>中文用户可读消息，可直接展示给作者（Archive_M0/05 §4.2 话术表）。</summary>
    public string UserMessage { get; }

    /// <summary>创建解析异常。</summary>
    /// <param name="parseCode">解析专用错误码（FileEmpty/ZipCorrupt/PdfNoTextLayer 等）。</param>
    /// <param name="userMessage">中文用户话术。</param>
    /// <param name="inner">内部异常（仅写日志，不展示给用户）。</param>
    public ParseMojingException(ParseErrorCode parseCode, string userMessage, Exception? inner = null)
        : base(userMessage, inner)
    {
        ParseCode = parseCode;
        UserMessage = userMessage;
    }
}
