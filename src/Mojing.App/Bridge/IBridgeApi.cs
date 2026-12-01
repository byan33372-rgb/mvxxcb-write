using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;

namespace Mojing.App.Bridge;

/// <summary>
/// JS Bridge 白名单门面接口（AD-078 Bridge 安全规范：仅暴露九域白名单方法，禁止宽泛宿主暴露）。
/// </summary>
/// <remarks>
/// 设计要点：
/// 1) 本接口是 React 前端经 WebMessage 协议可调用的【唯一】C# 方法集合——白名单即契约，
///    未在本接口登记的方法一律拒绝（BridgeDispatcher 只查本接口实现的方法表）；
/// 2) 方法签名直接复用 Mojing.Core 既有服务接口参数（零旁路 DTO），JSON 序列化传输；
/// 3) 实现类 BridgeApi 只做参数转发，不含业务逻辑；业务仍全部落库经 Mojing.Data 真实服务。
/// 方法域清单（九域，对应 Modules/01 导航分区）：
///   Project / Preference / ChapterDocument / ChapterTree / Material(含 Excerpt) /
///   Entry / Timeline / PlotBoard / Foreshadow / WritingStats / Backup / GlobalSearch。
/// </remarks>
public interface IBridgeApi
{
    // ---- 项目域：生命周期与最近列表（IProjectService 白名单子集） ----

    /// <summary>新建项目（复用 IProjectService.CreateAsync：名称清洗 + 建库 + 目录骨架）。</summary>
    Task<ProjectInfoDto> ProjectCreateAsync(string name, string? parentDir, CancellationToken ct);

    /// <summary>打开项目（复用 IProjectService.OpenAsync：quick_check + 迁移 + 登记最近）。</summary>
    Task<ProjectInfoDto> ProjectOpenAsync(string dbPath, CancellationToken ct);

    /// <summary>关闭当前项目（复用 IProjectService.CloseAsync：释放连接、状态复位）。</summary>
    Task ProjectCloseAsync(CancellationToken ct);

    /// <summary>读取最近项目列表（复用 IProjectService.GetRecentAsync）。</summary>
    Task<IReadOnlyList<RecentProjectDto>> ProjectGetRecentAsync(CancellationToken ct);

    /// <summary>移除最近项目条目（复用 IProjectService.RemoveRecentAsync，幂等）。</summary>
    Task ProjectRemoveRecentAsync(string dbPath, CancellationToken ct);

    /// <summary>
    /// 删除项目（复用 IProjectService.DeleteAsync：删除数据库文件与目录骨架，并从最近列表移除）。
    /// 批次 2 白名单补充：React 数据管理页"删除项目"数据面（调用方必须先完成 UI 确认）。
    /// </summary>
    Task ProjectDeleteAsync(string dbPath, CancellationToken ct);

    // ---- 偏好域：项目库内 KV 设置（IPreferenceService 白名单全量） ----

    /// <summary>读取键值（复用 IPreferenceService.GetAsync：键不存在返回 null）。</summary>
    Task<string?> PreferenceGetAsync(string key, CancellationToken ct);

    /// <summary>写入键值（复用 IPreferenceService.SetAsync：upsert 单事务）。</summary>
    Task PreferenceSetAsync(string key, string value, CancellationToken ct);

    // ---- 章节文档域：编辑器数据门面（IChapterDocumentService 白名单子集） ----

    /// <summary>装载章节完整文档（复用 LoadAsync：正文 + 元数据）。</summary>
    Task<ChapterDocumentDto> ChapterDocumentLoadAsync(int chapterId, CancellationToken ct);

    /// <summary>保存正文（复用带增量 SaveBodyAsync 重载：单事务 + 统计累加 + 快照判定 + 广播）。</summary>
    Task ChapterDocumentSaveBodyAsync(int chapterId, string bodyText, int wordCount, IReadOnlyList<OffsetDelta> deltas, CancellationToken ct);

    /// <summary>创建版本快照（复用 CreateVersionAsync：GZip 落库 + 查重）。</summary>
    Task<int> ChapterDocumentCreateVersionAsync(int chapterId, string body, string name, string note, VersionSource source, CancellationToken ct);

