using Mojing.Core.Enums;

namespace Mojing.Core.Messages;

/// <summary>
/// 剧情卡状态流转广播（Architecture/04 §4 消息登记表；Data(PlotBoardService) → 剧情板看板/项目工作台统计条）。
/// 发起时机：MoveCardAsync 单事务 COMMIT 之后；仅状态实际变化时发送（同列重排不广播）。
/// 规则：只传 id 与新旧状态，不携带卡片内容；订阅方面板关闭必须注销订阅。
/// </summary>
/// <param name="CardId">剧情卡主键。</param>
/// <param name="OldStatus">流转前状态（Idea/Drafted/Final/Discarded，AD-010）。</param>
/// <param name="NewStatus">流转后状态。</param>
public sealed record CardStatusChangedMessage(long CardId, PlotCardStatus OldStatus, PlotCardStatus NewStatus);
