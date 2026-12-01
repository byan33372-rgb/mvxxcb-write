namespace Mojing.Core.Enums;

/// <summary>时间精度（TimelineEvent.time_precision CHECK 锁定值；模糊时间绝不渲染成伪精确值，AD-026/060）。</summary>
public enum TimePrecision
{
    /// <summary>精确到日（或更细）。</summary>
    Exact,

    /// <summary>精确到月。</summary>
    Month,

    /// <summary>模糊（旬/季节/整年等，色带渲染）。</summary>
    Fuzzy,

    /// <summary>仅先后关系（无日历语义，时间轴上等距排布，AD-060）。</summary>
    OrderOnly,
}

/// <summary>事件与词条的关联角色（TimelineEventLink.role）。</summary>
public enum TimelineRole
{
    /// <summary>参与人物。</summary>
    Participant,

    /// <summary>发生地点。</summary>
    Location,

    /// <summary>关联物品。</summary>
    Item,

    /// <summary>起因。</summary>
    Cause,

    /// <summary>结果。</summary>
    Result,

    /// <summary>其他关联。</summary>
    Other,
}

/// <summary>故事线种类（StoryArc.kind，AD-061）。</summary>
public enum StoryArcKind
{
    /// <summary>主线剧情。</summary>
    Main,

    /// <summary>支线剧情。</summary>
    Sub,

    /// <summary>人物成长线。</summary>
    Growth,

    /// <summary>感情线。</summary>
    Romance,

    /// <summary>势力冲突线。</summary>
    Conflict,

    /// <summary>自定义故事线。</summary>
    Custom,
}

/// <summary>剧情卡状态（PlotCard.status CHECK 锁定值，AD-010；看板列：构思/已写/已定稿/弃置）。</summary>
public enum PlotCardStatus
{
    /// <summary>构思。</summary>
    Idea,

    /// <summary>已写（关联章节已产出初稿）。</summary>
    Drafted,

    /// <summary>已定稿（关联章节已完成；未关联章节禁止拖入此列）。</summary>
    Final,

    /// <summary>弃置（看板折叠列）。</summary>
    Discarded,
}

/// <summary>伏笔五态（Foreshadow.status CHECK 锁定值，AD-046；Planted→PaidOff 单向流转，Abandoned 需 note 说明）。</summary>
public enum ForeshadowStatus
{
    /// <summary>未埋设（仅规划，尚未写入任何章节）。</summary>
    Planned,

    /// <summary>已埋设（plant_chapter_id 已落正文）。</summary>
    Planted,

    /// <summary>待回收（已进入计划回收的章节区间）。</summary>
    PendingPayoff,

    /// <summary>已回收（payoff_chapter_id 必填）。</summary>
    PaidOff,

    /// <summary>已废弃（note 必填说明原因）。</summary>
    Abandoned,
}