    /// <summary>列出章节版本快照（复用 ListVersionsAsync，created_at 倒序）。</summary>
    Task<IReadOnlyList<VersionDto>> ChapterDocumentListVersionsAsync(int chapterId, CancellationToken ct);

    /// <summary>读取章节全部批注（复用 GetAnnotationsAsync，start_offset 升序）。</summary>
    Task<IReadOnlyList<AnnotationDto>> ChapterDocumentGetAnnotationsAsync(int chapterId, CancellationToken ct);

    /// <summary>全量同步章节批注（复用 SaveAnnotationsAsync：按 Id upsert + 删除未出现行）。</summary>
    Task<IReadOnlyList<AnnotationDto>> ChapterDocumentSaveAnnotationsAsync(int chapterId, IReadOnlyList<AnnotationDto> annotations, CancellationToken ct);

    /// <summary>双版本对比（复用 CompareAsync：运行时计算、绝不写库）。</summary>
    Task<VersionDiffDto> ChapterDocumentCompareAsync(int versionAId, int versionBId, CancellationToken ct);

    /// <summary>恢复历史版本（复用 RestoreAsync：PreRestore 快照 + 覆盖正文 + 广播）。</summary>
    Task ChapterDocumentRestoreVersionAsync(int versionId, CancellationToken ct);

    /// <summary>回收站章节列表（复用 ListRecycledAsync：软删除行，删除时间倒序）。</summary>
    Task<IReadOnlyList<ChapterDto>> ChapterDocumentListRecycledAsync(CancellationToken ct);

    // ---- 卷章树域：章节树数据操作（IChapterTreeService 白名单子集） ----

    /// <summary>装载卷章树（复用 GetTreeAsync：排除回收站，稳定排序扁平列表）。</summary>
    Task<IReadOnlyList<ChapterNodeDto>> ChapterTreeGetTreeAsync(CancellationToken ct);

    /// <summary>新建卷（复用 CreateVolumeAsync：追加卷序末尾）。</summary>
    Task<int> ChapterTreeCreateVolumeAsync(string title, CancellationToken ct);

    /// <summary>新建章（复用 CreateChapterAsync：null=未分卷）。</summary>
    Task<int> ChapterTreeCreateChapterAsync(int? volumeId, string title, CancellationToken ct);

    /// <summary>重命名卷或章（复用 RenameAsync，仅改 title）。</summary>
    Task ChapterTreeRenameAsync(ChapterNodeKind kind, int id, string newTitle, CancellationToken ct);

    /// <summary>删除到回收站（复用 DeleteToRecycleAsync：章=软删除，卷=物理删除旗下章转未分卷）。</summary>
    Task ChapterTreeDeleteToRecycleAsync(ChapterNodeKind kind, int id, CancellationToken ct);

    /// <summary>区内换序（复用 MoveReorderAsync：赋值 sort_order，邻位序值由前端计算）。</summary>
    Task ChapterTreeMoveReorderAsync(ChapterNodeKind kind, int id, int? newVolumeId, int newSortOrder, CancellationToken ct);

    /// <summary>从回收站恢复章节（复用 RestoreFromRecycleAsync：deleted_at 置 NULL，卷归属原样）。</summary>
    Task ChapterTreeRestoreRecycledAsync(int chapterId, CancellationToken ct);

    /// <summary>彻底删除回收站章节（复用 PurgeRecycledAsync：物理删除 + FTS/统计清理）。</summary>
    Task ChapterTreePurgeRecycledAsync(int chapterId, CancellationToken ct);

    // ---- 导出域（IExportService 白名单子集，v0.6.4 单一技术栈补桥） ----

    /// <summary>导出 TXT（复用 ExportTxtAsync：范围互斥参数 + 编码 + 目标路径）。</summary>
    Task<ExportResultDto> ExportTxtAsync(int? volumeId, IReadOnlyList<int>? chapterIds, string? volumeSeparator, ExportTextEncoding encoding, string targetPath, CancellationToken ct);

