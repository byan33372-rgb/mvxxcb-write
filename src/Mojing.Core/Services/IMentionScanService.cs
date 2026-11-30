using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 提及扫描服务（Architecture/04 §3 权威签名）：正文提及候选的扫描、确认、忽略与出场数据读取。
/// </summary>
/// <remarks>
/// 触发契约（AD-021 + Modules/02）：订阅 ChapterSavedMessage，2 秒防抖合并后重扫该章；实现类须注册 WeakReferenceMessenger。
/// 扫描机制（M0 继承，AD-025）：Aho-Corasick 多模式精确匹配（模式集=正名+别名，≥2 UTF-16 字符才入自动扫描）；
/// 扫描只产出 Mention(status=Candidate)，Confirmed/Ignored 均为人工动作。
/// 重扫策略（M0 §3）：Candidate 全删重建；Confirmed 按保存增量（OffsetDelta）平移后以 body[start:end]==matched_text 校验，
/// 不符降级 Candidate；Ignored 平移后按 (entry_id, matched_text) 抑制重建。
/// 红线：绝不自动建立 EntryRelation、绝不改写词条数据（扫描服务对 Entry/EntryAlias/EntryRelation 零写）。
/// 完成后广播 MentionScanCompletedMessage（Architecture/04 §4）。
/// </remarks>
public interface IMentionScanService
{
    /// <summary>
    /// 重扫单章：匹配正文 → 事务内候选全删重建 + Confirmed 平移校验/降级 + Ignored 抑制 → 广播完成消息。
    /// </summary>
    /// <param name="chapterId">章节主键（回收站章跳过）。</param>
    /// <param name="deltas">本次保存的编辑增量（null=无增量信息，Confirmed 按原偏移校验；消息驱动路径传入存储的 deltas）。</param>
    Task RescanChapterAsync(int chapterId, IReadOnlyList<OffsetDelta>? deltas, CancellationToken ct);

    /// <summary>
    /// 重扫全书全部未回收章节（词条/别名变更后的手动入口，带进度，Modules/04 §8.2；逐章广播完成消息）。
    /// </summary>
    /// <param name="progress">进度回调（可空；后台线程触发，UI 侧自行调度）。</param>
    Task RescanAllAsync(IProgress<ScanProgress>? progress, CancellationToken ct);

    /// <summary>人工确认候选提及（status→Confirmed；计入出场统计）。</summary>
    Task ConfirmAsync(long mentionId, CancellationToken ct);

    /// <summary>人工忽略候选/已确认提及（status→Ignored；永不出现在出场统计与后续候选中）。</summary>
    Task IgnoreAsync(long mentionId, CancellationToken ct);

    /// <summary>
    /// 手动创建提及（[[ ]] 标记显式关联入口，Modules/04 §7.3：写入 Mention(status=Confirmed)，
    /// 偏移=标记区间，matched_text=标记文本；偏移越界/文本不符抛 InvalidArgument）。
    /// </summary>
    Task CreateManualMentionAsync(int chapterId, int entryId, int start, int end, string matchedText, CancellationToken ct);

    /// <summary>读取某章全部提及（start_offset 升序；编辑器候选可视化/词条速查面板数据源）。</summary>
    Task<IReadOnlyList<MentionDto>> GetChapterMentionsAsync(int chapterId, CancellationToken ct);

    /// <summary>读取某词条出场提及（卷章序排序；includeCandidates=false 时仅 Confirmed）。</summary>
    Task<IReadOnlyList<MentionDto>> GetEntryMentionsAsync(int entryId, bool includeCandidates, CancellationToken ct);
}
