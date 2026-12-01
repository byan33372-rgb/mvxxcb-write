using Mojing.Core.Enums;

namespace Mojing.Core.Dtos;

/// <summary>词条列表行（设定库列表页/搜索结果行；Entry 表投影，不含正文与子集合）。</summary>
public sealed record EntryDto(
    /// <summary>词条主键。</summary>
    int Id,
    /// <summary>类型（Character/Location/Organization/Item/Event/Concept 文本）。</summary>
    string Type,
    /// <summary>词条名。</summary>
    string Name,
    /// <summary>一句话摘要。</summary>
    string Summary,
    /// <summary>收藏标记（AD-048）。</summary>
    bool Favorite,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>词条别名行（EntryAlias 投影；name 为内建别名不在此列）。</summary>
public sealed record EntryAliasDto(
    /// <summary>别名行主键。</summary>
    int Id,
    /// <summary>别名文本（UNIQUE(entry_id, alias_text)）。</summary>
    string AliasText,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc);

/// <summary>词条属性字段（EntryFieldDefinition 定义 + EntryFieldValue 当前值合并投影；值恒为 TEXT，按定义 value_type 解释）。</summary>
public sealed record EntryFieldDto(
    /// <summary>字段定义主键（写入值时的定位键）。</summary>
    int DefinitionId,
    /// <summary>字段键（英文标识，如 birth_date）。</summary>
    string FieldKey,
    /// <summary>显示名（如"生日"）。</summary>
    string Label,
    /// <summary>值类型（九值文本：Text/MultiText/Number/Date/FuzzyDate/Option/MultiOption/Bool/EntryRef，AD-057）。</summary>
    string ValueType,
    /// <summary>Option/MultiOption 选项集（竖线分隔）。</summary>
    string OptionsText,
    /// <summary>同类型域内显示排序。</summary>
    int SortOrder,
    /// <summary>必填标记（缺失由一致性检查 R06 提示，不阻塞编辑）。</summary>
    bool IsRequired,
    /// <summary>停用标记（is_archived，AD-057；停用定义的空值不再计入 R06）。</summary>
    bool IsArchived,
    /// <summary>当前值文本（空串=未填写）。</summary>
    string ValueText);

/// <summary>词条图片行（EntryImage + AssetFile 合并投影；rel_path 相对项目 attachments/，Security/03 §4）。</summary>
public sealed record EntryImageDto(
    /// <summary>EntryImage 行主键。</summary>
    int Id,
    /// <summary>所属词条主键。</summary>
    int EntryId,
    /// <summary>资源行主键（AssetFile.id）。</summary>
    int AssetId,
    /// <summary>词条内排序（连续）。</summary>
    int SortOrder,
    /// <summary>图注。</summary>
    string Caption,
    /// <summary>原图相对路径。</summary>
    string RelPath,
    /// <summary>缩略图相对路径；null=生成失败（UI 显示占位图，Modules/04 §6.2）。</summary>
    string? ThumbRelPath,
    /// <summary>原图像素宽；解码失败为 null。</summary>
    int? Width,
    /// <summary>原图像素高；解码失败为 null。</summary>
    int? Height);

/// <summary>词条类型化语义关系（EntryRelation 投影；显示名映射由 UI 层承担）。</summary>
public sealed record EntryRelationDto(
    /// <summary>关系行主键。</summary>
    int Id,
    /// <summary>关系发起方词条主键。</summary>
    int FromEntryId,
    /// <summary>发起方词条名。</summary>
    string FromName,
    /// <summary>关系指向方词条主键。</summary>
    int ToEntryId,
    /// <summary>指向方词条名。</summary>
    string ToName,
    /// <summary>关系类型（开放词表文本，v1 枚举见 EntryRelationType）。</summary>
    string RelType,
    /// <summary>关系补充说明（Custom 时必填）。</summary>
    string RelText,
    /// <summary>是否对称关系（1=对称线无箭头，Modules/05 §2.1）。</summary>
    bool Bidirectional,
    /// <summary>是否从查询词条发起（false=反向查得，展示层按 from→to 原样呈现并标注方向）。</summary>
    bool IsOutgoing);

/// <summary>词条弱引用参见（EntryLink 投影；from+to 双向合并展示，同对去重）。</summary>
public sealed record EntryLinkDto(
    /// <summary>链接行主键。</summary>
    int Id,
    /// <summary>发起方词条主键。</summary>
    int FromEntryId,
    /// <summary>发起方词条名。</summary>
    string FromName,
    /// <summary>指向方词条主键。</summary>
    int ToEntryId,
    /// <summary>指向方词条名。</summary>
    string ToName,
    /// <summary>参见说明。</summary>
    string Note,
    /// <summary>是否从查询词条发起。</summary>
    bool IsOutgoing);

/// <summary>词条详情（详情页八区载荷，Modules/04 §5；子集合一次性装配，避免多次往返）。</summary>
public sealed record EntryDetailDto(
    /// <summary>词条主键。</summary>
    int Id,
    /// <summary>类型文本。</summary>
    string Type,
    /// <summary>词条名。</summary>
    string Name,
    /// <summary>一句话摘要。</summary>
    string Summary,
    /// <summary>详情正文。</summary>
    string DetailText,
    /// <summary>收藏标记。</summary>
    bool Favorite,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc,
    /// <summary>别名列表（sort 按 alias_text）。</summary>
    IReadOnlyList<EntryAliasDto> Aliases,
    /// <summary>属性字段（按定义 sort_order 排序）。</summary>
    IReadOnlyList<EntryFieldDto> Fields,
    /// <summary>图片集（按 sort_order）。</summary>
    IReadOnlyList<EntryImageDto> Images,
    /// <summary>语义关系（from+to 双向合并）。</summary>
    IReadOnlyList<EntryRelationDto> Relations,
    /// <summary>参见链接（from+to 双向合并）。</summary>
    IReadOnlyList<EntryLinkDto> Links,
    /// <summary>出场统计：Confirmed 提及行数（累计提及次数口径，Modules/04 §8.1）。</summary>
    int ConfirmedCount,
    /// <summary>待确认提及行数（Candidate；不计入出场统计）。</summary>
    int CandidateCount,
    /// <summary>出场章节数（Confirmed 去重章数）。</summary>
    int ChapterCount,
    /// <summary>首次出场章主键；null=尚无 Confirmed 提及。</summary>
    int? FirstChapterId,
    /// <summary>首次出场章标题。</summary>
    string? FirstChapterTitle);

/// <summary>删除词条影响面汇总（UI 删除前确认弹窗数据，Modules/04 §1/§12；单事务删除前查询）。</summary>
public sealed record EntryDeleteImpactDto(
    /// <summary>被删词条主键。</summary>
    int EntryId,
    /// <summary>被删词条名。</summary>
    string Name,
    /// <summary>将级联清除的别名数。</summary>
    int AliasCount,
    /// <summary>将级联清除的字段值数。</summary>
    int FieldValueCount,
    /// <summary>将级联清除的语义关系行数（双向合计）。</summary>
    int RelationCount,
    /// <summary>将级联清除的参见链接行数（双向合计）。</summary>
    int LinkCount,
    /// <summary>将级联清除的提及行数。</summary>
    int MentionCount,
    /// <summary>将级联清除的图片关联行数（资源行与物理文件不随词条删除，转由引用计数管理）。</summary>
    int ImageCount);

/// <summary>正文提及行（Mention 投影；偏移口径 UTF-16 char 0 基，AD-007）。</summary>
public sealed record MentionDto(
    /// <summary>提及行主键。</summary>
    long Id,
    /// <summary>所在章节主键。</summary>
    int ChapterId,
    /// <summary>所在章节标题（join Chapter）。</summary>
    string ChapterTitle,
    /// <summary>起始偏移（0 基 char）。</summary>
    int StartOffset,
    /// <summary>结束偏移（不含）。</summary>
    int EndOffset,
    /// <summary>命中文本快照（重命名不回改，Modules/04 §9.4）。</summary>
    string MatchedText,
    /// <summary>状态（Candidate/Confirmed/Ignored）。</summary>
    MentionStatus Status,
    /// <summary>命中前文片段（展示用，非定位依据）。</summary>
    string ContextBefore,
    /// <summary>命中后文片段（展示用）。</summary>
    string ContextAfter,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc);

/// <summary>单次匹配命中（IMentionMatcher.MatchAll 输出；偏移口径 0 基 char，End 为不含终点）。</summary>
public sealed record MatchHit(
    /// <summary>命中词条主键。</summary>
    int EntryId,
    /// <summary>命中起始偏移。</summary>
    int Start,
    /// <summary>命中结束偏移（不含）。</summary>
    int End,
    /// <summary>命中文本（与模式集内该词条的正名/别名一致）。</summary>
    string MatchedText);

/// <summary>全书重扫进度（IMentionScanService.RescanAll 回调载荷；渐进上报，可据此渲染进度条）。</summary>
public sealed record ScanProgress(
    /// <summary>当前章序号（1 基）。</summary>
    int ChapterIndex,
    /// <summary>总章数。</summary>
    int ChapterTotal,
    /// <summary>当前章标题。</summary>
    string CurrentChapterTitle,
    /// <summary>本章产出的候选数。</summary>
    int CandidateCount);

/// <summary>一致性检查发现（M10 §3.2 权威模型；Evidence=查询结果的直接投影，不二次推断）。</summary>
public sealed record ConsistencyFinding(
    /// <summary>规则编号（R01~R11）。</summary>
    string RuleId,
    /// <summary>风险级别。</summary>
    FindingLevel Level,
    /// <summary>问题位置（如"词条《林晚照》· 属性字段 生日"）。</summary>
    string Location,
    /// <summary>跳转锚：关联词条主键（可空）。</summary>
    int? EntryId,
    /// <summary>跳转锚：关联章节主键（可空）。</summary>
    int? ChapterId,
    /// <summary>跳转锚：对端词条主键（可空）。</summary>
    int? TargetEntryId,
    /// <summary>证据摘要（违反值/计数的确切文本）。</summary>
    string Evidence,
    /// <summary>修复建议（对应 M10 §2 规则表"修复建议"列）。</summary>
    string Suggestion);

/// <summary>资源文件行（AssetFile 投影；rel_path/thumb_rel_path 相对项目 attachments/）。</summary>
public sealed record AssetDto(
    /// <summary>资源行主键。</summary>
    long Id,
    /// <summary>原图相对路径。</summary>
    string RelPath,
    /// <summary>内容摘要（SHA-256 十六进制，内容寻址去重键）。</summary>
    string Sha256,
    /// <summary>字节大小。</summary>
    long ByteSize,
    /// <summary>像素宽；解码失败为 null。</summary>
    int? Width,
    /// <summary>像素高；解码失败为 null。</summary>
    int? Height,
    /// <summary>缩略图相对路径；null=生成失败。</summary>
    string? ThumbRelPath,
    /// <summary>引用计数（应用层维护；0=孤儿，可清理）。</summary>
    long RefCount,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc);