    /// <summary>导出 Markdown（复用 ExportMarkdownAsync：卷/章标题层级）。</summary>
    Task<ExportResultDto> ExportMarkdownAsync(int? volumeId, IReadOnlyList<int>? chapterIds, string targetPath, CancellationToken ct);

    // ---- 素材域：素材库与摘录（IMaterialService + IMaterialExcerptService 白名单子集） ----

    /// <summary>素材检索（复用 IMaterialService.SearchAsync：FTS 优先 + LIKE 降级 + 标签过滤）。</summary>
    Task<IReadOnlyList<MaterialDto>> MaterialSearchAsync(string keyword, IReadOnlyList<string>? tagNames, int limit, CancellationToken ct);

    /// <summary>列出全部标签（复用 IMaterialService.ListTagsAsync）。</summary>
    Task<IReadOnlyList<string>> MaterialListTagsAsync(CancellationToken ct);

    /// <summary>导入文件（复用 IMaterialService.ImportFileAsync：解析 + 落库 + FTS 同步）。</summary>
    Task<MaterialDto> MaterialImportFileAsync(string filePath, CancellationToken ct);

    /// <summary>更新素材（复用 IMaterialService.UpdateAsync：整条 DTO 覆盖式更新，批次 2 白名单补充）。</summary>
    Task<MaterialDto> MaterialUpdateAsync(MaterialDto material, CancellationToken ct);

    /// <summary>删除素材（复用 IMaterialService.DeleteAsync：连同 FTS 索引与标签关联一并清理，批次 2 白名单补充）。</summary>
    Task MaterialDeleteAsync(long materialId, CancellationToken ct);

    /// <summary>给素材挂标签（复用 IMaterialService.LinkTagAsync：标签不存在时自动建，批次 4 白名单对齐）。</summary>
    Task MaterialLinkTagAsync(long materialId, string tagName, CancellationToken ct);

    /// <summary>摘掉素材标签（复用 IMaterialService.UnlinkTagAsync，批次 4 白名单对齐）。</summary>
    Task MaterialUnlinkTagAsync(long materialId, string tagName, CancellationToken ct);

    /// <summary>从纯文本导入素材（复用 IMaterialService.ImportTextAsync：解析 + 落库 + FTS 同步，批次 4 白名单对齐）。</summary>
    Task<MaterialDto> MaterialImportTextAsync(string rawText, SourceType sourceType, string? originRef, CancellationToken ct);

    /// <summary>从素材选区创建摘录（复用 IMaterialExcerptService.CreateFromMaterialAsync，偏移越界自动钳制）。</summary>
    Task<ExcerptDto> ExcerptCreateFromMaterialAsync(long materialId, int start, int end, CancellationToken ct);

    /// <summary>从已取好的剪贴板文本创建摘录（复用 IMaterialExcerptService.CreateFromClipboardAsync(contentText,title) 重载）。</summary>
    Task<ExcerptDto> ExcerptCreateFromClipboardAsync(string contentText, string? title, CancellationToken ct);

    /// <summary>更新摘录（复用 IMaterialExcerptService.UpdateAsync；position_ref 用户不可改）。</summary>
    Task<ExcerptDto> ExcerptUpdateAsync(ExcerptDto excerpt, CancellationToken ct);

    /// <summary>删除摘录（复用 IMaterialExcerptService.DeleteAsync，不影响素材原文）。</summary>
    Task ExcerptDeleteAsync(long excerptId, CancellationToken ct);

    /// <summary>摘录列表查询（复用 IMaterialExcerptService.ListAsync：关键词/标签/收藏/分页）。</summary>
    Task<IReadOnlyList<ExcerptDto>> ExcerptListAsync(ExcerptQuery query, CancellationToken ct);

    /// <summary>设置摘录收藏（复用 IMaterialExcerptService.SetFavoriteAsync）。</summary>
    Task ExcerptSetFavoriteAsync(long excerptId, bool favorite, CancellationToken ct);

    /// <summary>构建摘录插入载荷（复用 IMaterialExcerptService.BuildInsertPayloadAsync：整条插入 + 溯源 JSON）。</summary>
    Task<InsertPayload> ExcerptBuildInsertPayloadAsync(long excerptId, CancellationToken ct);

