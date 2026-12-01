namespace Mojing.Core.Messages;

/// <summary>
/// 素材/摘录变更种类（MaterialChangedMessage / MaterialExcerptChangedMessage 携带，Architecture/04 §4 登记）。
/// </summary>
public enum MaterialChangeKind
{
    /// <summary>新导入/新建。</summary>
    Created,

    /// <summary>更新（标题/全文/收藏等）。</summary>
    Updated,

    /// <summary>删除。</summary>
    Deleted,

    /// <summary>标签挂载/摘除变更。</summary>
    TagChanged,
}

/// <summary>
/// 素材变更广播（Architecture/04 §4：Materials → FTS 队列、素材列表、抽屉）。
/// 发起时机：导入/更新/删除/打标事务 COMMIT 之后，经 WeakReferenceMessenger 发送；只传 ID 不携带内容。
/// </summary>
/// <param name="MaterialId">变更素材主键。</param>
/// <param name="ChangeKind">变更种类。</param>
public sealed record MaterialChangedMessage(long MaterialId, MaterialChangeKind ChangeKind);

/// <summary>
/// 摘录变更广播（Architecture/04 §4 登记，Modules/03 §11 提案转正）：摘录列表/抽屉刷新。
/// </summary>
/// <param name="ExcerptId">变更摘录主键。</param>
/// <param name="ChangeKind">变更种类。</param>
public sealed record MaterialExcerptChangedMessage(long ExcerptId, MaterialChangeKind ChangeKind);
