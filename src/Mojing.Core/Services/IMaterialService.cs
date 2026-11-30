using Mojing.Core.Enums;
using Mojing.Core.Parsing;

namespace Mojing.Core.Services;

/// <summary>
/// 素材行 DTO（列集对齐 Database/02 §3 Material 表）。
/// </summary>
/// <param name="Id">素材主键。</param>
/// <param name="Title">素材标题。</param>
/// <param name="SourceType">来源类型（Material.source_type CHECK 锁定值）。</param>
/// <param name="OriginRef">来源定位：文件绝对路径或 clipboard://&lt;导入时刻 ISO-8601 UTC&gt;（M0 §6 溯源规则）。</param>
/// <param name="ContentText">素材全文（落库上限 2 MB，超出截断记 Warning，M0 §4.1）。</param>
/// <param name="Favorite">收藏标记（AD-048）。</param>
/// <param name="SourceSha256">导入指纹（文件=流式 SHA-256；剪贴板=文本 UTF-8 字节 SHA-256；手动素材为 null，AD-063）。</param>
/// <param name="CreatedAtUtc">导入时间（ISO-8601 UTC，AD-004）。</param>
/// <param name="UpdatedAtUtc">最近更新时间（ISO-8601 UTC）。</param>
public sealed record MaterialDto(
    long Id,
    string Title,
    SourceType SourceType,
    string OriginRef,
    string ContentText,
    bool Favorite,
    string? SourceSha256,
    string CreatedAtUtc,
    string UpdatedAtUtc);

/// <summary>
/// 插入正文载荷（M0 §6）：Text 插入编辑器光标处；TracingJson 写入 Annotation.note_text
/// （kind=MaterialRef 溯源批注，AD-014）。供 A03 编辑器经 BuildInsertPayloadAsync 取用。
/// </summary>
/// <param name="MaterialId">来源素材主键。</param>
/// <param name="Title">素材标题（溯源展示）。</param>
/// <param name="Text">待插入文本（已控制字符清洗）。</param>
/// <param name="OriginRef">来源定位快照。</param>
/// <param name="TracingJson">溯源 JSON 快照（materialId/title/originRef/insertedAt；摘录另含 excerptId/positionRef）。</param>
public sealed record InsertPayload(long MaterialId, string Title, string Text, string OriginRef, string TracingJson);

/// <summary>
/// 重复导入检测结果（Modules/03 §5/§11）：指纹精确命中 + 同名素材列表。
/// </summary>
/// <param name="FingerprintHit">source_sha256 精确命中已存在素材（空指纹不参与比对，容错历史数据）。</param>
/// <param name="SameTitleMaterials">与待导入标题同名的既有素材（同名仅提示不阻止，Modules/03 §5）。</param>
public sealed record DuplicateCheckResult(bool FingerprintHit, IReadOnlyList<MaterialDto> SameTitleMaterials);

/// <summary>
/// 导入预览单章信息（Modules/03 §3.2 流水线第 [4] 步展示：标题 + 字数）。
/// </summary>
/// <param name="Title">章节标题。</param>
/// <param name="CharCount">章节正文字符数（UTF-16 口径）。</param>
public sealed record MaterialChapterPreview(string Title, int CharCount);

/// <summary>
/// 导入预览结果（Modules/03 §3.2 流水线 [2][3][4] 步聚合，不落库）。
/// </summary>
/// <param name="FileName">原始文件名。</param>
/// <param name="SourceType">探测到的来源类型。</param>
/// <param name="SourceSha256">源文件流式 SHA-256（hex 小写）。</param>
/// <param name="Title">建议素材标题（来自解析结果）。</param>
/// <param name="Chapters">切章预览（标题 + 字数；单章时一个元素）。</param>
/// <param name="TotalChars">全文总字符数。</param>
/// <param name="FingerprintHit">指纹命中已存在素材（提示用户跳过/仍导入，Modules/03 §5）。</param>
/// <param name="SameTitleMaterials">同名既有素材列表（同名提示不阻止导入）。</param>
/// <param name="Parsed">解析结果全文（预览确认后转 ImportParsedRequest 落库）。</param>
public sealed record MaterialImportPreview(
    string FileName,
    SourceType SourceType,
    string SourceSha256,
    string Title,
    IReadOnlyList<MaterialChapterPreview> Chapters,
    int TotalChars,
    bool FingerprintHit,
    IReadOnlyList<MaterialDto> SameTitleMaterials,
    ParsedDocument Parsed);

/// <summary>
/// 导入落库请求（Modules/03 §3.2 流水线第 [5] 步：预览确认后由导入队列提交）。
/// </summary>
/// <param name="Title">素材标题。</param>
/// <param name="SourceType">来源类型。</param>
/// <param name="OriginRef">来源定位（文件绝对路径或 clipboard://&lt;时刻&gt;）。</param>
/// <param name="ContentText">素材全文（>2 MB 服务端截断并记 Warning）。</param>
/// <param name="SourceSha256">导入指纹（hex 小写；null 不落指纹）。</param>
public sealed record MaterialImportRequest(
    string Title,
    SourceType SourceType,
    string OriginRef,
    string ContentText,
    string? SourceSha256);

