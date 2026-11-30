namespace Mojing.Core.Messages;

/// <summary>
/// 章节保存完成广播（Architecture/04 §4 消息登记表；Data → Worldview(重扫)/Editor/Stats(日更统计)）。
/// 发起时机：SaveBodyAsync / RestoreAsync 事务 COMMIT 之后（Architecture/05 §2/§6），经 WeakReferenceMessenger 发送。
/// 规则：只传 ID 与增量，不携带正文（Architecture/04 §4）；订阅方面板关闭必须注销订阅。
/// </summary>
/// <param name="ChapterId">已保存的章节主键。</param>
/// <param name="SavedAtUtc">保存完成时刻（UTC）。</param>
/// <param name="Deltas">本次保存相对上一版正文的编辑增量（按发生顺序）；空列表表示整章级替换（恢复/无增量信息），下游须按整章重映射处理。</param>
public sealed record ChapterSavedMessage(
    int ChapterId,
    DateTime SavedAtUtc,
    IReadOnlyList<OffsetDelta> Deltas);
