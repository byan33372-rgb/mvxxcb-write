using System.Collections.Generic;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;

namespace Mojing.App.Modules.Worldview;

/// <summary>
/// 设定库展示文本映射（所属 Mojing.App/Modules/Worldview，Agent06 M4）：
/// 六类词条 / 关系类型 / 字段值类型 / 一致性级别的中文名与类型徽标色键的唯一映射口，
/// DTO 与枚举按字符串工作（Modules/04 §2.2：不硬编码 switch 全覆盖，未知类型按"其他"降级）。
/// </summary>
public static class WorldviewTexts
{
    /// <summary>六类词条类型值（Entry.type CHECK 锁定的枚举名；新建词条下拉与类型过滤共用顺序）。</summary>
    public static readonly string[] EntryTypes =
        { "Character", "Location", "Organization", "Item", "Event", "Concept" };

    /// <summary>类型值 → 中文显示名（未知类型返回原文本，降级不崩溃）。</summary>
    public static string TypeText(string type) => type switch
    {
        "Character" => "人物",
        "Location" => "地点",
        "Organization" => "组织",
        "Item" => "物品",
        "Event" => "事件",
        "Concept" => "概念",
        _ => string.IsNullOrEmpty(type) ? "其他" : type,
    };

    /// <summary>类型值 → 类型徽标色画刷资源键（六类各一色，取设计令牌既有画刷，禁止页面私定色，UX/02 §16.9）。</summary>
    public static string TypeBrushKey(string type) => type switch
    {
        "Character" => "AccentBrush",            // 人物：辅助强调色
        "Location" => "WarningBrush",            // 地点：提醒色
        "Organization" => "TextSecondaryStrongBrush",
        "Item" => "TextPrimaryBrush",
        "Event" => "TextWarningBrush",
        "Concept" => "TextAccentBrush",
        _ => "TextSecondaryBrush",
    };

    /// <summary>关系类型枚举值（开放词表 v1 枚举名；下拉与筛选共用顺序，Modules/04 §7.1）。</summary>
    public static readonly string[] RelationTypes =
    {
        "ParentChild", "MasterStudent", "Hostile", "BelongsTo", "LocatedAt",
        "Owns", "Friend", "Lover", "Related", "Custom",
    };

    /// <summary>关系类型值 → 中文显示名（开放词表未知值返回原文本）。</summary>
    public static string RelationText(string relType) => relType switch
    {
        "ParentChild" => "亲子",
        "MasterStudent" => "师徒",
        "Hostile" => "敌对",
        "BelongsTo" => "隶属",
        "LocatedAt" => "位于",
        "Owns" => "持有",
        "Friend" => "朋友",
        "Lover" => "恋人",
        "Related" => "泛关联",
        "Custom" => "自定义",
        _ => string.IsNullOrEmpty(relType) ? "关联" : relType,
    };

    /// <summary>关系类型默认对称表（Modules/04 §7.1 默认 bidirectional 列；Custom 由用户选择）。</summary>
    public static bool RelationDefaultBidirectional(string relType) => relType switch
    {
        "Hostile" or "Friend" or "Lover" or "Related" => true,
        _ => false,
    };

    /// <summary>字段值类型 → 控件提示文本（Date/FuzzyDate/Number 的录入提示，Modules/04 §3.1）。</summary>
    public static string FieldHint(string valueType) => valueType switch
    {
        "Number" => "请输入数字（写入时校验）",
        "Date" => "精确日期建议 ISO 格式：2026-01-31",
        "FuzzyDate" => "模糊文本原样保存，如：三月初七",
        "EntryRef" => "从下拉选择目标词条（存词条 id）",
        "MultiOption" => "勾选项以竖线分隔保存",
        _ => string.Empty,
    };

    /// <summary>一致性级别 → 中文显示名（FindingLevel，M10 §3.2）。</summary>
    public static string LevelText(FindingLevel level) => level switch
    {
        FindingLevel.Error => "错误",
        FindingLevel.Warning => "警告",
        _ => "提示",
    };

    /// <summary>一致性级别 → 色点画刷资源键（错误=error / 警告=warning / 提示=次级文字色）。</summary>
    public static string LevelBrushKey(FindingLevel level) => level switch
    {
        FindingLevel.Error => "ErrorBrush",
        FindingLevel.Warning => "WarningBrush",
        _ => "TextSecondaryStrongBrush",
    };

    /// <summary>提及状态 → 中文徽标文本（MentionStatus：Candidate 待确认 / Confirmed 已确认 / Ignored 已忽略）。</summary>
    public static string MentionStatusText(MentionStatus status) => status switch
    {
        MentionStatus.Candidate => "待确认",
        MentionStatus.Confirmed => "已确认",
        MentionStatus.Ignored => "已忽略",
        _ => status.ToString(),
    };

    /// <summary>提及状态 → 徽标底色画刷资源键（待确认=提醒 / 已确认=accent / 已忽略=次级）。</summary>
    public static string MentionStatusBrushKey(MentionStatus status) => status switch
    {
        MentionStatus.Candidate => "WarningBrush",
        MentionStatus.Confirmed => "AccentBrush",
        _ => "TextSecondaryStrongBrush",
    };
}

/// <summary>
/// 设定库左侧分类导航项 VM：固定项（全部词条/收藏）与六类页签统一承载。
/// </summary>
public sealed class WorldviewNavItem
{
    /// <param name="title">显示名（页签文本）。</param>
    /// <param name="entryType">类型过滤值（null=不过滤；"__fav__"=仅收藏）。</param>
    public WorldviewNavItem(string title, string? entryType)
    {
        Title = title;
        EntryType = entryType;
    }

    /// <summary>页签显示名。</summary>
    public string Title { get; }

    /// <summary>过滤值（null=全部；"__fav__"=收藏；其余为 Entry.type 枚举名）。</summary>
    public string? EntryType { get; }
}

/// <summary>
/// 词条列表行 VM：包装 EntryDto 并派生展示字段（Modules/04 §4 行内容规格：类型徽标/名称/摘要/收藏星/更新时间）。
/// 收藏切换等操作后整体通知派生属性（星标即时反馈）。
/// </summary>
public sealed partial class EntryRowViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    /// <param name="dto">词条数据行。</param>
    public EntryRowViewModel(EntryDto dto) => Dto = dto;

    /// <summary>原始数据行（收藏切换后回填用）。</summary>
    public EntryDto Dto { get; private set; }

    /// <summary>数据刷新：服务操作成功后回填最新 DTO 并整体通知（展示字段全部为派生属性）。</summary>
    public void Apply(EntryDto dto)
    {
        Dto = dto;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>词条主键。</summary>
    public int Id => Dto.Id;

    /// <summary>词条名。</summary>
    public string Name => Dto.Name;

    /// <summary>一句话摘要（空摘要给占位文案）。</summary>
    public string SummaryText => string.IsNullOrWhiteSpace(Dto.Summary) ? "（未填写摘要）" : Dto.Summary;

    /// <summary>类型中文显示名（行内徽标）。</summary>
    public string TypeText => WorldviewTexts.TypeText(Dto.Type);

    /// <summary>类型徽标画刷资源键。</summary>
    public string TypeBrushKey => WorldviewTexts.TypeBrushKey(Dto.Type);

    /// <summary>收藏星标符号（实心/空心区分，非颜色冗余，AD-048）。</summary>
    public string FavoriteGlyph => Dto.Favorite ? "★" : "☆";

    /// <summary>最近更新时间（本地时间展示；库内 UTC，AD-004）。</summary>
    public string UpdatedText => Dto.UpdatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
}
