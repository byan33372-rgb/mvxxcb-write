using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Storage;
namespace Mojing.App.Bridge;
/// <summary>
/// JS Bridge 白名单门面实现（IBridgeApi 唯一实现，AD-078 安全规范）。
/// 职责：仅做参数转发——把白名单方法调用原样委托给 DI 容器中的 Mojing.Core 服务接口实例；
/// 不含任何业务逻辑、不做任何旁路查询（数据访问仍全部落库经 Mojing.Data 真实服务）。
/// 白名单之外的 Core 服务方法（如 IMentionScanService.RescanAllAsync、IProjectService.DeleteAsync 等）
/// 不在本类登记，前端调用会被 BridgeDispatcher 以 UnknownMethod 拒绝并记日志。
/// </summary>
public sealed class BridgeApi : IBridgeApi
{
    // ---- 服务依赖：与 App.xaml.cs DI 装配表一致，全部单例构造注入 ----
    private readonly IProjectService _project;
    private readonly IPreferenceService _preference;
    private readonly IChapterDocumentService _chapterDocument;
    private readonly IChapterTreeService _chapterTree;
    private readonly IMaterialService _material;
    private readonly IMaterialExcerptService _excerpt;
    private readonly IEntryService _entry;
    private readonly ITimelineService _timeline;
    private readonly IPlotBoardService _plotBoard;
    private readonly IForeshadowService _foreshadow;
    private readonly IWritingStatsService _writingStats;
    private readonly IBackupService _backup;
    private readonly IGlobalSearchService _globalSearch;
    private readonly IMentionScanService _mentionScan;
    private readonly IExportService _export;
    /// <param name="project">项目生命周期服务（构造注入）。</param>
    /// <param name="preference">偏好 KV 服务（构造注入）。</param>
    /// <param name="chapterDocument">章节文档服务（构造注入）。</param>
    /// <param name="chapterTree">卷章树服务（构造注入）。</param>
    /// <param name="material">素材库服务（构造注入）。</param>
    /// <param name="excerpt">素材摘录服务（构造注入）。</param>
    /// <param name="entry">词条服务（构造注入）。</param>
    /// <param name="timeline">时间线服务（构造注入）。</param>
    /// <param name="plotBoard">剧情板服务（构造注入）。</param>
    /// <param name="foreshadow">伏笔台账服务（构造注入）。</param>
    /// <param name="writingStats">写作统计服务（构造注入）。</param>
    /// <param name="backup">备份恢复服务（构造注入）。</param>
    /// <param name="globalSearch">全局搜索聚合服务（构造注入）。</param>
    /// <param name="mentionScan">提及扫描服务（构造注入，批次 4 白名单对齐新增）。</param>
    public BridgeApi(
        IProjectService project,
        IPreferenceService preference,
        IChapterDocumentService chapterDocument,
        IChapterTreeService chapterTree,
        IMaterialService material,
        IMaterialExcerptService excerpt,
        IEntryService entry,
        ITimelineService timeline,
        IPlotBoardService plotBoard,
        IForeshadowService foreshadow,
        IWritingStatsService writingStats,
        IBackupService backup,
        IGlobalSearchService globalSearch,
        IMentionScanService mentionScan,
        IExportService export)
    {
        _project = project;
        _preference = preference;
        _chapterDocument = chapterDocument;
        _chapterTree = chapterTree;
        _material = material;
        _excerpt = excerpt;
        _entry = entry;
        _timeline = timeline;
        _plotBoard = plotBoard;
        _foreshadow = foreshadow;
        _writingStats = writingStats;
        _backup = backup;
        _globalSearch = globalSearch;
        _mentionScan = mentionScan;
        _export = export;
    }
    // ---- 项目域 ----
    /// <summary>新建项目：转发 IProjectService.CreateAsync（v0.7.1 parentDir 可空 = 默认数据根）。</summary>
    public Task<ProjectInfoDto> ProjectCreateAsync(string name, string? parentDir, CancellationToken ct)
        => _project.CreateAsync(name, parentDir, ct);
    /// <summary>打开项目：转发 IProjectService.OpenAsync。</summary>
    public Task<ProjectInfoDto> ProjectOpenAsync(string dbPath, CancellationToken ct)
        => _project.OpenAsync(dbPath, ct);
    /// <summary>关闭当前项目：转发 IProjectService.CloseAsync。</summary>
    public Task ProjectCloseAsync(CancellationToken ct)
        => _project.CloseAsync(ct);
    /// <summary>读取最近项目列表：转发 IProjectService.GetRecentAsync。</summary>
    public Task<IReadOnlyList<RecentProjectDto>> ProjectGetRecentAsync(CancellationToken ct)
        => _project.GetRecentAsync(ct);
    /// <summary>移除最近项目条目：转发 IProjectService.RemoveRecentAsync。</summary>
    public Task ProjectRemoveRecentAsync(string dbPath, CancellationToken ct)
        => _project.RemoveRecentAsync(dbPath, ct);
    /// <summary>删除项目：转发 IProjectService.DeleteAsync（批次 2 白名单补充）。</summary>
    public Task ProjectDeleteAsync(string dbPath, CancellationToken ct)
        => _project.DeleteAsync(dbPath, ct);
    // ---- 偏好域 ----
    /// <summary>读取键值：转发 IPreferenceService.GetAsync。</summary>
    public Task<string?> PreferenceGetAsync(string key, CancellationToken ct)
        => _preference.GetAsync(key, ct);
    /// <summary>写入键值：转发 IPreferenceService.SetAsync。</summary>
    public Task PreferenceSetAsync(string key, string value, CancellationToken ct)
        => _preference.SetAsync(key, value, ct);
    // ---- 章节文档域 ----
    /// <summary>装载章节文档：转发 IChapterDocumentService.LoadAsync。</summary>
    public Task<ChapterDocumentDto> ChapterDocumentLoadAsync(int chapterId, CancellationToken ct)
        => _chapterDocument.LoadAsync(chapterId, ct);
    /// <summary>保存正文（带增量重载）：转发 IChapterDocumentService.SaveBodyAsync(chapterId, bodyText, wordCount, deltas, ct)。</summary>
    public Task ChapterDocumentSaveBodyAsync(int chapterId, string bodyText, int wordCount, IReadOnlyList<OffsetDelta> deltas, CancellationToken ct)
        => _chapterDocument.SaveBodyAsync(chapterId, bodyText, wordCount, deltas, ct);
    /// <summary>创建版本快照：转发 IChapterDocumentService.CreateVersionAsync。</summary>
    public Task<int> ChapterDocumentCreateVersionAsync(int chapterId, string body, string name, string note, VersionSource source, CancellationToken ct)
        => _chapterDocument.CreateVersionAsync(chapterId, body, name, note, source, ct);
    /// <summary>列出版本快照：转发 IChapterDocumentService.ListVersionsAsync。</summary>
    public Task<IReadOnlyList<VersionDto>> ChapterDocumentListVersionsAsync(int chapterId, CancellationToken ct)
        => _chapterDocument.ListVersionsAsync(chapterId, ct);
    /// <summary>读取章节批注：转发 IChapterDocumentService.GetAnnotationsAsync。</summary>
    public Task<IReadOnlyList<AnnotationDto>> ChapterDocumentGetAnnotationsAsync(int chapterId, CancellationToken ct)
        => _chapterDocument.GetAnnotationsAsync(chapterId, ct);
    /// <summary>全量同步批注：转发 IChapterDocumentService.SaveAnnotationsAsync。</summary>
    public Task<IReadOnlyList<AnnotationDto>> ChapterDocumentSaveAnnotationsAsync(int chapterId, IReadOnlyList<AnnotationDto> annotations, CancellationToken ct)
        => _chapterDocument.SaveAnnotationsAsync(chapterId, annotations, ct);

