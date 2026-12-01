namespace Mojing.Core.Messages;

/// <summary>
/// 时间线变更广播（Architecture/04 §4 消息登记表；Data(TimelineService) → 写作台章节信息面板/项目工作台）。
/// 发起时机：事件创建/更新/删除事务 COMMIT 之后（Architecture/05 §2），经 WeakReferenceMessenger 发送。
/// 规则：只传事件 id 集，不携带事件内容；订阅方面板关闭必须注销订阅。
/// </summary>
/// <param name="EventIds">本次受影响的事件主键集（删除场景仅剩已删 id，订阅方按"移除"处理）。</param>
public sealed record TimelineChangedMessage(IReadOnlyList<long> EventIds);
