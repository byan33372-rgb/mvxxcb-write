namespace Mojing.Core.Messages;

/// <summary>
/// 伏笔台账变更广播（Architecture/04 §4 消息登记表；Data(ForeshadowService) → 剧情板伏笔页签/章节侧栏）。
/// 发起时机：伏笔创建/流转/关联变更事务 COMMIT 之后，经 WeakReferenceMessenger 发送。
/// 规则：只传伏笔 id，不携带台账内容；订阅方面板关闭必须注销订阅。
/// </summary>
/// <param name="ForeshadowId">伏笔主键。</param>
public sealed record ForeshadowChangedMessage(long ForeshadowId);
