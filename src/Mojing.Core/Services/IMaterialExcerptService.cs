using Mojing.Core.Enums;

namespace Mojing.Core.Services;

/// <summary>
/// 素材摘录 DTO（Architecture/04 §3 ExcerptDto；列集对齐 Database/02 §3 MaterialExcerpt 表）。
/// 摘录为 AD-040 一等公民：独立编辑/打标/收藏/删除；插入正文优先从摘录进行。
/// </summary>
/// <param name="Id">摘录主键。</param>
/// <param name="MaterialId">挂靠素材主键（DDL NOT NULL，删素材级联删摘录）。</param>
/// <param name="Title">摘录标题（默认取选区首行 ≤20 字）。</param>
/// <param name="ContentText">摘录正文（独立副本，与素材全文解耦；上限 64 KB）。</param>
/// <param name="PositionRef">位置引用（A05 定稿语法 &lt;anchor&gt;[@&lt;start&gt;-&lt;end&gt;]，anchor ∈ pdf:p/epub:s/txt:c/clip:/manual；
/// start-end 为相对素材 content_text 的 UTF-16 char 索引，0 基）。用户不可改。</param>
/// <param name="Favorite">收藏标记（素材与摘录独立收藏，AD-048）。</param>
/// <param name="Tags">标签名列表（MaterialExcerptTagLink）。</param>
/// <param name="CreatedAtUtc">创建时间（ISO-8601 UTC）。</param>
/// <param name="UpdatedAtUtc">最近更新时间（ISO-8601 UTC）。</param>
public sealed record ExcerptDto(
    long Id,
    long MaterialId,
    string Title,
    string ContentText,
    string PositionRef,
    bool Favorite,
    IReadOnlyList<string> Tags,
    string CreatedAtUtc,
    string UpdatedAtUtc);

/// <summary>
/// 摘录查询条件（Modules/03 §11）。摘录量级小，关键词走 LIKE 不建 FTS（Modules/03 §8.2）。
/// </summary>
/// <param name="Keyword">关键词（对 title + content_text LIKE）。</param>
/// <param name="TagNames">标签过滤（多选交集）。</param>
/// <param name="FavoriteOnly">仅收藏。</param>
/// <param name="MaterialId">限定素材（null = 全部）。</param>
/// <param name="Offset">分页偏移。</param>
/// <param name="Limit">分页大小。</param>
public sealed record ExcerptQuery(
    string? Keyword,
    IReadOnlyList<string>? TagNames,
    bool? FavoriteOnly,
    long? MaterialId,
    int Offset,
    int Limit);

/// <summary>
/// 素材摘录服务契约（Architecture/04 §3 权威签名 + Modules/03 §11 ListAsync/SetFavorite/Reparent 增量）。
/// 实现：Mojing.Data.Services.MaterialExcerptService。
/// </summary>
public interface IMaterialExcerptService
{
    /// <summary>
    /// 从素材选区创建摘录：按 start/end（UTF-16 char 索引，0 基）从素材 content_text 截取独立副本。
    /// </summary>
    /// <param name="materialId">素材主键。</param>
    /// <param name="start">起始偏移（0 基，越界自动钳制）。</param>
    /// <param name="end">结束偏移（≥start，越界自动钳制到文末）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound；截取超 64KB → InvalidArgument。</exception>
    Task<ExcerptDto> CreateFromMaterialAsync(long materialId, int start, int end, CancellationToken ct);

    /// <summary>
    /// 剪贴板摘录（Architecture/04 §3 权威签名）：内容经 <see cref="IClipboardSource"/> 注入；
    /// 先落 source_type=Clipboard 挂靠素材（Modules/03 §8.1），摘录挂其下。
    /// </summary>
    Task<ExcerptDto> CreateFromClipboardAsync(CancellationToken ct);

    /// <summary>
    /// 剪贴板摘录重载（Modules/03 §11）：UI 层已取好文本时直接传入。
    /// </summary>
    /// <param name="contentText">剪贴板文本（空 → ClipboardEmpty）。</param>
    /// <param name="title">可指定标题（null 自动取首行 ≤20 字）。</param>
    /// <param name="ct">取消令牌。</param>
    Task<ExcerptDto> CreateFromClipboardAsync(string contentText, string? title, CancellationToken ct);

    /// <summary>
    /// 更新摘录（title/content_text/favorite；position_ref 用户不可改，保证来源追溯完整性，Modules/03 §8.2）。
    /// </summary>
    Task<ExcerptDto> UpdateAsync(ExcerptDto excerpt, CancellationToken ct);

    /// <summary>删除摘录（不影响素材原文）。</summary>
    Task DeleteAsync(long excerptId, CancellationToken ct);

    /// <summary>转挂素材（"保留摘录"级联保护：删素材前先批量 Reparent 到"手动便签"，内容不变，Modules/03 §8.2）。</summary>
    Task ReparentAsync(long excerptId, long newMaterialId, CancellationToken ct);

    /// <summary>摘录列表查询（关键词 LIKE / 标签 / 仅收藏 / 限定素材 / 分页；收藏置顶 + 创建时间倒序）。</summary>
    Task<IReadOnlyList<ExcerptDto>> ListAsync(ExcerptQuery query, CancellationToken ct);

    /// <summary>给摘录挂标签（标签池与素材共用，不存在则自动创建；幂等）。</summary>
    Task LinkTagAsync(long excerptId, string tagName, CancellationToken ct);

    /// <summary>给摘录摘标签（未挂载时静默返回）。</summary>
    Task UnlinkTagAsync(long excerptId, string tagName, CancellationToken ct);

    /// <summary>设置摘录收藏标记（AD-048）。</summary>
    Task SetFavoriteAsync(long excerptId, bool favorite, CancellationToken ct);

    /// <summary>构建摘录插入载荷（供 A03 抽屉：整条插入 + 溯源 JSON 含 excerptId/positionRef）。</summary>
    Task<InsertPayload> BuildInsertPayloadAsync(long excerptId, CancellationToken ct);
}
