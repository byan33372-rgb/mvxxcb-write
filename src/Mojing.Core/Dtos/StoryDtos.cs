using Mojing.Core.Enums;

namespace Mojing.Core.Dtos;

// =====================================================================================
// 时间线（A07 · Modules/06）；DTO 字段对齐 Database/02 §5 现行 DDL，终稿随 Architecture/04 契约锁定。
// =====================================================================================

/// <summary>故事纪元（StoryEra 行映射；虚构历法只排序不校验，历法语义由作者自定）。</summary>
public sealed record StoryEraDto(
    /// <summary>纪元主键。</summary>
    long Id,
    /// <summary>纪元名（可任意，如"永昌"）。</summary>
    string Name,
    /// <summary>纪元先后序；调整后由 ReorderEras 批量重算旗下事件 story_sort_key。</summary>
    int SortOrder,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>时间轴事件完整行（TimelineEvent 联表展示态；时间原文恒原样显示，永不改写，AD-013）。</summary>
public sealed record TimelineEventDto(
    /// <summary>事件主键。</summary>
    long Id,
    /// <summary>所属纪元 id（必选；删纪元 RESTRICT）。</summary>
    long EraId,
    /// <summary>事件标题（必填）。</summary>
    string Title,
    /// <summary>事件梗概（非正文）。</summary>
    string Description,
    /// <summary>十六位分段排序键；0 = 未锚定待定区哨兵（AD-026）。</summary>
    long StorySortKey,
    /// <summary>时间原文，原样保留原样显示，永不改写（AD-013）。</summary>
    string StoryTimeRaw,
    /// <summary>时间精度（Exact/Month/Fuzzy；"仅先后"以 Fuzzy 落库 + UI 徽标表达，M6 §9-Q1 现状）。</summary>
    TimePrecision TimePrecision,
    /// <summary>泳道归属故事线 id；null = 未分组。</summary>
    long? ArcId,
    /// <summary>泳道故事线名（联表展示）。</summary>
    string? ArcName,
    /// <summary>叙事轴挂载章节 id；null = 纯规划事件。</summary>
    long? NarrativeChapterId,
    /// <summary>挂载章节标题（联表展示；章已删时为 null）。</summary>
    string? ChapterTitle,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>时间轴事件编辑载荷（Create/Update 共用；排序键由服务层经 ITimeKeyResolver 解析，作者不直接输入数字）。</summary>
public sealed record TimelineEventEditDto(
    /// <summary>所属纪元 id（必选；era_seq 取该纪元当前 sort_order 参与分段键）。</summary>
    long EraId,
    /// <summary>事件标题（必填）。</summary>
    string Title,
    /// <summary>事件梗概。</summary>
    string Description,
    /// <summary>时间原文（六类输入任选；null/空白 = 仅先后关系，解析失败自动入待定区）。</summary>
    string? StoryTimeRaw,
    /// <summary>相对时间锚点事件 id（"三年后"等强制锚点 AD-026；null 且原文为相对表达 → 待定区）。</summary>
    long? AnchorEventId,
    /// <summary>泳道故事线 id；null = 未分组。</summary>
    long? ArcId,
    /// <summary>叙事轴挂载章节 id；null = 纯规划事件。</summary>
    long? NarrativeChapterId);

/// <summary>时间线事件过滤条件（GetEvents 下推 SQL，禁止全量载入内存过滤，M6 §2）。</summary>
public sealed record TimelineFilter(
    /// <summary>限定纪元 id 集；null/空 = 不过滤。</summary>
    IReadOnlyList<long>? EraIds = null,
    /// <summary>限定泳道故事线 id 集；null/空 = 不过滤（不含"未分组"语义）。</summary>
    IReadOnlyList<long>? ArcIds = null,
    /// <summary>限定关联词条 id 集（人物/地点等，任意 role 命中即算）；null/空 = 不过滤。</summary>
    IReadOnlyList<long>? EntryIds = null,
    /// <summary>排序键下界（含）；null = 不限。</summary>
    long? MinSortKey = null,
    /// <summary>排序键上界（含）；null = 不限。Min=Max=0 即查待定区。</summary>
    long? MaxSortKey = null);

/// <summary>事件关联词条摘要（TimelineEventLink → Entry 联表；词条内容恒读现值不冗余，M6 §6）。</summary>
public sealed record EntryBriefDto(
    /// <summary>词条主键。</summary>
    long EntryId,
    /// <summary>词条名（Entry 现值）。</summary>
    string Name,
    /// <summary>关联角色（Participant/Location/Item/Cause/Result/Other）。</summary>
    TimelineRole Role);

// =====================================================================================
// 剧情规划（A07 · Modules/07）
// =====================================================================================

/// <summary>故事线（StoryArc 行映射；"类型"为新建预设模板不落库，AD-035/07 §3）。</summary>
public sealed record StoryArcDto(
    /// <summary>故事线主键。</summary>
    long Id,
    /// <summary>故事线名。</summary>
    string Name,
    /// <summary>泳道/看板色块（HEX）。</summary>
    string Color,
    /// <summary>说明。</summary>
    string Description,
    /// <summary>旗下剧情卡数量（列表统计展示）。</summary>
    int CardCount,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>剧情卡（PlotCard 联表展示态；关联人物/地点经 PlotCardEventLink→TimelineEventLink 推导，不落卡侧冗余）。</summary>
public sealed record PlotCardDto(
    /// <summary>卡片主键。</summary>
    long Id,
    /// <summary>所属故事线 id（必选；删故事线级联删卡）。</summary>
    long ArcId,
    /// <summary>所属故事线名（联表展示）。</summary>
    string ArcName,
    /// <summary>卡片标题（必填）。</summary>
    string Title,
    /// <summary>卡片梗概。</summary>
    string Content,
    /// <summary>完成状态（Idea/Drafted/Final/Discarded，AD-010）。</summary>
    PlotCardStatus Status,
    /// <summary>同故事线/同列内预计顺序。</summary>
    int SortOrder,
    /// <summary>关联章节 id 集（CardLink；一卡多章、一章多卡，P-03）。</summary>
    IReadOnlyList<long> ChapterIds,
    /// <summary>关联时间轴事件 id 集（PlotCardEventLink，AD-061）。</summary>
    IReadOnlyList<long> EventIds,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>剧情卡编辑载荷（Create/Update 共用；status 流转只经 MoveCardAsync 单事务，本 DTO 不携带）。</summary>
public sealed record PlotCardEditDto(
    /// <summary>所属故事线 id（必选）。</summary>
    long ArcId,
    /// <summary>卡片标题（必填）。</summary>
    string Title,
    /// <summary>卡片梗概。</summary>
    string? Content,
    /// <summary>列内预计顺序；null = 追加到末尾。</summary>
    int? SortOrder = null);

/// <summary>卷级进度（GetProgress 输出；字数读 Chapter.word_count 缓存不重算，AD-007）。</summary>
public sealed record VolumeProgressDto(
    /// <summary>卷 id；null = 未分卷组。</summary>
    long? VolumeId,
    /// <summary>卷标题（未分卷组固定"未分卷"）。</summary>
    string Title,
    /// <summary>卷内非删除章节字数合计。</summary>
    long Words,
    /// <summary>卷内非删除章节数。</summary>
    int ChapterCount,
    /// <summary>卷内已完成章数（status=Completed）。</summary>
    int CompletedChapters);

/// <summary>故事线级进度（字数经 CardLink 折算去重：一章被同线多卡关联只计一次）。</summary>
public sealed record ArcProgressDto(
    /// <summary>故事线主键。</summary>
    long ArcId,
    /// <summary>故事线名。</summary>
    string Name,
    /// <summary>故事线色块。</summary>
    string Color,
    /// <summary>折算去重后的关联章节字数合计。</summary>
    long Words,
    /// <summary>旗下卡片总数。</summary>
    int CardCount,
    /// <summary>已定稿卡片数（status=Final）。</summary>
    int FinalCardCount);

/// <summary>剧情规划进度聚合（全书/卷/故事线三级；GetProgress 输出）。</summary>
public sealed record PlotProgressDto(
    /// <summary>全书非删除章节字数合计。</summary>
    long TotalWords,
    /// <summary>全书非删除章节数。</summary>
    int TotalChapters,
    /// <summary>全书已完成章数（status=Completed）。</summary>
    int CompletedChapters,
    /// <summary>各卷进度（含"未分卷"组）。</summary>
    IReadOnlyList<VolumeProgressDto> Volumes,
    /// <summary>各故事线进度。</summary>
    IReadOnlyList<ArcProgressDto> Arcs);

/// <summary>伏笔台账行（Foreshadow 联表展示态；五态生命周期 AD-046）。</summary>
public sealed record ForeshadowDto(
    /// <summary>伏笔主键。</summary>
    long Id,
    /// <summary>伏笔名称（必填）。</summary>
    string Title,
    /// <summary>伏笔内容设计（埋什么、怎么收；与 note 分工，AD-061）。</summary>
    string Description,
    /// <summary>当前状态（五态，AD-046）。</summary>
    ForeshadowStatus Status,
    /// <summary>首次埋设章节 id（非未埋设态必填，CHECK 强制）。</summary>
    long? PlantChapterId,
    /// <summary>埋设章节标题（联表展示）。</summary>
    string? PlantChapterTitle,
    /// <summary>实际回收章节 id（仅 PaidOff 态必填）。</summary>
    long? PayoffChapterId,
    /// <summary>回收章节标题（联表展示）。</summary>
    string? PayoffChapterTitle,
    /// <summary>预计回收章节 id（仅计划用，不参与 CHECK，AD-061）。</summary>
    long? ExpectedPayoffChapterId,
    /// <summary>备注/放弃原因/回退审计（追加写不覆盖）。</summary>
    string Note,
    /// <summary>关联词条 id 集（ForeshadowEntryLink，AD-061）。</summary>
    IReadOnlyList<long> EntryIds,
    /// <summary>创建时间（UTC）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>伏笔编辑载荷（Create/Update 共用）。</summary>
public sealed record ForeshadowEditDto(
    /// <summary>伏笔名称（必填）。</summary>
    string Title,
    /// <summary>伏笔内容设计。</summary>
    string? Description,
    /// <summary>首次埋设章节 id（Create 必填，服务层校验章节存在）。</summary>
    long? PlantChapterId,
    /// <summary>预计回收章节 id（可空）。</summary>
    long? ExpectedPayoffChapterId,
    /// <summary>备注。</summary>
    string? Note);

// =====================================================================================
// 写作统计（A07 · Modules/08；三分口径 AD-041，写作日判定 AD-062）
// =====================================================================================

/// <summary>日期范围（GetDaily 参数；两端含闭区间）。</summary>
public sealed record DateRange(
    /// <summary>起始本地日（含）。</summary>
    DateOnly From,
    /// <summary>结束本地日（含）。</summary>
    DateOnly To);

/// <summary>项目写作目标（WritingGoal 恒一行 id=1 映射；0 = 未设置）。</summary>
public sealed record WritingGoalDto(
    /// <summary>全书目标字数（0=未设置；&lt;10^9 防误输入）。</summary>
    long TotalTargetWords,
    /// <summary>每日写作目标字数（0=未设置）。</summary>
    long DailyTargetWords,
    /// <summary>计划完成日期；null = 未设置。</summary>
    DateOnly? PlanDueDate,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>单日写作统计（DailyWritingStat 行映射；三分口径 AD-041）。</summary>
public sealed record DailyStatDto(
    /// <summary>统计日（本地日）。</summary>
    DateOnly StatDate,
    /// <summary>当日新增字数（净正增量累计）。</summary>
    long WordsAdded,
    /// <summary>当日删除字数（净负增量累计）。</summary>
    long WordsDeleted,
    /// <summary>当日净变化 = 新增 − 删除（可为负）。</summary>
    long WordsNet,
    /// <summary>当日实际保存过的章节去重数；&gt;0 即写作日（AD-062）。</summary>
    int ChaptersTouched);

/// <summary>每日统计聚合结果（GetDaily 输出：区间行集 + 全表口径连续写作天数）。</summary>
public sealed record DailyStatsDto(
    /// <summary>区间内逐日统计（按日期升序；无数据日不补零行）。</summary>
    IReadOnlyList<DailyStatDto> Days,
    /// <summary>连续写作天数（截至今天、今天未写作则截至昨天；chapters_touched&gt;0 即写作日，AD-062）。</summary>
    int WritingStreakDays);

/// <summary>章节统计行（Chapter 联表；字数/状态/更新时间直读缓存列）。</summary>
public sealed record ChapterStatDto(
    /// <summary>章节主键。</summary>
    long ChapterId,
    /// <summary>所属卷 id；null = 未分卷。</summary>
    long? VolumeId,
    /// <summary>所属卷标题；未分卷为 null。</summary>
    string? VolumeTitle,
    /// <summary>章节标题。</summary>
    string Title,
    /// <summary>字数缓存（非空白字符口径，AD-007）。</summary>
    int WordCount,
    /// <summary>章节状态。</summary>
    ChapterStatus Status,
    /// <summary>最近更新时间（UTC）。</summary>
    DateTime UpdatedAtUtc);

/// <summary>卷级统计（GetChapterStats 各卷汇总）。</summary>
public sealed record VolumeStatDto(
    /// <summary>卷 id；null = 未分卷组。</summary>
    long? VolumeId,
    /// <summary>卷标题（未分卷组固定"未分卷"）。</summary>
    string Title,
    /// <summary>卷内非删除章节字数合计。</summary>
    long Words,
    /// <summary>卷内非删除章节数。</summary>
    int ChapterCount);

/// <summary>章节状态分布计数项。</summary>
public sealed record StatusCountDto(
    /// <summary>章节状态。</summary>
    ChapterStatus Status,
    /// <summary>该状态章节数（非删除章）。</summary>
    int Count);

/// <summary>章节统计聚合（GetChapterStats 输出；平均章长按非空章节分母，M8 §6）。</summary>
public sealed record ChapterStatsDto(
    /// <summary>全部非删除章节行（默认按 updated_at 倒序，M8 §6）。</summary>
    IReadOnlyList<ChapterStatDto> Chapters,
    /// <summary>各卷汇总（含"未分卷"组）。</summary>
    IReadOnlyList<VolumeStatDto> Volumes,
    /// <summary>全书字数合计（非删除章 Σ word_count）。</summary>
    long TotalWords,
    /// <summary>平均章节长度（Σ 字数 ÷ 非空章节数 word_count&gt;0；无章为 0）。</summary>
    double AverageChapterLength,
    /// <summary>已完成章平均长度（仅 status=Completed；无完成章为 0）。</summary>
    double AverageCompletedLength,
    /// <summary>章节状态分布（四态计数）。</summary>
    IReadOnlyList<StatusCountDto> StatusCounts);

/// <summary>目标进度聚合（GetProgress 输出；净口径 AD-041/Product §4 注 4）。</summary>
public sealed record WritingProgressDto(
    /// <summary>全书目标字数（0=未设置）。</summary>
    long TargetWords,
    /// <summary>当前总字数（Σ Chapter.word_count，非删除章）。</summary>
    long CurrentWords,
    /// <summary>剩余字数 = max(0, 目标 − 当前)。</summary>
    long RemainingWords,
    /// <summary>完成进度百分比（0..100，目标未设置恒 0）。</summary>
    double ProgressPercent,
    /// <summary>计划完成日期；null = 未设置。</summary>
    DateOnly? PlanDueDate,
    /// <summary>距计划完成日期剩余天数（今天起算；逾期为负；未设置日期为 null）。</summary>
    int? DaysRemaining,
    /// <summary>按剩余天数倒推的每日应写目标 = ceil(剩余 ÷ 剩余天数)；逾期或未设置日期为 null（不倒推）。</summary>
    long? SuggestedDailyWords,
    /// <summary>今日每日目标是否达成（当日 words_net ≥ daily_target_words；目标未设置恒 false）。</summary>
    bool TodayTargetMet);