    /// <summary>双版本对比：转发 IChapterDocumentService.CompareAsync（运行时计算，不写库）。</summary>
    public Task<VersionDiffDto> ChapterDocumentCompareAsync(int versionAId, int versionBId, CancellationToken ct)
        => _chapterDocument.CompareAsync(versionAId, versionBId, ct);

    /// <summary>恢复历史版本：转发 IChapterDocumentService.RestoreAsync（PreRestore + 覆盖 + 广播）。</summary>
    public Task ChapterDocumentRestoreVersionAsync(int versionId, CancellationToken ct)
        => _chapterDocument.RestoreAsync(versionId, ct);

    /// <summary>回收站章节列表：转发 IChapterDocumentService.ListRecycledAsync。</summary>
    public Task<IReadOnlyList<ChapterDto>> ChapterDocumentListRecycledAsync(CancellationToken ct)
        => _chapterDocument.ListRecycledAsync(ct);
    // ---- 卷章树域 ----
    /// <summary>装载卷章树：转发 IChapterTreeService.GetTreeAsync。</summary>
    public Task<IReadOnlyList<ChapterNodeDto>> ChapterTreeGetTreeAsync(CancellationToken ct)
        => _chapterTree.GetTreeAsync(ct);
    /// <summary>新建卷：转发 IChapterTreeService.CreateVolumeAsync。</summary>
    public Task<int> ChapterTreeCreateVolumeAsync(string title, CancellationToken ct)
        => _chapterTree.CreateVolumeAsync(title, ct);
    /// <summary>新建章：转发 IChapterTreeService.CreateChapterAsync。</summary>
    public Task<int> ChapterTreeCreateChapterAsync(int? volumeId, string title, CancellationToken ct)
        => _chapterTree.CreateChapterAsync(volumeId, title, ct);
    /// <summary>重命名卷或章：转发 IChapterTreeService.RenameAsync。</summary>
    public Task ChapterTreeRenameAsync(ChapterNodeKind kind, int id, string newTitle, CancellationToken ct)
        => _chapterTree.RenameAsync(kind, id, newTitle, ct);
    /// <summary>删除到回收站：转发 IChapterTreeService.DeleteToRecycleAsync。</summary>
    public Task ChapterTreeDeleteToRecycleAsync(ChapterNodeKind kind, int id, CancellationToken ct)
        => _chapterTree.DeleteToRecycleAsync(kind, id, ct);
    /// <summary>区内换序：转发 IChapterTreeService.MoveReorderAsync。</summary>
    public Task ChapterTreeMoveReorderAsync(ChapterNodeKind kind, int id, int? newVolumeId, int newSortOrder, CancellationToken ct)
        => _chapterTree.MoveReorderAsync(kind, id, newVolumeId, newSortOrder, ct);
    /// <summary>回收站恢复：转发 IChapterTreeService.RestoreFromRecycleAsync。</summary>
    public Task ChapterTreeRestoreRecycledAsync(int chapterId, CancellationToken ct)
        => _chapterTree.RestoreFromRecycleAsync(chapterId, ct);
    /// <summary>回收站彻底删除：转发 IChapterTreeService.PurgeRecycledAsync。</summary>
    public Task ChapterTreePurgeRecycledAsync(int chapterId, CancellationToken ct)
        => _chapterTree.PurgeRecycledAsync(chapterId, ct);

