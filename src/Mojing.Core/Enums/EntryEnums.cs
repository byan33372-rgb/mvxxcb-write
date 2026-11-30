namespace Mojing.Core.Enums;

/// <summary>词条六大类型（Entry.type CHECK 锁定值；自定义分类为 P2 预留接口）。</summary>
public enum EntryType
{
    /// <summary>人物。</summary>
    Character,

    /// <summary>地点。</summary>
    Location,

    /// <summary>组织。</summary>
    Organization,

    /// <summary>物品。</summary>
    Item,

    /// <summary>事件（设定库语义；与时间轴 TimelineEvent 通过 TimelineEventLink 关联，二者不合并）。</summary>
    Event,

    /// <summary>概念（世界观规则/体系）。</summary>
    Concept,
}

/// <summary>词条关系类型（EntryRelation.rel_type 无 CHECK，开放扩展；扩值须登记 Architecture/04）。</summary>
public enum EntryRelationType
{
    /// <summary>亲子（父子/母子由角色区分）。</summary>
    ParentChild,

    /// <summary>师徒。</summary>
    MasterStudent,

    /// <summary>敌对（对称）。</summary>
    Hostile,

    /// <summary>隶属（成员/下级 → 组织/上级）。</summary>
    BelongsTo,

    /// <summary>位于（主体 → 地点）。</summary>
    LocatedAt,

    /// <summary>持有（持有者 → 物品）。</summary>
    Owns,

    /// <summary>朋友（对称）。</summary>
    Friend,

    /// <summary>恋人（对称）。</summary>
    Lover,

    /// <summary>泛关联（对称，无特定语义）。</summary>
    Related,

    /// <summary>自定义关系（rel_text 必填）。</summary>
    Custom,
}

/// <summary>自定义字段值类型（EntryFieldValue.value_type CHECK 锁定九值，AD-057）。</summary>
public enum EntryFieldValueType
{
    /// <summary>单行文本。</summary>
    Text,

    /// <summary>多行文本。</summary>
    MultiText,

    /// <summary>数字（value_text 存数值字符串）。</summary>
    Number,

    /// <summary>精确日期（ISO-8601，字典序即时间序）。</summary>
    Date,

    /// <summary>模糊日期（如"三月初七"，原样保留文本）。</summary>
    FuzzyDate,

    /// <summary>单选项（选项集存 EntryFieldDefinition.options_text）。</summary>
    Option,

    /// <summary>多选项（竖线分隔多值）。</summary>
    MultiOption,

    /// <summary>布尔（存 '0'/'1'）。</summary>
    Bool,

    /// <summary>词条关联（value_text 存目标 entry_id；删除目标词条时由一致性检查 R10b 报告悬空）。</summary>
    EntryRef,
}

/// <summary>词条变更种类（EntriesChangedMessage 携带，驱动依赖视图刷新与一致性待复核标记）。</summary>
public enum EntryChangeKind
{
    /// <summary>新建词条。</summary>
    Created,

    /// <summary>更新基本信息/介绍。</summary>
    Updated,

    /// <summary>删除词条。</summary>
    Deleted,

    /// <summary>别名增删改。</summary>
    AliasChanged,

    /// <summary>关系增删改。</summary>
    RelationChanged,

    /// <summary>图片集变更。</summary>
    ImageChanged,

    /// <summary>自定义字段值变更。</summary>
    FieldValueChanged,

    /// <summary>字段定义变更（模板/选项集）。</summary>
    FieldDefinitionChanged,

    /// <summary>弱引用链接（EntryLink）变更。</summary>
    LinkChanged,

    /// <summary>收藏标记变更。</summary>
    FavoriteChanged,
}
