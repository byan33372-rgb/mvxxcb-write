using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 卷章树服务契约（Agent 04 阶段 3 新增提案，待 Architecture/04 §3 补登记）：写作台左侧章节树的全部数据操作。
/// 职责：树装载、卷/章创建、重命名、移动排序、章节软删除（回收站 AD-055）、回收站恢复与彻底删除。
/// </summary>
/// <remarks>
/// 删除语义（AD-055 + Database/02 删除策略）：章=软删除（deleted_at，版本/批注随行保留）；
/// 卷=物理删除（Chapter.volume_id ON DELETE SET NULL，章自动转未分卷，Security/02 确认矩阵由 UI 保证）。
/// 回收站内"彻底删除"前若该章无任何快照，强制先落 Manual 快照（Modules/09 §7.1 版本兜底语义）。
/// </remarks>
public interface IChapterTreeService
{
    /// <summary>
    /// 装载卷章树（排除回收站章节；按卷 sort_order → 章 sort_order → id 稳定排序的扁平有序列表）。
    /// </summary>
    Task<IReadOnlyList<ChapterNodeDto>> GetTreeAsync(CancellationToken ct);

    /// <summary>
    /// 新建卷（追加到卷序末尾：sort_order = max+1）。
    /// </summary>
    /// <param name="title">卷名（非空）。</param>
    /// <returns>新卷主键。</returns>
    /// <exception cref="MojingException">卷名为空白（InvalidArgument）。</exception>
    Task<int> CreateVolumeAsync(string title, CancellationToken ct);

    /// <summary>
    /// 新建章（追加到目标卷内或未分卷区序末尾：sort_order = 区内 max+1；空正文空大纲）。
    /// </summary>
    /// <param name="volumeId">目标卷 id；null=未分卷。</param>
    /// <param name="title">章名（非空）。</param>
    /// <returns>新章主键。</returns>
    /// <exception cref="MojingException">章名为空白或卷不存在（InvalidArgument）。</exception>
    Task<int> CreateChapterAsync(int? volumeId, string title, CancellationToken ct);

    /// <summary>
    /// 重命名卷或章（仅改 title，不动排序与时间语义外的任何列）。
    /// </summary>
    /// <param name="kind">节点种类（卷/章）。</param>
    /// <param name="id">节点主键。</param>
    /// <param name="newTitle">新标题（非空）。</param>
    /// <exception cref="MojingException">标题空白（InvalidArgument）；节点不存在（ChapterNotFound/InvalidArgument）。</exception>
    Task RenameAsync(ChapterNodeKind kind, int id, string newTitle, CancellationToken ct);

    /// <summary>
    /// 移动/排序：章可跨卷移动（newVolumeId 指定新卷，null=移入未分卷区），卷仅调整 sort_order。
    /// 拖拽排序的最终序值由 UI 计算后传入（服务只做赋值，不做邻位重算）。
    /// </summary>
    /// <param name="kind">节点种类（卷/章）。</param>
    /// <param name="id">节点主键。</param>
    /// <param name="newVolumeId">新父卷 id（仅章生效；卷传入忽略为 null）；null=未分卷区。</param>
    /// <param name="newSortOrder">新排序值。</param>
    /// <exception cref="MojingException">节点不存在（ChapterNotFound/InvalidArgument）。</exception>
    Task MoveReorderAsync(ChapterNodeKind kind, int id, int? newVolumeId, int newSortOrder, CancellationToken ct);

    /// <summary>
    /// 删除到回收站：章=软删除 deleted_at=now（AD-055）；卷=物理删除并令旗下章转未分卷（SET NULL）。
    /// </summary>
    /// <param name="kind">节点种类（卷/章）。</param>
    /// <param name="id">节点主键。</param>
    /// <exception cref="MojingException">节点不存在或章已在回收站（ChapterNotFound）。</exception>
    Task DeleteToRecycleAsync(ChapterNodeKind kind, int id, CancellationToken ct);

    /// <summary>
    /// 从回收站恢复章节（deleted_at 置 NULL；与 IChapterDocumentService.RestoreRecycledAsync 同语义，树侧入口）。
    /// </summary>
    /// <exception cref="MojingException">章节不在回收站（ChapterNotFound）。</exception>
    Task RestoreFromRecycleAsync(int chapterId, CancellationToken ct);

    /// <summary>
    /// 彻底删除回收站内的指定章节（物理删除；版本/批注随级联清除）。
    /// 删除前若该章尚无任何快照，强制先落 Manual 快照兜底并登记 OperationLog（Modules/09 §7.1）。
    /// </summary>
    /// <param name="chapterId">章节主键（必须处于回收站）。</param>
    /// <exception cref="MojingException">章节不存在或不在回收站（InvalidArgument/ChapterNotFound）。</exception>
    Task PurgeRecycledAsync(int chapterId, CancellationToken ct);
}
