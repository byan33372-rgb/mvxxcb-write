using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;

namespace Mojing.Core.Services;

/// <summary>
/// 章节文档读写门面：编辑器对数据层的唯一入口（契约归口 Mojing.Core，实现于 Mojing.Data，服务 WritingDesk）。
/// 职责范围（Agent 04 阶段 3 实现口径）：正文装载与自动保存单事务（含统计累加 + 快照判定 + 保留清理 + 提交后广播）、
/// 版本快照创建/列表/取正文/对比/恢复（合并自 IManuscriptVersionService，偏差已登记）、批注读写（全列 AD-048/056）、
/// 全书正文搜索（v1 LIKE）、回收站三操作（AD-055）。
/// </summary>
/// <remarks>
/// 与 IEditorStateService 配合完成自动保存；SaveBodyAsync 提交后广播 ChapterSavedMessage 驱动重扫/统计/FTS（Architecture/05 §2）。
/// 版本能力按任务指令并入本接口（Architecture/04 §3 原为独立 IManuscriptVersionService）；DeleteAsync/UpdateMetaAsync 未纳入，M3 补登。
/// </remarks>
public interface IChapterDocumentService
{
    /// <summary>
    /// 装载一章的完整文档（正文 + 元数据 + 批注偏移由编辑器另行经 GetAnnotationsAsync 读取）。
    /// </summary>
    /// <param name="chapterId">章节主键。</param>
    /// <returns>章节文档 DTO（BodyText 为原文全文）。</returns>
    /// <exception cref="MojingException">章节不存在或已在回收站（ChapterNotFound）；未打开项目（InvalidArgument）。</exception>
    Task<ChapterDocumentDto> LoadAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 自动保存正文（不带编辑增量的简化重载；内部按空增量集处理）。
    /// </summary>
    /// <param name="chapterId">章节主键。</param>
    /// <param name="bodyText">新正文全文。</param>
    /// <param name="wordCount">新字数（非空白字符口径，编辑器计数，AD-007）。</param>
    Task SaveBodyAsync(int chapterId, string bodyText, int wordCount, CancellationToken ct);

    /// <summary>
    /// 自动保存正文（带编辑增量重载，Agent 04 偏差登记：Architecture/04 §3 原签名无 deltas）。
    /// </summary>
    /// <remarks>
    /// 单事务（BEGIN IMMEDIATE）：UPDATE Chapter(body_text/word_count/updated_at) →
    /// DailyWritingStat 当日行原子累加（AD-041：added=净正增量、deleted=净负增量）→
    /// 快照判定（距上次 Manual/Auto 快照 ≥30 分钟，或距上次快照字数净增 ≥1000 字）→
    /// 命中则 INSERT ManuscriptVersion(GZip BLOB, reason=Auto) → 超每章保留数同事务从旧到新清理 → COMMIT。
    /// 提交后经 WeakReferenceMessenger 广播 ChapterSavedMessage(chapterId, deltas)（Architecture/05 §2）。
    /// </remarks>
    /// <param name="chapterId">章节主键。</param>
    /// <param name="bodyText">新正文全文。</param>
    /// <param name="wordCount">新字数（非空白字符口径）。</param>
    /// <param name="deltas">编辑器上报的编辑增量（供批注锚点平移与下游广播；可为空数组）。</param>
    Task SaveBodyAsync(int chapterId, string bodyText, int wordCount, IReadOnlyList<OffsetDelta> deltas, CancellationToken ct);

    /// <summary>
    /// 创建版本快照（Manual 手动命名 / PreRestore 恢复前 / Import 导入前；Manual/Auto 做查重）。
    /// </summary>
    /// <param name="chapterId">章节主键。</param>
    /// <param name="body">快照正文全文（GZip 压缩落库，AD-037）。</param>
    /// <param name="name">快照显示名（自动快照传空串）。</param>
    /// <param name="note">快照备注（不含正文内容）。</param>
    /// <param name="source">快照原因（Manual/Auto/PreRestore/Import）。</param>
    /// <returns>快照主键（查重命中时返回既有最近快照 id，Modules/09 §6）。</returns>
    /// <exception cref="MojingException">章节不存在或已在回收站（ChapterNotFound）；body 为 null（InvalidArgument）。</exception>
    Task<int> CreateVersionAsync(int chapterId, string body, string name, string note, VersionSource source, CancellationToken ct);

