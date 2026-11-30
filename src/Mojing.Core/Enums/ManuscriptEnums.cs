namespace Mojing.Core.Enums;

/// <summary>章节状态（Database/02 Chapter.status 的 CHECK 锁定值，扩值须登记决策日志）。</summary>
public enum ChapterStatus
{
    /// <summary>草稿：仅有标题或少量内容，尚未进入正式写作。</summary>
    Draft,

    /// <summary>写作中：正文持续更新的常态状态。</summary>
    Writing,

    /// <summary>已完成：作者标记该章定稿。</summary>
    Completed,

    /// <summary>锁定：禁止误改（如已对外发布/归档的章节）。</summary>
    Locked,
}

/// <summary>正文提及状态（Mention.status）：扫描只产 Candidate，Confirmed/Ignored 一律人工动作。</summary>
public enum MentionStatus
{
    /// <summary>候选：自动扫描命中，等待人工确认。</summary>
    Candidate,

    /// <summary>已确认：人工确认的真实提及，计入出场查询。</summary>
    Confirmed,

    /// <summary>已忽略：人工判定为误命中，重复命中不再提示。</summary>
    Ignored,
}

/// <summary>批注类型（Annotation.kind CHECK 锁定值）。</summary>
public enum AnnotationKind
{
    /// <summary>普通批注（默认）。</summary>
    Comment,

    /// <summary>高亮标记（无文字说明）。</summary>
    Highlight,

    /// <summary>疑问批注（待作者回头解决）。</summary>
    Question,

    /// <summary>素材溯源引用（插入素材时自动创建，note_text 存 JSON 快照）。</summary>
    MaterialRef,
}

/// <summary>批注锚点状态（Annotation.status）：失效批注保留内容绝不静默删除（AD-038/056）。</summary>
public enum AnchorStatus
{
    /// <summary>锚点有效或待修复。</summary>
    Open,

    /// <summary>作者已处理完毕。</summary>
    Resolved,
}

/// <summary>版本快照来源（ManuscriptVersion.reason CHECK 锁定值）。</summary>
public enum VersionSource
{
    /// <summary>手动保存（Ctrl+S）立即生成的快照。</summary>
    Manual,

    /// <summary>自动快照（距上次 ≥30 分钟或累计新增 ≥1000 字，AD-009）。</summary>
    Auto,

    /// <summary>恢复历史版本前强制保留的当前正文快照（保证恢复可撤销）。</summary>
    PreRestore,

    /// <summary>导入（TXT 追加/全书替换等批量写入口）前自动保留的快照（AD-055）。</summary>
    Import,
}

/// <summary>编辑器保存三态（IEditorStateService 状态机）。</summary>
public enum EditorSaveStatus
{
    /// <summary>有未保存修改（脏）。</summary>
    Dirty,

    /// <summary>正在写库。</summary>
    Saving,

    /// <summary>已保存（显示最后保存时间）。</summary>
    Saved,
}
