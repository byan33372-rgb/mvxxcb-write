using Mojing.Core.Enums;

namespace Mojing.Core.Dtos;

/// <summary>树节点种类（卷 / 章）。枚举待 Architecture/04 §2 补登记（Agent 04 实现期新增提案）。</summary>
public enum ChapterNodeKind
{
    /// <summary>卷节点（Volume 表行）。</summary>
    Volume,

    /// <summary>章节节点（Chapter 表行）。</summary>
    Chapter,
}

/// <summary>版本对比段落标记（Modules/09 §4 三类差异 + 未变段配对底色）。枚举待 Architecture/04 §2 补登记（Agent 04 实现期新增提案）。</summary>
public enum DiffSegmentKind
{
    /// <summary>两侧完全相同的段落（对照底色）。</summary>
    Unchanged,

    /// <summary>仅新文本存在：新增段。</summary>
    Added,

    /// <summary>仅旧文本存在：删除段。</summary>
    Deleted,

    /// <summary>两侧同序但内容不同：修改段。</summary>
    Modified,
}

/// <summary>
/// 卷章树节点（写作台左侧章节导航 / ChapterTreeService.GetTree 输出）。
/// 卷与章统一为扁平有序列表，按卷 sort_order → 章 sort_order → id 稳定排序，UI 据此直接渲染树。
/// </summary>
public sealed record ChapterNodeDto(
    /// <summary>节点主键（卷=Volume.id，章=Chapter.id）。</summary>
    int Id,
    /// <summary>节点种类（卷 / 章）。</summary>
    ChapterNodeKind Kind,
    /// <summary>父卷 id；卷节点恒为 null，章节点为 null 表示未分卷。</summary>
    int? ParentVolumeId,
    /// <summary>标题（卷名 / 章名）。</summary>
    string Title,
    /// <summary>排序值（卷=卷序，章=卷内/未分卷区序；同序按 id 稳定）。</summary>
    int SortOrder,
    /// <summary>字数缓存（仅章有值，非空白字符口径 AD-007；卷恒 0）。</summary>
    int WordCount,
    /// <summary>章节状态（仅章有值；卷恒 null）。</summary>
    ChapterStatus? Status,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC；AD-013）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>章节完整文档（编辑器装载一章的返回载荷；正文直存 Chapter.body_text，AD-006）。</summary>
public sealed record ChapterDocumentDto(
    /// <summary>章节主键。</summary>
    int ChapterId,
    /// <summary>所属卷 id；null=未分卷。</summary>
    int? VolumeId,
    /// <summary>章节标题。</summary>
    string Title,
    /// <summary>正文全文（UTF-16 文本；偏移口径 0 基 char 索引，AD-007）。</summary>
    string BodyText,
    /// <summary>字数缓存（非空白字符数，AD-007）。</summary>
    int WordCount,
    /// <summary>章节状态（Draft/Writing/Completed/Locked）。</summary>
    ChapterStatus Status,
    /// <summary>章级大纲（AD-013）。</summary>
    string Outline,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近保存时间（UTC；快照阈值与自动保存节流的判断依据，AD-013）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>回收站中的章节条目（ListRecycledAsync 输出；deleted_at 软删除，AD-055）。</summary>
public sealed record ChapterDto(
    /// <summary>章节主键。</summary>
    int Id,
    /// <summary>原所属卷 id；null=原未分卷（恢复时原样保留）。</summary>
    int? VolumeId,
    /// <summary>章节标题。</summary>
    string Title,
    /// <summary>字数缓存（非空白字符数）。</summary>
    int WordCount,
    /// <summary>章节状态。</summary>
    ChapterStatus Status,
    /// <summary>删除时间（UTC；回收站保留期起点，默认 30 天可配，AD-055）。</summary>
    DateTime? DeletedAtUtc,
    /// <summary>最近一次保存时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>章内批注（Annotation 表行映射；AD-014 四类 + AD-038 锚点修复所需全列，AD-048/056）。</summary>
public sealed record AnnotationDto(
    /// <summary>批注主键；新建未落库时为 0（SaveAnnotationsAsync 回填）。</summary>
    int Id,
    /// <summary>所属章节 id。</summary>
    int ChapterId,
    /// <summary>锚点起点（UTF-16 char 索引 0 基，AD-007）。</summary>
    int StartOffset,
    /// <summary>锚点终点（含；≥StartOffset 由表 CHECK 保证）。</summary>
    int EndOffset,
    /// <summary>批注所选原文快照（五级修复第②⑤级必要输入，AD-056）。</summary>
    string SelectedText,
    /// <summary>批注内容；kind=MaterialRef 时为 JSON 溯源快照（AD-014）。</summary>
    string NoteText,
    /// <summary>批注类型（Comment/Highlight/Question/MaterialRef）。</summary>
    AnnotationKind Kind,
    /// <summary>锚点状态（Open/Resolved，AD-048）。</summary>
    AnchorStatus Status,
    /// <summary>锚点失配降级标记（true=失配待修复，内容保留，AD-038/013）。</summary>
    bool Degraded,
    /// <summary>创建时前文快照（五级修复第③级上下文匹配依据，建议 ±50 字符）。</summary>
    string ContextBefore,
    /// <summary>创建时后文快照（AD-038）。</summary>
    string ContextAfter,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>版本快照条目（ManuscriptVersion 行映射，列表展示用；正文经 GetVersionBodyAsync 解压读取，AD-037）。</summary>
public sealed record VersionDto(
    /// <summary>快照主键。</summary>
    int Id,
    /// <summary>所属章节 id。</summary>
    int ChapterId,
    /// <summary>快照显示名（手动命名快照；自动快照为空串）。</summary>
    string Name,
    /// <summary>快照备注（手动备注；自动快照写触发依据摘要，不含正文内容）。</summary>
    string Note,
    /// <summary>快照原因（Manual/Auto/PreRestore/Import，AD-009/055）。</summary>
    VersionSource Source,
    /// <summary>快照时字数（非空白字符口径；列表速览与完整性校验）。</summary>
    int WordCount,
    /// <summary>快照时间（UTC）。</summary>
    DateTime CreatedAtUtc);

/// <summary>单个对比段（旧新双栏对照的一行；Modules/09 §4 双栏逐段对照的数据载荷）。</summary>
public sealed record VersionDiffSegment(
    /// <summary>段类型（未变/新增/删除/修改）。</summary>
    DiffSegmentKind Kind,
    /// <summary>旧文本（左栏；Deleted/Modified 段为差异内容，其余与 NewText 相同）。</summary>
    string OldText,
    /// <summary>新文本（右栏；Added/Modified 段为差异内容，其余与 OldText 相同）。</summary>
    string NewText);

/// <summary>版本对比结果（运行时计算、绝不写库，AD-037；统计口径与 AD-041 净变化一致）。</summary>
public sealed record VersionDiffDto(
    /// <summary>按顺序排列的对照段列表（同类型相邻段已合并）。</summary>
    IReadOnlyList<VersionDiffSegment> Segments,
    /// <summary>新增字数（非空白字符口径，AD-007）。</summary>
    int WordsAdded,
    /// <summary>删除字数（非空白字符口径）。</summary>
    int WordsDeleted,
    /// <summary>修改段数（Modified 段计数）。</summary>
    int ParagraphsModified,
    /// <summary>净变化 = 新增 − 删除（仅统计展示，不写统计表，AD-041）。</summary>
    int NetChange);

/// <summary>全书正文搜索命中（SearchBookAsync 输出；v1 参数化 LIKE 逐章匹配，chapter_fts 属 M3，AD-039）。</summary>
public sealed record SearchHitDto(
    /// <summary>命中章节 id。</summary>
    int ChapterId,
    /// <summary>命中章节标题（结果展示定位用）。</summary>
    string ChapterTitle,
    /// <summary>命中起点偏移（UTF-16 char 索引 0 基，AD-007）。</summary>
    int StartOffset,
    /// <summary>命中长度（UTF-16 char 数）。</summary>
    int MatchLength,
    /// <summary>命中片段（含前后各约 20 字符上下文的展示文本，非原文定位依据）。</summary>
    string Snippet);

/// <summary>全书搜索选项（IChapterDocumentService.SearchBookAsync 参数）。</summary>
public sealed record SearchOptions(
    /// <summary>是否区分大小写（false=不区分，中文不受影响）。</summary>
    bool CaseSensitive = false,
    /// <summary>命中上限（防止超长全书刷屏；默认 200 条）。</summary>
    int MaxHits = 200);