/// <summary>
/// 素材库服务契约（Architecture/04 §3 + Archive_M0/05 §8 组合）。
/// 实现：Mojing.Data.Services.MaterialService。全部离线；FTS 同步随导入/编辑/删除走（M0 §5）。
/// </summary>
public interface IMaterialService
{
    /// <summary>
    /// 导入预览：流式指纹 → 解析 → 重复检测，全部不落库（Modules/03 §3.2 流水线 [1][2][3][4]）。
    /// </summary>
    /// <param name="filePath">文件绝对路径。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>预览结果（含切章列表与重复提示）。</returns>
    /// <exception cref="MojingException">文件不存在 → InvalidArgument；解析失败 → ParseMojingException。</exception>
    Task<MaterialImportPreview> ImportPreviewAsync(string filePath, CancellationToken ct);

    /// <summary>
    /// 直接导入文件（M0 §8 权威签名）：解析 → 落库 → FTS 同步 → 广播；指纹命中时仍导入副本（"仍导入"语义）。
    /// 常规导入请走 IMaterialImportService 队列（重复默认跳过）。
    /// </summary>
    Task<MaterialDto> ImportFileAsync(string filePath, CancellationToken ct);

    /// <summary>
    /// 纯文本导入（M0 §8 权威签名；剪贴板/文本路径）：标题取首行 ≤20 字。
    /// </summary>
    /// <param name="rawText">文本内容（空文本 → ClipboardEmpty/FileEmpty 话术拒绝）。</param>
    /// <param name="sourceType">来源类型（Clipboard/Manual）。</param>
    /// <param name="originRef">来源定位（剪贴板传 clipboard://&lt;导入时刻 ISO-8601 UTC&gt;）。</param>
    /// <param name="ct">取消令牌。</param>
    Task<MaterialDto> ImportTextAsync(string rawText, SourceType sourceType, string? originRef, CancellationToken ct);

    /// <summary>
    /// 预览确认后落库（Modules/03 §3.2 流水线 [5]）：单事务写 Material + FTS 行 → 广播 MaterialChanged。
    /// </summary>
    Task<MaterialDto> ImportParsedAsync(MaterialImportRequest request, CancellationToken ct);

    /// <summary>
    /// 素材检索：material_fts trigram MATCH 优先；查询词 &lt;3 字符降级 LIKE（Architecture/05 §5）；
    /// 查询词双引号转义为短语防注入；tagNames 非空时按标签过滤。
    /// </summary>
    /// <param name="keyword">查询词（null/空白返回默认序列：收藏置顶 + 导入时间倒序）。</param>
    /// <param name="tagNames">标签过滤（null/空 = 不过滤）。</param>
    /// <param name="limit">返回上限。</param>
    /// <param name="ct">取消令牌。</param>
    Task<IReadOnlyList<MaterialDto>> SearchAsync(string keyword, IReadOnlyList<string>? tagNames, int limit, CancellationToken ct);

    /// <summary>
    /// 更新素材（title/content_text/favorite）：单事务 + FTS 行同步 + 广播 MaterialChanged(Updated)。
    /// </summary>
    Task<MaterialDto> UpdateAsync(MaterialDto material, CancellationToken ct);

    /// <summary>
    /// 删除素材（级联清除摘录与标签关联，Database/02 §3）：单事务删行 + 删 FTS 行 + 广播 MaterialChanged(Deleted)。
    /// </summary>
    Task DeleteAsync(long materialId, CancellationToken ct);

    /// <summary>列出全部标签名（按关联素材数倒序，供标签导航栏）。</summary>
    Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken ct);

    /// <summary>给素材挂标签（标签不存在则自动创建；重复挂载幂等）。</summary>
    Task LinkTagAsync(long materialId, string tagName, CancellationToken ct);

    /// <summary>给素材摘标签（标签不存在或未挂载时静默返回）。</summary>
    Task UnlinkTagAsync(long materialId, string tagName, CancellationToken ct);

    /// <summary>
    /// 构建插入载荷（供 A03 编辑器/抽屉）：Text 为素材全文；TracingJson 为溯源快照（M0 §6）。
    /// </summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound。</exception>
    Task<InsertPayload> BuildInsertPayloadAsync(long materialId, CancellationToken ct);

    /// <summary>
    /// FTS 索引对账重建（启动对账/手动重建入口，M0 §5）：按行数比对补建缺失行、清除孤儿行。
    /// </summary>
    Task RefreshSearchIndexAsync(CancellationToken ct);

    /// <summary>重复检测（Modules/03 §11）：指纹命中判定 + 同名素材列表。</summary>
    Task<DuplicateCheckResult> CheckDuplicateAsync(string sourceSha256, string title, CancellationToken ct);
}