    // ---- 词条域：设定库（IEntryService 白名单子集） ----

    /// <summary>搜索词条（复用 IEntryService.SearchAsync：FTS + LIKE 合并，name 命中优先）。</summary>
    Task<IReadOnlyList<EntryDto>> EntrySearchAsync(string keyword, string? entryType, CancellationToken ct);

    /// <summary>装载词条详情（复用 IEntryService.GetDetailAsync：八区载荷）。</summary>
    Task<EntryDetailDto> EntryGetDetailAsync(int entryId, CancellationToken ct);

    /// <summary>新建词条（复用 IEntryService.CreateAsync：按类型预置模板字段）。</summary>
    Task<int> EntryCreateAsync(string entryType, string name, string summary, CancellationToken ct);

    /// <summary>更新基本信息（复用 IEntryService.UpdateAsync：null 列不变）。</summary>
    Task EntryUpdateAsync(int entryId, string? name, string? summary, string? detailText, CancellationToken ct);

    /// <summary>删除词条（复用 IEntryService.DeleteAsync：返回影响面供 UI 确认展示）。</summary>
    Task<EntryDeleteImpactDto> EntryDeleteAsync(int entryId, CancellationToken ct);

    /// <summary>装载词条全部语义关系（复用 IEntryService.GetRelationsAsync：from+to 双向合并）。</summary>
    Task<IReadOnlyList<EntryRelationDto>> EntryGetRelationsAsync(int entryId, CancellationToken ct);

    /// <summary>出场查询（复用 IEntryService.GetAppearanceAsync：Confirmed 提及按卷章序）。</summary>
    Task<IReadOnlyList<MentionDto>> EntryGetAppearanceAsync(int entryId, bool includeCandidates, CancellationToken ct);

    /// <summary>保存词条自定义字段值（复用 IEntryService.SaveFieldAsync，批次 4 白名单对齐）。</summary>
    Task EntrySaveFieldAsync(int entryId, int definitionId, string valueText, CancellationToken ct);

    /// <summary>新增别名（复用 IEntryService.AddAliasAsync：返回别名主键，批次 4 白名单对齐）。</summary>
    Task<int> EntryAddAliasAsync(int entryId, string aliasText, CancellationToken ct);

    /// <summary>删除别名（复用 IEntryService.RemoveAliasAsync，批次 4 白名单对齐）。</summary>
    Task EntryRemoveAliasAsync(int aliasId, CancellationToken ct);

    /// <summary>新增语义关系（复用 IEntryService.AddRelationAsync：返回关系主键，批次 4 白名单对齐）。</summary>
    Task<int> EntryAddRelationAsync(int fromEntryId, int toEntryId, string relType, string relText, bool bidirectional, CancellationToken ct);

    /// <summary>删除语义关系（复用 IEntryService.RemoveRelationAsync，批次 4 白名单对齐）。</summary>
    Task EntryRemoveRelationAsync(int relationId, CancellationToken ct);

    /// <summary>添加词条图片（复用 IEntryService.AddImageAsync：AssetService 导入 sha256 去重 + 缩略图 + EntryImage 登记）。
    /// v0.7.3 补齐 React 图片导入缺口（filePath 来自 App.PickOpenFile）。</summary>
    Task<int> EntryAddImageAsync(int entryId, string filePath, CancellationToken ct);

    /// <summary>删除词条图片（复用 IEntryService.RemoveImageAsync：EntryImage 行删除 + 资源引用计数-1）。</summary>
    Task EntryRemoveImageAsync(int entryImageId, CancellationToken ct);

    // ---- 提及域（IMentionScanService 白名单子集） ----

    /// <summary>确认候选提及（复用 IMentionScanService.ConfirmAsync：Candidate→Confirmed 并广播，批次 4 白名单对齐）。</summary>
    Task MentionConfirmAsync(long mentionId, CancellationToken ct);

