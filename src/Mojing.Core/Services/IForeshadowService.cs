using Mojing.Core.Dtos;
using Mojing.Core.Enums;

namespace Mojing.Core.Services;

/// <summary>
/// 伏笔台账服务契约（Architecture/04 §2 权威签名；A07 剧情板伏笔页签，Modules/07 §5 定稿）。
/// 五态状态机（AD-046）：Planned→Planted→PendingPayoff→PaidOff 单向流转；违规跳级一律拒绝；
/// PaidOff 必须 payoff_chapter_id、Abandoned 必须 note、回退留审计于 note。
/// 全部异步；失败抛 <see cref="MojingException"/>（错误码 + 中文话术）。
/// </summary>
public interface IForeshadowService
{
    /// <summary>列出伏笔（status 为 null 查全部；按 id 升序）。</summary>
    /// <param name="status">状态过滤；null = 不过滤。</param>
    Task<IReadOnlyList<ForeshadowDto>> GetListAsync(ForeshadowStatus? status, CancellationToken ct);

    /// <summary>
    /// 新建伏笔（起步 Planned；plant_chapter_id 必填——作者登记"埋在哪一章"，服务校验章节存在）。
    /// </summary>
    /// <exception cref="MojingException">名称为空 / 未填埋设章 / 章节不存在（InvalidArgument）。</exception>
    Task<ForeshadowDto> CreateAsync(ForeshadowEditDto edit, CancellationToken ct);

    /// <summary>
    /// 编辑伏笔基础信息（标题/内容设计/预计回收章）：仅允许 Planned/Planted/PendingPayoff 三态改写；
    /// PaidOff/Abandoned 已定案，拒绝改写并抛 InvalidArgument。不改状态、不改 note 审计历史、不改埋设章。
    /// </summary>
    /// <param name="foreshadowId">伏笔主键。</param>
    /// <param name="title">新标题（必填非空白）。</param>
    /// <param name="description">新内容设计（null 视为清空为空串）。</param>
    /// <param name="expectedPayoffChapterId">新预计回收章 id（null=清除预计；非空时校验章节存在）。</param>
    /// <exception cref="MojingException">伏笔不存在 / 标题为空 / 终态拒绝改写 / 预计回收章不存在（InvalidArgument）。</exception>
    Task UpdateAsync(long foreshadowId, string title, string description, long? expectedPayoffChapterId, CancellationToken ct);

    /// <summary>
    /// 标记已埋设：Planned→Planted（正向）；PendingPayoff→Planted（回退，note 追加审计）；
    /// Abandoned→Planted（救回，note 追加审计）。
    /// </summary>
    /// <param name="auditNote">回退/救回时的补充说明（正向流转可为 null）。</param>
    /// <exception cref="MojingException">伏笔不存在或当前状态不允许该流转（InvalidArgument）。</exception>
    Task MarkPlantedAsync(long id, string? auditNote, CancellationToken ct);

    /// <summary>
    /// 标记待回收：Planted→PendingPayoff（正向）；PaidOff→PendingPayoff（回退，note 强制追加审计）；
    /// Abandoned→PendingPayoff（救回，note 追加审计）。
    /// </summary>
    /// <param name="auditNote">说明（PaidOff 回退时即留空也自动追加时间戳审计行）。</param>
    /// <exception cref="MojingException">伏笔不存在或当前状态不允许该流转（InvalidArgument）。</exception>
    Task MarkPendingPayoffAsync(long id, string? auditNote, CancellationToken ct);

    /// <summary>
    /// 标记已回收：Planted/PendingPayoff→PaidOff（payoff_chapter_id 必填，与状态同事务落库）。
    /// Planned 直接标记为跳级违规拒绝（必须先经 Planted，Modules/07 §5.2 红线）。
    /// </summary>
    /// <exception cref="MojingException">伏笔不存在 / 状态不允许 / 未填回收章 / 回收章不存在（InvalidArgument）。</exception>
    Task MarkPaidAsync(long id, long payoffChapterId, CancellationToken ct);

    /// <summary>
    /// 废弃：Planted/PendingPayoff→Abandoned；note 必填说明原因（空串拒绝），时间戳追加写不覆盖。
    /// </summary>
    /// <exception cref="MojingException">伏笔不存在 / 状态不允许 / 原因为空（InvalidArgument）。</exception>
    Task MarkDroppedAsync(long id, string note, CancellationToken ct);

    /// <summary>
    /// 未回收伏笔盘点（P-05，被动检查不弹窗）：status=Planted/PendingPayoff 且埋设章之后叙事已推进 ≥ minGapChapters 章。
    /// </summary>
    /// <param name="minGapChapters">推进章数阈值（默认 10；Preference plot.foreshadow_reminder_gap 可设）。</param>
    Task<IReadOnlyList<ForeshadowDto>> GetUnpaidRemindersAsync(int minGapChapters, CancellationToken ct);

    // ---- 伏笔↔词条关联（ForeshadowEntryLink，AD-061） ----

    /// <summary>关联词条（多为人物/物品；重复关联幂等跳过）。</summary>
    /// <exception cref="MojingException">伏笔不存在（InvalidArgument）/ 词条不存在（EntryNotFound）。</exception>
    Task LinkEntryAsync(long id, long entryId, CancellationToken ct);

    /// <summary>解除词条关联（未关联幂等跳过）。</summary>
    /// <exception cref="MojingException">伏笔不存在（InvalidArgument）/ 词条不存在（EntryNotFound）。</exception>
    Task UnlinkEntryAsync(long id, long entryId, CancellationToken ct);
}