    /// <summary>
    /// 列出某章全部版本快照（按 created_at 倒序；不含正文，正文经 GetVersionBodyAsync 解压读取）。
    /// </summary>
    Task<IReadOnlyList<VersionDto>> ListVersionsAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 解压并返回快照正文全文（供预览/对比/恢复复用；GZip/Raw 按 compression 列解释，AD-037）。
    /// </summary>
    /// <exception cref="MojingException">快照不存在（InvalidArgument）；BLOB 解压失败（InvalidArgument，含中文话术）。</exception>
    Task<string> GetVersionBodyAsync(int versionId, CancellationToken ct);

    /// <summary>
    /// 运行时对比两份快照（逐段差异：未变/新增/删除/修改 + 字数统计；结果绝不写库，AD-037）。
    /// </summary>
    /// <param name="versionAId">旧版本 id（左栏）。</param>
    /// <param name="versionBId">新版本 id（右栏）。</param>
    Task<VersionDiffDto> CompareAsync(int versionAId, int versionBId, CancellationToken ct);

    /// <summary>
    /// 恢复历史版本（Modules/09 §5 步骤 3~5）：单事务内先落 PreRestore 快照再覆盖 Chapter 三列
    /// （body_text/word_count/updated_at），随后登记 OperationLog（不含正文内容）并广播 ChapterSavedMessage（空增量=整章替换信号）。
    /// 恢复永不删除/改写任何版本行（AD-037/066 红线）。
    /// </summary>
    /// <param name="versionId">目标快照主键。</param>
    /// <exception cref="MojingException">快照不存在（InvalidArgument）；目标章节已回收（ChapterNotFound）。</exception>
    Task RestoreAsync(int versionId, CancellationToken ct);

    /// <summary>
    /// 读取某章全部批注（按 start_offset 升序；含 selected_text/status/degraded 全列，AD-048/056）。
    /// </summary>
    Task<IReadOnlyList<AnnotationDto>> GetAnnotationsAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 全量同步某章批注：按 Id upsert（Id=0 新建并回填主键），未出现在列表中的既有批注行删除（锚点修复后编辑器回存全量列表）。
    /// </summary>
    /// <returns>同步后的批注列表（按入参顺序，Id 已回填）。</returns>
    /// <exception cref="MojingException">章节不存在（ChapterNotFound）；批注偏移非法（InvalidArgument）。</exception>
    Task<IReadOnlyList<AnnotationDto>> SaveAnnotationsAsync(int chapterId, IReadOnlyList<AnnotationDto> annotations, CancellationToken ct);

    /// <summary>
    /// 全书正文搜索（v1：参数化 LIKE 逐章匹配后精确定位偏移；chapter_fts 属 M3，AD-039，偏差已登记）。
    /// </summary>
    /// <param name="keyword">搜索词（非空白）。</param>
    /// <param name="opt">搜索选项（大小写敏感/命中上限）。</param>
    /// <returns>命中列表（chapter_id + 偏移 + 片段），按章序与偏移升序，受 MaxHits 截断。</returns>
    /// <exception cref="MojingException">keyword 为空白（InvalidArgument）。</exception>
    Task<IReadOnlyList<SearchHitDto>> SearchBookAsync(string keyword, SearchOptions opt, CancellationToken ct);

    /// <summary>
    /// 章节移入回收站（软删除 deleted_at=now，AD-055；版本/批注行保留，恢复后原样可见）。
    /// </summary>
    /// <exception cref="MojingException">章节不存在或已在回收站（ChapterNotFound）。</exception>
    Task RecycleAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 从回收站恢复章节（deleted_at 置 NULL；卷归属、正文、版本、批注原样还原）。
    /// </summary>
    /// <exception cref="MojingException">章节不在回收站（ChapterNotFound）。</exception>
    Task RestoreRecycledAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 列出回收站全部章节（按 deleted_at 倒序，最近删除在前）。
    /// </summary>
    Task<IReadOnlyList<ChapterDto>> ListRecycledAsync(CancellationToken ct);
}