    // ---- 导出域 ----
    /// <summary>导出 TXT：转发 IExportService.ExportTxtAsync。</summary>
    public Task<ExportResultDto> ExportTxtAsync(int? volumeId, IReadOnlyList<int>? chapterIds, string? volumeSeparator, ExportTextEncoding encoding, string targetPath, CancellationToken ct)
        => _export.ExportTxtAsync(volumeId, chapterIds, volumeSeparator, encoding, targetPath, ct);

    /// <summary>导出 Markdown：转发 IExportService.ExportMarkdownAsync。</summary>
    public Task<ExportResultDto> ExportMarkdownAsync(int? volumeId, IReadOnlyList<int>? chapterIds, string targetPath, CancellationToken ct)
        => _export.ExportMarkdownAsync(volumeId, chapterIds, targetPath, ct);
    // ---- 素材域 ----
    /// <summary>素材检索：转发 IMaterialService.SearchAsync。</summary>
    public Task<IReadOnlyList<MaterialDto>> MaterialSearchAsync(string keyword, IReadOnlyList<string>? tagNames, int limit, CancellationToken ct)
        => _material.SearchAsync(keyword, tagNames, limit, ct);
    /// <summary>列出全部标签：转发 IMaterialService.ListTagsAsync。</summary>
    public Task<IReadOnlyList<string>> MaterialListTagsAsync(CancellationToken ct)
        => _material.ListTagsAsync(ct);
    /// <summary>导入文件：转发 IMaterialService.ImportFileAsync。</summary>
    public Task<MaterialDto> MaterialImportFileAsync(string filePath, CancellationToken ct)
        => _material.ImportFileAsync(filePath, ct);
    /// <summary>更新素材：转发 IMaterialService.UpdateAsync（批次 2 白名单补充）。</summary>
    public Task<MaterialDto> MaterialUpdateAsync(MaterialDto material, CancellationToken ct)
        => _material.UpdateAsync(material, ct);
    /// <summary>删除素材：转发 IMaterialService.DeleteAsync（批次 2 白名单补充）。</summary>
    public Task MaterialDeleteAsync(long materialId, CancellationToken ct)
        => _material.DeleteAsync(materialId, ct);
    /// <summary>给素材挂标签：转发 IMaterialService.LinkTagAsync（批次 4 白名单对齐）。</summary>
    public Task MaterialLinkTagAsync(long materialId, string tagName, CancellationToken ct)
        => _material.LinkTagAsync(materialId, tagName, ct);
    /// <summary>摘掉素材标签：转发 IMaterialService.UnlinkTagAsync（批次 4 白名单对齐）。</summary>
    public Task MaterialUnlinkTagAsync(long materialId, string tagName, CancellationToken ct)
        => _material.UnlinkTagAsync(materialId, tagName, ct);
    /// <summary>从纯文本导入素材：转发 IMaterialService.ImportTextAsync（批次 4 白名单对齐）。</summary>
    public Task<MaterialDto> MaterialImportTextAsync(string rawText, SourceType sourceType, string? originRef, CancellationToken ct)
        => _material.ImportTextAsync(rawText, sourceType, originRef, ct);
    /// <summary>从素材选区创建摘录：转发 IMaterialExcerptService.CreateFromMaterialAsync。</summary>
    public Task<ExcerptDto> ExcerptCreateFromMaterialAsync(long materialId, int start, int end, CancellationToken ct)
        => _excerpt.CreateFromMaterialAsync(materialId, start, end, ct);
    /// <summary>从文本创建摘录：转发 IMaterialExcerptService.CreateFromClipboardAsync(contentText, title) 重载。</summary>
    public Task<ExcerptDto> ExcerptCreateFromClipboardAsync(string contentText, string? title, CancellationToken ct)
        => _excerpt.CreateFromClipboardAsync(contentText, title, ct);
    /// <summary>更新摘录：转发 IMaterialExcerptService.UpdateAsync。</summary>
    public Task<ExcerptDto> ExcerptUpdateAsync(ExcerptDto excerpt, CancellationToken ct)
        => _excerpt.UpdateAsync(excerpt, ct);
    /// <summary>删除摘录：转发 IMaterialExcerptService.DeleteAsync。</summary>
    public Task ExcerptDeleteAsync(long excerptId, CancellationToken ct)
        => _excerpt.DeleteAsync(excerptId, ct);
    /// <summary>摘录列表查询：转发 IMaterialExcerptService.ListAsync。</summary>
    public Task<IReadOnlyList<ExcerptDto>> ExcerptListAsync(ExcerptQuery query, CancellationToken ct)
        => _excerpt.ListAsync(query, ct);
    /// <summary>设置摘录收藏：转发 IMaterialExcerptService.SetFavoriteAsync。</summary>
    public Task ExcerptSetFavoriteAsync(long excerptId, bool favorite, CancellationToken ct)
        => _excerpt.SetFavoriteAsync(excerptId, favorite, ct);
    /// <summary>构建摘录插入载荷：转发 IMaterialExcerptService.BuildInsertPayloadAsync。</summary>
    public Task<InsertPayload> ExcerptBuildInsertPayloadAsync(long excerptId, CancellationToken ct)
        => _excerpt.BuildInsertPayloadAsync(excerptId, ct);
    // ---- 词条域 ----
    /// <summary>搜索词条：转发 IEntryService.SearchAsync。</summary>
    public Task<IReadOnlyList<EntryDto>> EntrySearchAsync(string keyword, string? entryType, CancellationToken ct)
        => _entry.SearchAsync(keyword, entryType, ct);
    /// <summary>装载词条详情：转发 IEntryService.GetDetailAsync。</summary>
    public Task<EntryDetailDto> EntryGetDetailAsync(int entryId, CancellationToken ct)
        => _entry.GetDetailAsync(entryId, ct);
    /// <summary>新建词条：转发 IEntryService.CreateAsync。</summary>
    public Task<int> EntryCreateAsync(string entryType, string name, string summary, CancellationToken ct)
        => _entry.CreateAsync(entryType, name, summary, ct);
    /// <summary>更新基本信息：转发 IEntryService.UpdateAsync。</summary>
    public Task EntryUpdateAsync(int entryId, string? name, string? summary, string? detailText, CancellationToken ct)
        => _entry.UpdateAsync(entryId, name, summary, detailText, ct);
    /// <summary>删除词条：转发 IEntryService.DeleteAsync。</summary>
    public Task<EntryDeleteImpactDto> EntryDeleteAsync(int entryId, CancellationToken ct)
        => _entry.DeleteAsync(entryId, ct);
    /// <summary>装载语义关系：转发 IEntryService.GetRelationsAsync。</summary>
    public Task<IReadOnlyList<EntryRelationDto>> EntryGetRelationsAsync(int entryId, CancellationToken ct)
        => _entry.GetRelationsAsync(entryId, ct);
    /// <summary>出场查询：转发 IEntryService.GetAppearanceAsync。</summary>
    public Task<IReadOnlyList<MentionDto>> EntryGetAppearanceAsync(int entryId, bool includeCandidates, CancellationToken ct)
        => _entry.GetAppearanceAsync(entryId, includeCandidates, ct);
    /// <summary>保存词条自定义字段值：转发 IEntryService.SaveFieldAsync（批次 4 白名单对齐）。</summary>
    public Task EntrySaveFieldAsync(int entryId, int definitionId, string valueText, CancellationToken ct)
        => _entry.SaveFieldAsync(entryId, definitionId, valueText, ct);
    /// <summary>新增别名：转发 IEntryService.AddAliasAsync（批次 4 白名单对齐）。</summary>
    public Task<int> EntryAddAliasAsync(int entryId, string aliasText, CancellationToken ct)
        => _entry.AddAliasAsync(entryId, aliasText, ct);
    /// <summary>删除别名：转发 IEntryService.RemoveAliasAsync（批次 4 白名单对齐）。</summary>
    public Task EntryRemoveAliasAsync(int aliasId, CancellationToken ct)
        => _entry.RemoveAliasAsync(aliasId, ct);
    /// <summary>新增语义关系：转发 IEntryService.AddRelationAsync（批次 4 白名单对齐）。</summary>
    public Task<int> EntryAddRelationAsync(int fromEntryId, int toEntryId, string relType, string relText, bool bidirectional, CancellationToken ct)
        => _entry.AddRelationAsync(fromEntryId, toEntryId, relType, relText, bidirectional, ct);
    /// <summary>删除语义关系：转发 IEntryService.RemoveRelationAsync（批次 4 白名单对齐）。</summary>
    public Task EntryRemoveRelationAsync(int relationId, CancellationToken ct)
        => _entry.RemoveRelationAsync(relationId, ct);
    /// <summary>添加词条图片：转发 IEntryService.AddImageAsync（AssetService 导入 sha256 去重 + 缩略图）。</summary>
    public Task<int> EntryAddImageAsync(int entryId, string filePath, CancellationToken ct)
        => _entry.AddImageAsync(entryId, filePath, ct);
    /// <summary>删除词条图片：转发 IEntryService.RemoveImageAsync（EntryImage 行删除 + 引用计数-1）。</summary>
    public Task EntryRemoveImageAsync(int entryImageId, CancellationToken ct)
        => _entry.RemoveImageAsync(entryImageId, ct);
    // ---- 提及域 ----
    /// <summary>确认候选提及：转发 IMentionScanService.ConfirmAsync（批次 4 白名单对齐）。</summary>
    public Task MentionConfirmAsync(long mentionId, CancellationToken ct)
        => _mentionScan.ConfirmAsync(mentionId, ct);
    /// <summary>忽略候选提及：转发 IMentionScanService.IgnoreAsync（批次 4 白名单对齐）。</summary>
    public Task MentionIgnoreAsync(long mentionId, CancellationToken ct)
        => _mentionScan.IgnoreAsync(mentionId, ct);
    // ---- 时间线域 ----
    /// <summary>列出全部纪元：转发 ITimelineService.GetErasAsync。</summary>
    public Task<IReadOnlyList<StoryEraDto>> TimelineGetErasAsync(CancellationToken ct)
        => _timeline.GetErasAsync(ct);
    /// <summary>新建纪元：转发 ITimelineService.CreateEraAsync（sortOrder=0 服务端自动追加末尾）。</summary>
    public Task<StoryEraDto> TimelineCreateEraAsync(string name, CancellationToken ct)
        => _timeline.CreateEraAsync(name, 0, ct);
    /// <summary>重命名纪元：转发 ITimelineService.RenameEraAsync（v1.0.16）。</summary>
    public Task<StoryEraDto> TimelineRenameEraAsync(long eraId, string name, CancellationToken ct)
        => _timeline.RenameEraAsync(eraId, name, ct);
    /// <summary>删除纪元：转发 ITimelineService.DeleteEraAsync（v1.0.16）。</summary>
    public Task TimelineDeleteEraAsync(long eraId, CancellationToken ct)
        => _timeline.DeleteEraAsync(eraId, ct);
    /// <summary>按过滤条件查询事件：转发 ITimelineService.GetEventsAsync。</summary>
    public Task<IReadOnlyList<TimelineEventDto>> TimelineGetEventsAsync(TimelineFilter filter, CancellationToken ct)
        => _timeline.GetEventsAsync(filter, ct);
    /// <summary>新建事件：转发 ITimelineService.CreateEventAsync。</summary>
    public Task<TimelineEventDto> TimelineCreateEventAsync(TimelineEventEditDto edit, CancellationToken ct)
        => _timeline.CreateEventAsync(edit, ct);
    /// <summary>更新事件：转发 ITimelineService.UpdateEventAsync。</summary>
    public Task TimelineUpdateEventAsync(long eventId, TimelineEventEditDto edit, CancellationToken ct)
        => _timeline.UpdateEventAsync(eventId, edit, ct);
    /// <summary>删除事件：转发 ITimelineService.DeleteEventAsync（批次 4 白名单对齐）。</summary>
    public Task TimelineDeleteEventAsync(long eventId, CancellationToken ct)
        => _timeline.DeleteEventAsync(eventId, ct);
    /// <summary>事件关联词条：转发 ITimelineService.LinkEntryAsync（批次 4 白名单对齐）。</summary>
    public Task TimelineLinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct)
        => _timeline.LinkEntryAsync(eventId, entryId, role, ct);
    /// <summary>事件解除词条关联：转发 ITimelineService.UnlinkEntryAsync（批次 4 白名单对齐）。</summary>
    public Task TimelineUnlinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct)
        => _timeline.UnlinkEntryAsync(eventId, entryId, role, ct);
    /// <summary>列出事件已关联词条：转发 ITimelineService.GetLinkedEntriesAsync（批次 4 白名单对齐）。</summary>
    public Task<IReadOnlyList<EntryBriefDto>> TimelineGetLinkedEntriesAsync(long eventId, CancellationToken ct)
        => _timeline.GetLinkedEntriesAsync(eventId, ct);
    // ---- 剧情板域 ----
    /// <summary>列出全部故事线：转发 IPlotBoardService.GetArcsAsync。</summary>
    public Task<IReadOnlyList<StoryArcDto>> PlotBoardGetArcsAsync(CancellationToken ct)
        => _plotBoard.GetArcsAsync(ct);
    /// <summary>新建故事线：转发 IPlotBoardService.CreateArcAsync（color=null 服务端按种类预填）。</summary>
    public Task<StoryArcDto> PlotBoardCreateArcAsync(string name, StoryArcKind kind, CancellationToken ct)
        => _plotBoard.CreateArcAsync(name, null, kind, ct);
    /// <summary>列出剧情卡：转发 IPlotBoardService.GetCardsAsync。</summary>
    public Task<IReadOnlyList<PlotCardDto>> PlotBoardGetCardsAsync(long? arcId, CancellationToken ct)
        => _plotBoard.GetCardsAsync(arcId, ct);
    /// <summary>拖拽流转卡片：转发 IPlotBoardService.MoveCardAsync。</summary>
    public Task PlotBoardMoveCardAsync(long cardId, PlotCardStatus newStatus, int newSortOrder, CancellationToken ct)
        => _plotBoard.MoveCardAsync(cardId, newStatus, newSortOrder, ct);
    /// <summary>新建剧情卡：转发 IPlotBoardService.CreateCardAsync（批次 2 白名单补充）。</summary>
    public Task<PlotCardDto> PlotBoardCreateCardAsync(PlotCardEditDto edit, CancellationToken ct)
        => _plotBoard.CreateCardAsync(edit, ct);
    /// <summary>更新剧情卡：转发 IPlotBoardService.UpdateCardAsync（批次 2 白名单补充）。</summary>
    public Task PlotBoardUpdateCardAsync(long cardId, PlotCardEditDto edit, CancellationToken ct)
        => _plotBoard.UpdateCardAsync(cardId, edit, ct);
    /// <summary>剧情卡挂接章节：转发 IPlotBoardService.LinkChapterAsync（批次 2 白名单补充）。</summary>
    public Task PlotBoardLinkChapterAsync(long cardId, long chapterId, CancellationToken ct)
        => _plotBoard.LinkChapterAsync(cardId, chapterId, ct);
    /// <summary>剧情卡解除章节挂接：转发 IPlotBoardService.UnlinkChapterAsync（批次 2 白名单补充）。</summary>
    public Task PlotBoardUnlinkChapterAsync(long cardId, long chapterId, CancellationToken ct)
        => _plotBoard.UnlinkChapterAsync(cardId, chapterId, ct);
    /// <summary>剧情规划进度聚合：转发 IPlotBoardService.GetProgressAsync（批次 2 白名单补充）。</summary>
    public Task<PlotProgressDto> PlotBoardGetProgressAsync(CancellationToken ct)
        => _plotBoard.GetProgressAsync(ct);
    /// <summary>剧情卡关联时间线事件：转发 IPlotBoardService.LinkEventAsync（批次 4 白名单对齐）。</summary>
    public Task PlotBoardLinkEventAsync(long cardId, long eventId, CancellationToken ct)
        => _plotBoard.LinkEventAsync(cardId, eventId, ct);
    /// <summary>剧情卡解除事件关联：转发 IPlotBoardService.UnlinkEventAsync（批次 4 白名单对齐）。</summary>
    public Task PlotBoardUnlinkEventAsync(long cardId, long eventId, CancellationToken ct)
        => _plotBoard.UnlinkEventAsync(cardId, eventId, ct);
    // ---- 伏笔域 ----
    /// <summary>列出伏笔：转发 IForeshadowService.GetListAsync。</summary>
    public Task<IReadOnlyList<ForeshadowDto>> ForeshadowGetListAsync(ForeshadowStatus? status, CancellationToken ct)
        => _foreshadow.GetListAsync(status, ct);
    /// <summary>新建伏笔：转发 IForeshadowService.CreateAsync。</summary>
    public Task<ForeshadowDto> ForeshadowCreateAsync(ForeshadowEditDto edit, CancellationToken ct)
        => _foreshadow.CreateAsync(edit, ct);
    /// <summary>标记已回收：转发 IForeshadowService.MarkPaidAsync。</summary>
    public Task ForeshadowMarkPaidAsync(long id, long payoffChapterId, CancellationToken ct)
        => _foreshadow.MarkPaidAsync(id, payoffChapterId, ct);
    /// <summary>更新伏笔文本：转发 IForeshadowService.UpdateAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowUpdateAsync(long foreshadowId, string title, string description, long? expectedPayoffChapterId, CancellationToken ct)
        => _foreshadow.UpdateAsync(foreshadowId, title, description, expectedPayoffChapterId, ct);
    /// <summary>标记已埋设：转发 IForeshadowService.MarkPlantedAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowMarkPlantedAsync(long id, string? auditNote, CancellationToken ct)
        => _foreshadow.MarkPlantedAsync(id, auditNote, ct);
    /// <summary>标记待回收：转发 IForeshadowService.MarkPendingPayoffAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowMarkPendingPayoffAsync(long id, string? auditNote, CancellationToken ct)
        => _foreshadow.MarkPendingPayoffAsync(id, auditNote, ct);
    /// <summary>标记已弃置：转发 IForeshadowService.MarkDroppedAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowMarkDroppedAsync(long id, string note, CancellationToken ct)
        => _foreshadow.MarkDroppedAsync(id, note, ct);
    /// <summary>未回收提醒：转发 IForeshadowService.GetUnpaidRemindersAsync（批次 2 白名单补充）。</summary>
    public Task<IReadOnlyList<ForeshadowDto>> ForeshadowGetUnpaidRemindersAsync(int minGapChapters, CancellationToken ct)
        => _foreshadow.GetUnpaidRemindersAsync(minGapChapters, ct);
    /// <summary>伏笔关联词条：转发 IForeshadowService.LinkEntryAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowLinkEntryAsync(long id, long entryId, CancellationToken ct)
        => _foreshadow.LinkEntryAsync(id, entryId, ct);
    /// <summary>伏笔解除词条关联：转发 IForeshadowService.UnlinkEntryAsync（批次 2 白名单补充）。</summary>
    public Task ForeshadowUnlinkEntryAsync(long id, long entryId, CancellationToken ct)
        => _foreshadow.UnlinkEntryAsync(id, entryId, ct);
    // ---- 写作统计域 ----
    /// <summary>读取写作目标：转发 IWritingStatsService.GetGoalAsync。</summary>
    public Task<WritingGoalDto> WritingStatsGetGoalAsync(CancellationToken ct)
        => _writingStats.GetGoalAsync(ct);
    /// <summary>每日统计：转发 IWritingStatsService.GetDailyAsync。</summary>
    public Task<DailyStatsDto> WritingStatsGetDailyAsync(DateRange range, CancellationToken ct)
        => _writingStats.GetDailyAsync(range, ct);
    /// <summary>目标进度：转发 IWritingStatsService.GetProgressAsync。</summary>
    public Task<WritingProgressDto> WritingStatsGetProgressAsync(CancellationToken ct)
        => _writingStats.GetProgressAsync(ct);
    /// <summary>章节统计：转发 IWritingStatsService.GetChapterStatsAsync（批次 3 白名单补充）。</summary>
    public Task<ChapterStatsDto> WritingStatsGetChapterStatsAsync(CancellationToken ct)
        => _writingStats.GetChapterStatsAsync(ct);
    /// <summary>保存写作目标：转发 IWritingStatsService.SaveGoalAsync（批次 3 白名单补充）。</summary>
    public Task<WritingGoalDto> WritingStatsSaveGoalAsync(WritingGoalDto goal, CancellationToken ct)
        => _writingStats.SaveGoalAsync(goal, ct);
    // ---- 备份域 ----
    /// <summary>立即备份：转发 IBackupService.BackupNowAsync。</summary>
    public Task<BackupResult> BackupBackupNowAsync(BackupType type, CancellationToken ct)
        => _backup.BackupNowAsync(type, ct);
    /// <summary>列出备份历史：转发 IBackupService.ListAsync。</summary>
    public Task<IReadOnlyList<BackupRecordDto>> BackupListAsync(CancellationToken ct)
        => _backup.ListAsync(ct);
    /// <summary>从备份恢复：转发 IBackupService.RestoreAsync。</summary>
    public Task BackupRestoreAsync(string backupPath, string? targetDir, CancellationToken ct)
        => _backup.RestoreAsync(backupPath, targetDir, ct);
    /// <summary>完整性检查：转发 IBackupService.RunIntegrityCheckAsync。</summary>
    public Task<IntegrityReport> BackupRunIntegrityCheckAsync(bool full, CancellationToken ct)
        => _backup.RunIntegrityCheckAsync(full, ct);
    // ---- 全局搜索域 ----
    /// <summary>全局搜索聚合：转发 IGlobalSearchService.SearchAsync。</summary>
    public Task<GlobalSearchResult> GlobalSearchSearchAsync(GlobalSearchQuery query, CancellationToken ct)
        => _globalSearch.SearchAsync(query, ct);

    // ---- 全局设置域（v0.6.3 P2-2） ----
    // 说明：全局设置存数据根 settings.json（AppPaths.Get/SetGlobalSetting，静态口径唯一来源），
    // 与项目库内 Preference 域不同——未打开项目同样可读写；"ui." 前缀校验在 BridgeDispatcher 白名单侧。
    /// <summary>读全局设置键：转发 AppPaths.GetGlobalSetting（键缺失返回 null）。</summary>
    public Task<string?> AppGetGlobalSettingAsync(string key, CancellationToken ct)
        => Task.FromResult(AppPaths.GetGlobalSetting(key));

    /// <summary>写全局设置键：转发 AppPaths.SetGlobalSetting（读-改-写保留既有键）。</summary>
    public Task AppSetGlobalSettingAsync(string key, string value, CancellationToken ct)
    {
        AppPaths.SetGlobalSetting(key, value);
        return Task.CompletedTask;
    }
}