    /// <summary>忽略候选提及（复用 IMentionScanService.IgnoreAsync：Candidate→Ignored，批次 4 白名单对齐）。</summary>
    Task MentionIgnoreAsync(long mentionId, CancellationToken ct);

    // ---- 时间线域（ITimelineService 白名单子集） ----

    /// <summary>列出全部纪元（复用 ITimelineService.GetErasAsync）。</summary>
    Task<IReadOnlyList<StoryEraDto>> TimelineGetErasAsync(CancellationToken ct);

    /// <summary>新建纪元（复用 ITimelineService.CreateEraAsync；sortOrder=0 服务端自动追加末尾）。
    /// v0.7.2 补齐：React 时间线此前缺少纪元创建入口（v0.6.4 迁移缺口），新项目无法登记第一个事件。</summary>
    Task<StoryEraDto> TimelineCreateEraAsync(string name, CancellationToken ct);

    /// <summary>重命名纪元（v1.0.16，复用 ITimelineService.RenameEraAsync：同名校验）。</summary>
    Task<StoryEraDto> TimelineRenameEraAsync(long eraId, string name, CancellationToken ct);

    /// <summary>删除纪元（v1.0.16，复用 ITimelineService.DeleteEraAsync：有事件时拒绝）。</summary>
    Task TimelineDeleteEraAsync(long eraId, CancellationToken ct);

    /// <summary>按过滤条件查询事件（复用 ITimelineService.GetEventsAsync：story_sort_key 升序）。</summary>
    Task<IReadOnlyList<TimelineEventDto>> TimelineGetEventsAsync(TimelineFilter filter, CancellationToken ct);

    /// <summary>新建事件（复用 ITimelineService.CreateEventAsync：解析排序键 + 广播）。</summary>
    Task<TimelineEventDto> TimelineCreateEventAsync(TimelineEventEditDto edit, CancellationToken ct);

    /// <summary>更新事件（复用 ITimelineService.UpdateEventAsync：原文变更即重解析排序键）。</summary>
    Task TimelineUpdateEventAsync(long eventId, TimelineEventEditDto edit, CancellationToken ct);

    /// <summary>删除事件（复用 ITimelineService.DeleteEventAsync：级联清理事件关联，批次 4 白名单对齐）。</summary>
    Task TimelineDeleteEventAsync(long eventId, CancellationToken ct);

