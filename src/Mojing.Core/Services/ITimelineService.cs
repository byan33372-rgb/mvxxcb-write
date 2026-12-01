using Mojing.Core.Dtos;
using Mojing.Core.Enums;

namespace Mojing.Core.Services;

/// <summary>
/// 时间线服务契约（Architecture/04 §2 权威签名；A07 时间线，Modules/06 定稿）。
/// 全部异步；失败一律抛 <see cref="MojingException"/>（错误码 + 中文话术），禁止裸抛第三方异常。
/// 时间原文原样落库永不改写；排序键由 <see cref="ITimeKeyResolver"/> 解析，解析失败入待定区哨兵 0（AD-026）。
/// </summary>
public interface ITimelineService
{
    // ---- 纪元（虚构历法分组，只排序不校验） ----

    /// <summary>列出全部纪元（按 sort_order → id 稳定排序）。</summary>
    Task<IReadOnlyList<StoryEraDto>> GetErasAsync(CancellationToken ct);

    /// <summary>重命名纪元（v1.0.16）：同名校验（排除自身）；只改名称，事件引用不受影响。</summary>
    Task<StoryEraDto> RenameEraAsync(long eraId, string name, CancellationToken ct);

    /// <summary>删除纪元（v1.0.16）：纪元下仍有事件时拒绝（era_id NOT NULL + ON DELETE RESTRICT）。</summary>
    Task DeleteEraAsync(long eraId, CancellationToken ct);

    /// <summary>新建纪元（sortOrder ≤ 0 时自动追加到末尾）。</summary>
    /// <exception cref="MojingException">纪元名为空 / 非法（InvalidArgument）。</exception>
    Task<StoryEraDto> CreateEraAsync(string name, int sortOrder, CancellationToken ct);

    /// <summary>
    /// 重排纪元：按传入顺序重编 sort_order（1..N），并单事务批量重算受影响纪元全部事件的 story_sort_key 纪元段。
    /// 未列入清单的纪元按旧序追加在后；key=0（待定区）事件保持哨兵不动。
    /// </summary>
    /// <param name="eraIdsInOrder">目标顺序的纪元 id 清单（至少 1 项，id 必须存在）。</param>
    /// <exception cref="MojingException">清单为空 / 含不存在纪元（InvalidArgument）。</exception>
    Task ReorderErasAsync(IReadOnlyList<long> eraIdsInOrder, CancellationToken ct);

    // ---- 事件 ----

    /// <summary>按过滤条件查询事件（eraIds/arcIds/entryIds/排序键区间下推 SQL；按 story_sort_key → id 升序）。</summary>
    Task<IReadOnlyList<TimelineEventDto>> GetEventsAsync(TimelineFilter filter, CancellationToken ct);

    /// <summary>
    /// 新建事件：解析排序键（era_seq 取纪元当前 sort_order；相对时间按锚点键 + 偏移），保存事务提交后广播 TimelineChangedMessage。
    /// </summary>
    /// <exception cref="MojingException">标题为空 / 纪元或泳道或挂载章不存在（InvalidArgument）。</exception>
    Task<TimelineEventDto> CreateEventAsync(TimelineEventEditDto edit, CancellationToken ct);

    /// <summary>
    /// 更新事件：原文变更即重解析排序键；原文未变仅换纪元时只重算纪元段（不重推时间语义）。
    /// </summary>
    /// <exception cref="MojingException">事件/纪元/泳道/挂载章不存在（InvalidArgument）。</exception>
    Task UpdateEventAsync(long eventId, TimelineEventEditDto edit, CancellationToken ct);

    /// <summary>删除事件（TimelineEventLink 级联清除；挂载章保留仅解除挂载，M6 §5.1）。</summary>
    /// <exception cref="MojingException">事件不存在（InvalidArgument）。</exception>
    Task DeleteEventAsync(long eventId, CancellationToken ct);

    /// <summary>
    /// 解析预览（不落库）：把时间原文折算为排序键，供编辑面板即时预览"解析为 …/进入待定区"。
    /// 锚点事件键与锚点纪元序由服务查库传入；无锚点且原文为相对表达 → 返回 0（待定区）。
    /// </summary>
    Task<long> ResolveSortKeyAsync(string? storyTimeRaw, long? anchorEventId, CancellationToken ct);

    // ---- 事件↔词条联动（AD-012；词条内容恒联表读现值，不复制） ----

    /// <summary>关联词条（同事件+词条+角色重复关联幂等跳过）。</summary>
    /// <exception cref="MojingException">事件不存在（InvalidArgument）/ 词条不存在（EntryNotFound）。</exception>
    Task LinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct);

    /// <summary>解除词条关联（未关联时幂等跳过）。</summary>
    /// <exception cref="MojingException">事件不存在（InvalidArgument）/ 词条不存在（EntryNotFound）。</exception>
    Task UnlinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct);

    /// <summary>列出事件关联的全部词条（全部 role，按 role → 词条名排序）。</summary>
    /// <exception cref="MojingException">事件不存在（InvalidArgument）。</exception>
    Task<IReadOnlyList<EntryBriefDto>> GetLinkedEntriesAsync(long eventId, CancellationToken ct);
}
