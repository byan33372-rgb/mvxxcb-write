using Mojing.Core.Enums;

namespace Mojing.Core.Messages;

/// <summary>
/// 词条集合变更广播（Architecture/04 §4 消息登记表；EntryService → 关系图/详情/时间线/一致性待复核）。
/// 批量签名（AD-066）：EntryIds 为本批次受影响的词条主键集合（通常单元素，批量操作时多元素）。
/// 规则：只传 ID 与变更种类，不携带词条数据；订阅方面板关闭必须注销订阅（WeakReferenceMessenger 弱引用兜底）。
/// </summary>
/// <param name="EntryIds">受影响的词条主键集合。</param>
/// <param name="Kind">变更种类（EntryChangeKind 十值，驱动各订阅方按需刷新/标记待复核）。</param>
public sealed record EntriesChangedMessage(IReadOnlyList<long> EntryIds, EntryChangeKind Kind);
