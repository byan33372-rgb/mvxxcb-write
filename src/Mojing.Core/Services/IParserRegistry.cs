using Mojing.Core.Enums;
using Mojing.Core.Parsing;

namespace Mojing.Core.Services;

/// <summary>
/// 解析器注册表契约（Archive_M0/05 §8 权威签名；Architecture/04 §3）。
/// 实现位于 Mojing.Parsing：内置注册 TXT/EPUB/PDF/HTML/MHTML/剪贴板六种解析器，用 <see cref="Resolve"/> 分发。
/// </summary>
public interface IParserRegistry
{
    /// <summary>
    /// 按来源类型取解析器（分发入口）。
    /// </summary>
    /// <param name="sourceType">素材来源类型。</param>
    /// <returns>对应解析器实例。</returns>
    /// <exception cref="MojingException">未注册的类型（Unknown/Manual 等）→ InvalidArgument。</exception>
    IFileParser Resolve(SourceType sourceType);

    /// <summary>
    /// 按文件扩展名探测来源类型。
    /// </summary>
    /// <param name="fileName">文件名（含扩展名；大小写不敏感）。</param>
    /// <returns>探测到的来源类型。</returns>
    /// <exception cref="MojingException">无法识别的扩展名 → InvalidArgument（SourceType 枚举未登记 Unknown 值，
    /// 无法按底稿返回 Unknown；偏差已登记待 A00 裁决，见任务汇报）。</exception>
    SourceType DetectFromFileExtension(string fileName);

    /// <summary>
    /// 组合入口：探测 → 打开文件流 → 解析 → 切章（Archive_M0/05 §8）。
    /// </summary>
    /// <param name="filePath">文件绝对路径。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>解析结果（章节已组织）。</returns>
    /// <exception cref="MojingException">文件不存在 → InvalidArgument；解析失败 → ParseMojingException。</exception>
    Task<ParsedDocument> ParseFileAsync(string filePath, CancellationToken ct);
}
