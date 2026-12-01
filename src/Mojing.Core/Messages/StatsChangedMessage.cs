namespace Mojing.Core.Messages;

/// <summary>
/// 写作统计变更广播（Architecture/04 §4 消息登记表；Data(编辑器保存事务) → 统计页当日卡/工作台进度）。
/// 发起时机：保存事务 COMMIT 之后（与 ChapterSavedMessage 同批）；订阅方局部刷新当日统计卡，无定时轮询（M8 §7）。
/// 规则：只传统计日，不携带数字（订阅方重新取数，避免快照不一致）。
/// </summary>
/// <param name="StatDate">本次写入的统计日（本地日，AD-041）。</param>
public sealed record StatsChangedMessage(DateOnly StatDate);
