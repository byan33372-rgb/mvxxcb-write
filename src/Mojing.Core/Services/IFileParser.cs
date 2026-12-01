using Mojing.Core.Enums;
using Mojing.Core.Parsing;

namespace Mojing.Core.Services;

/// <summary>
/// 单格式文件解析器契约（Archive_M0/05 §8 权威签名；Architecture/04 §3）。
/// 实现位于 Mojing.Parsing（每种 SourceType 一个实现）；实现不得引用 WPF/网络类型（离线红线）。
/// </summary>
public interface IFileParser
{
    /// <summary>本解析器支持的素材来源类型（注册进 <see cref="IParserRegistry"/> 的分发键）。</summary>
    SourceType SupportedType { get; }

    /// <summary>
    /// 解析流内容为统一文档模型。
    /// </summary>
    /// <param name="request">解析请求（流生存期由调用方负责；解析器只读不关闭）。</param>
    /// <param name="ct">取消令牌（解析内部逐块/逐页/逐条目检查）。</param>
    /// <returns>统一解析结果（章节已按来源结构或切分规则组织）。</returns>
    /// <exception cref="Parsing.ParseMojingException">解析失败（错误码 + 中文话术，不返回半成品）。</exception>
    Task<ParsedDocument> ParseAsync(ParseRequest request, CancellationToken ct);
}
