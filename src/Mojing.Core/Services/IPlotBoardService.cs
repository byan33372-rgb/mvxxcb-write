using Mojing.Core.Dtos;
using Mojing.Core.Enums;

namespace Mojing.Core.Services;

/// <summary>
/// 剧情规划服务契约（Architecture/04 §2 权威签名；A07 剧情板，Modules/07 定稿）。
/// 看板与列表全部读真实数据库；任何流转/挂载操作必须落库后才成立（数据红线，Modules/07 §6.2）。
/// 全部异步；失败抛 <see cref="MojingException"/>（错误码 + 中文话术）。
/// </summary>
public interface IPlotBoardService
{
    // ---- 故事线（Storyline→StoryArc；"类型"为预设模板不落库，AD-035） ----

    /// <summary>列出全部故事线（含旗下卡片数；按 id 升序）。</summary>
    Task<IReadOnlyList<StoryArcDto>> GetArcsAsync(CancellationToken ct);

    /// <summary>
    /// 新建故事线：kind 仅作预设模板（缺省名/色板预填 + 写操作日志），不落库任何 kind 列（Modules/07 §3）。
    /// </summary>
    /// <param name="name">故事线名（必填）。</param>
    /// <param name="color">色块 HEX；null 时按 kind 取推荐预设色。</param>
    /// <param name="kind">故事线种类预设（Main/Sub/Growth/Romance/Conflict/Custom）。</param>
    /// <exception cref="MojingException">名称为空（InvalidArgument）。</exception>
    Task<StoryArcDto> CreateArcAsync(string name, string? color, StoryArcKind kind, CancellationToken ct);

    // ---- 剧情卡（PlotCard 四态看板，AD-010） ----

    /// <summary>列出剧情卡（arcId 为 null 查全书；含关联章节/事件 id 集，按 arc → status → sort_order 排序）。</summary>
    Task<IReadOnlyList<PlotCardDto>> GetCardsAsync(long? arcId, CancellationToken ct);

    /// <summary>新建剧情卡（默认 Idea 态；sort_order 缺省追加到同线末尾）。</summary>
    /// <exception cref="MojingException">标题为空 / 故事线不存在（InvalidArgument）。</exception>
    Task<PlotCardDto> CreateCardAsync(PlotCardEditDto edit, CancellationToken ct);

    /// <summary>更新卡片标题/梗概/所属故事线/列内顺序（status 不经本方法变更）。</summary>
    /// <exception cref="MojingException">卡片或目标故事线不存在（InvalidArgument）。</exception>
    Task UpdateCardAsync(long cardId, PlotCardEditDto edit, CancellationToken ct);

    /// <summary>
    /// 拖拽流转：单事务改 status + sort_order；拖入 Final 必须已关联至少 1 章（P-03，未满足拒绝回弹）。
    /// 状态实际变化时广播 CardStatusChangedMessage。
    /// </summary>
    /// <exception cref="MojingException">卡片不存在 / 无章节挂载却拖入已定稿（InvalidArgument）。</exception>
    Task MoveCardAsync(long cardId, PlotCardStatus newStatus, int newSortOrder, CancellationToken ct);

    // ---- 卡片↔章节 / 卡片↔时间轴事件 挂载 ----

    /// <summary>挂载章节（CardLink；重复挂载幂等跳过）。</summary>
    /// <exception cref="MojingException">卡片或章节不存在（InvalidArgument）。</exception>
    Task LinkChapterAsync(long cardId, long chapterId, CancellationToken ct);

    /// <summary>解除章节挂载（未挂载幂等跳过）。</summary>
    /// <exception cref="MojingException">卡片或章节不存在（InvalidArgument）。</exception>
    Task UnlinkChapterAsync(long cardId, long chapterId, CancellationToken ct);

    /// <summary>关联时间轴事件（PlotCardEventLink，AD-061；重复关联幂等跳过）。</summary>
    /// <exception cref="MojingException">卡片或事件不存在（InvalidArgument）。</exception>
    Task LinkEventAsync(long cardId, long eventId, CancellationToken ct);

    /// <summary>解除事件关联（未关联幂等跳过）。</summary>
    /// <exception cref="MojingException">卡片或事件不存在（InvalidArgument）。</exception>
    Task UnlinkEventAsync(long cardId, long eventId, CancellationToken ct);

    /// <summary>
    /// 进度聚合（全书/卷/故事线三级）：字数读 Chapter.word_count 缓存；完成章数=status=Completed；
    /// 故事线字数经 CardLink 折算去重（同章多卡只计一次）。
    /// </summary>
    Task<PlotProgressDto> GetProgressAsync(CancellationToken ct);
}