    /// <summary>事件关联词条（复用 ITimelineService.LinkEntryAsync：按角色挂接，批次 4 白名单对齐）。</summary>
    Task TimelineLinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct);

    /// <summary>事件解除词条关联（复用 ITimelineService.UnlinkEntryAsync，批次 4 白名单对齐）。</summary>
    Task TimelineUnlinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct);

    /// <summary>列出事件已关联词条（复用 ITimelineService.GetLinkedEntriesAsync，批次 4 白名单对齐）。</summary>
    Task<IReadOnlyList<EntryBriefDto>> TimelineGetLinkedEntriesAsync(long eventId, CancellationToken ct);

    // ---- 剧情板域（IPlotBoardService 白名单子集） ----

    /// <summary>列出全部故事线（复用 IPlotBoardService.GetArcsAsync，含卡片数）。</summary>
    Task<IReadOnlyList<StoryArcDto>> PlotBoardGetArcsAsync(CancellationToken ct);

    /// <summary>新建故事线（复用 IPlotBoardService.CreateArcAsync；color=null 由服务端按种类预填）。
    /// v0.7.2 补齐：React 剧情板此前缺少故事线创建入口（v0.6.4 迁移缺口），新项目无法创建剧情卡。</summary>
    Task<StoryArcDto> PlotBoardCreateArcAsync(string name, StoryArcKind kind, CancellationToken ct);

    /// <summary>列出剧情卡（复用 IPlotBoardService.GetCardsAsync：arcId null=全书）。</summary>
    Task<IReadOnlyList<PlotCardDto>> PlotBoardGetCardsAsync(long? arcId, CancellationToken ct);

    /// <summary>拖拽流转卡片（复用 IPlotBoardService.MoveCardAsync：改 status+sort_order，Final 需已挂章节）。</summary>
    Task PlotBoardMoveCardAsync(long cardId, PlotCardStatus newStatus, int newSortOrder, CancellationToken ct);

    /// <summary>新建剧情卡（复用 IPlotBoardService.CreateCardAsync，批次 2 白名单补充）。</summary>
    Task<PlotCardDto> PlotBoardCreateCardAsync(PlotCardEditDto edit, CancellationToken ct);

    /// <summary>更新剧情卡（复用 IPlotBoardService.UpdateCardAsync：标题/梗概/排序，批次 2 白名单补充）。</summary>
    Task PlotBoardUpdateCardAsync(long cardId, PlotCardEditDto edit, CancellationToken ct);

    /// <summary>剧情卡挂接章节（复用 IPlotBoardService.LinkChapterAsync，批次 2 白名单补充）。</summary>
    Task PlotBoardLinkChapterAsync(long cardId, long chapterId, CancellationToken ct);

    /// <summary>剧情卡解除章节挂接（复用 IPlotBoardService.UnlinkChapterAsync，批次 2 白名单补充）。</summary>
    Task PlotBoardUnlinkChapterAsync(long cardId, long chapterId, CancellationToken ct);

    /// <summary>剧情规划进度聚合（复用 IPlotBoardService.GetProgressAsync：全书/卷/故事线三级，批次 2 白名单补充）。</summary>
    Task<PlotProgressDto> PlotBoardGetProgressAsync(CancellationToken ct);

    /// <summary>剧情卡关联时间线事件（复用 IPlotBoardService.LinkEventAsync，批次 4 白名单对齐）。</summary>
    Task PlotBoardLinkEventAsync(long cardId, long eventId, CancellationToken ct);

    /// <summary>剧情卡解除事件关联（复用 IPlotBoardService.UnlinkEventAsync，批次 4 白名单对齐）。</summary>
    Task PlotBoardUnlinkEventAsync(long cardId, long eventId, CancellationToken ct);

    // ---- 伏笔域（IForeshadowService 白名单子集） ----

    /// <summary>列出伏笔（复用 IForeshadowService.GetListAsync：status null=全部）。</summary>
    Task<IReadOnlyList<ForeshadowDto>> ForeshadowGetListAsync(ForeshadowStatus? status, CancellationToken ct);

    /// <summary>新建伏笔（复用 IForeshadowService.CreateAsync：起步 Planned，埋设章必填）。</summary>
    Task<ForeshadowDto> ForeshadowCreateAsync(ForeshadowEditDto edit, CancellationToken ct);

    /// <summary>标记已回收（复用 IForeshadowService.MarkPaidAsync：payoff_chapter_id 必填同事务落库）。</summary>
    Task ForeshadowMarkPaidAsync(long id, long payoffChapterId, CancellationToken ct);

    /// <summary>更新伏笔文本（复用 IForeshadowService.UpdateAsync：标题/描述/预计回收章，批次 2 白名单补充）。</summary>
    Task ForeshadowUpdateAsync(long foreshadowId, string title, string description, long? expectedPayoffChapterId, CancellationToken ct);

    /// <summary>标记已埋设（复用 IForeshadowService.MarkPlantedAsync：Planned→Planted，批次 2 白名单补充）。</summary>
    Task ForeshadowMarkPlantedAsync(long id, string? auditNote, CancellationToken ct);

    /// <summary>标记待回收（复用 IForeshadowService.MarkPendingPayoffAsync：Planted→PendingPayoff，批次 2 白名单补充）。</summary>
    Task ForeshadowMarkPendingPayoffAsync(long id, string? auditNote, CancellationToken ct);

    /// <summary>标记已弃置（复用 IForeshadowService.MarkDroppedAsync：任意态→Dropped 附注，批次 2 白名单补充）。</summary>
    Task ForeshadowMarkDroppedAsync(long id, string note, CancellationToken ct);

    /// <summary>未回收提醒（复用 IForeshadowService.GetUnpaidRemindersAsync：埋设-最近章距超阈值，批次 2 白名单补充）。</summary>
    Task<IReadOnlyList<ForeshadowDto>> ForeshadowGetUnpaidRemindersAsync(int minGapChapters, CancellationToken ct);

    /// <summary>伏笔关联词条（复用 IForeshadowService.LinkEntryAsync，批次 2 白名单补充）。</summary>
    Task ForeshadowLinkEntryAsync(long id, long entryId, CancellationToken ct);

    /// <summary>伏笔解除词条关联（复用 IForeshadowService.UnlinkEntryAsync，批次 2 白名单补充）。</summary>
    Task ForeshadowUnlinkEntryAsync(long id, long entryId, CancellationToken ct);

    // ---- 写作统计域（IWritingStatsService 白名单子集） ----

    /// <summary>读取写作目标（复用 IWritingStatsService.GetGoalAsync：行缺失惰性初始化）。</summary>
    Task<WritingGoalDto> WritingStatsGetGoalAsync(CancellationToken ct);

    /// <summary>每日统计（复用 IWritingStatsService.GetDailyAsync：范围两端含 + 连续写作天数）。</summary>
    Task<DailyStatsDto> WritingStatsGetDailyAsync(DateRange range, CancellationToken ct);

    /// <summary>目标进度（复用 IWritingStatsService.GetProgressAsync：净口径进度 + 每日应写目标）。</summary>
    Task<WritingProgressDto> WritingStatsGetProgressAsync(CancellationToken ct);

    /// <summary>章节统计（复用 IWritingStatsService.GetChapterStatsAsync：总字数/章节数/卷分布/状态分布）。</summary>
    Task<ChapterStatsDto> WritingStatsGetChapterStatsAsync(CancellationToken ct);

    /// <summary>保存写作目标（复用 IWritingStatsService.SaveGoalAsync：upsert 写作目标行）。</summary>
    Task<WritingGoalDto> WritingStatsSaveGoalAsync(WritingGoalDto goal, CancellationToken ct);

    // ---- 备份域（IBackupService 白名单全量） ----

    /// <summary>立即备份（复用 IBackupService.BackupNowAsync：VACUUM INTO 官方一致性方式）。</summary>
    Task<BackupResult> BackupBackupNowAsync(BackupType type, CancellationToken ct);

    /// <summary>列出备份历史（复用 IBackupService.ListAsync，CreatedAtUtc 倒序）。</summary>
    Task<IReadOnlyList<BackupRecordDto>> BackupListAsync(CancellationToken ct);

    /// <summary>从备份恢复（复用 IBackupService.RestoreAsync：manifest 校验 + 两阶段还原；调用方必须先完成确认）。</summary>
    Task BackupRestoreAsync(string backupPath, string? targetDir, CancellationToken ct);

    /// <summary>完整性检查（复用 IBackupService.RunIntegrityCheckAsync：quick_check / integrity_check）。</summary>
    Task<IntegrityReport> BackupRunIntegrityCheckAsync(bool full, CancellationToken ct);

    // ---- 全局搜索域（IGlobalSearchService 白名单全量） ----

    /// <summary>全局搜索聚合（复用 IGlobalSearchService.SearchAsync：12 域并行、单域 2s 超时标注）。</summary>
    Task<GlobalSearchResult> GlobalSearchSearchAsync(GlobalSearchQuery query, CancellationToken ct);

    // ---- 全局设置域（v0.6.3 P2-2：数据根 settings.json 全局键；未打开项目同样生效） ----

    /// <summary>
    /// 读取全局设置键（复用 AppPaths.GetGlobalSetting；键不存在返回 null）。
    /// 仅开放 "ui." 前缀键（分发器已做前缀校验；dataRoot 等系统键禁止前端读写）。
    /// </summary>
    Task<string?> AppGetGlobalSettingAsync(string key, CancellationToken ct);

    /// <summary>
    /// 写全局设置键（复用 AppPaths.SetGlobalSetting：读-改-写保留既有键）。
    /// 仅开放 "ui." 前缀键；写成功后宿主广播 GlobalSettingChanged 事件（前端多层热更新用）。
    /// </summary>
    Task AppSetGlobalSettingAsync(string key, string value, CancellationToken ct);
}
