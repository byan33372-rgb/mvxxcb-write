/**
 * Bridge 方法清单（前端唯一方法表，类型安全调用入口）
 *
 * 命名对齐结果（批次 4 终态；v0.6.3 新增 App 全局设置 2 项 → C# 89 项逐项一致）：
 * - C# BridgeDispatcher 白名单命名规则 = {Domain}.{Method} 帕斯卡式
 *   （如 "Project.GetRecent"、"WritingStats.GetDaily"），前端方法名与 C# 白名单字符串【逐字一致】；
 * - 旧脚手架中的小写点分名（project.list / workspace.status 等）与 C# 命名不符，已全部废弃；
 * - 域计数（v0.7.0：原 89 项 + 章节对比/恢复/回收站/排序/导出 8 项 + 文件保存 2 项 = **99**）：
 *   Project 6 / Preference 2 / ChapterDocument 9 / ChapterTree 8 / Material 8 /
 *   Excerpt 7 / Entry 12 / Mention 2 / Timeline 8 / PlotBoard 10 / Foreshadow 10 / App 5 /
 *   WritingStats 5 / Backup 4 / GlobalSearch 1 / Export 2（C# 共 99）；前端本表同为 99 项，零差集
 *   （批次 4 已把 Material.LinkTag/UnlinkTag/ImportText、Entry.SaveField/AddAlias/RemoveAlias/
 *   AddRelation/RemoveRelation、Mention.Confirm/Ignore、Timeline.DeleteEvent/LinkEntry/UnlinkEntry/
 *   GetLinkedEntries、PlotBoard.LinkEvent/UnlinkEvent 共 16 项登记进 C# 白名单）。
 * - 映射表（前端方法 → C# 实现方法，Mojing.App/Bridge/IBridgeApi.cs）：
 *   Project.Create→ProjectCreateAsync、Project.Open→ProjectOpenAsync、Project.Delete→ProjectDeleteAsync、
 *   Material.Update→MaterialUpdateAsync（整条 DTO 覆盖式更新）、Material.Delete→MaterialDeleteAsync、
 *   PlotBoard.CreateCard/UpdateCard→PlotBoardCreateCardAsync/PlotBoardUpdateCardAsync({cardId,edit})、
 *   PlotBoard.LinkChapter/UnlinkChapter→PlotBoardLinkChapterAsync/PlotBoardUnlinkChapterAsync({cardId,chapterId})、
 *   PlotBoard.GetProgress→PlotBoardGetProgressAsync、
 *   Foreshadow.Update→ForeshadowUpdateAsync({foreshadowId,title,description,expectedPayoffChapterId})、
 *   Foreshadow.MarkPlanted/MarkPendingPayoff→ForeshadowMarkPlantedAsync/…MarkPendingPayoffAsync({id,auditNote})、
 *   Foreshadow.MarkDropped→ForeshadowMarkDroppedAsync({id,note})、
 *   Foreshadow.GetUnpaidReminders→ForeshadowGetUnpaidRemindersAsync({minGapChapters})、
 *   Foreshadow.LinkEntry/UnlinkEntry→ForeshadowLinkEntryAsync/…UnlinkEntryAsync({id,entryId})、
 *   App.Navigate→宿主路由（NavigationRequested 事件切层；result 恒 null，宿主回推 'app.navigate' 事件确认）。
 * - 说明：C# 侧未提供 PlotBoard.DeleteCard / Foreshadow.Delete 删除契约，本表不登记（避免悬空调用）。
 * - 历史沿革：批次 2 白名单 69 项、批次 3 增至 71 项；批次 3A 前端先行登记 10 项写操作
 *   （Material 标签/文本导入、Entry 字段/别名/关系、Mention 确认忽略）与批次 3 的
 *   WritingStats.GetChapterStats/SaveGoal 等，均已在批次 4 补齐 C# 侧登记——
 *   至此前端 87 项在真实宿主全部可调用，不再存在 UnknownMethod 预期路径。
 *   调用方仍保留 err.code === 'UnknownMethod' 的容错分支（防御未来白名单回退）。
 */
import type {
  AnnotationDto,
  BackupRecordDto,
  BackupResultDto,
  BackupType,
  ChapterDocumentDto,
  ChapterDto,
  ChapterNodeDto,
  ChapterNodeKind,
  ChapterStatsDto,
  EntryBriefDto,
  EntryDeleteImpactDto,
  EntryDetailDto,
  ExportResultDto,
  EntryDto,
  EntryRelationDto,
  ExcerptDto,
  ExcerptQuery,
  ForeshadowDto,
  ForeshadowEditDto,
  ForeshadowStatus,
  GlobalSearchResultDto,
  InsertPayloadDto,
  IntegrityReportDto,
  MentionDto,
  MaterialDto,
  PlotCardDto,
  PlotCardEditDto,
  PlotCardStatus,
  PlotProgressDto,
  ProjectInfoDto,
  RecentProjectDto,
  SearchDomain,
  StoryArcDto,
  StoryArcKind,
  StoryEraDto,
  TimelineEventDto,
  TimelineEventEditDto,
  TimelineFilter,
  TimelineRole,
  VersionDto,
  VersionDiffDto,
  WritingGoalDto,
  WritingProgressDto,
} from './types'

/* =====================================================================================
 * 方法表类型声明：方法名 → { 请求参数, 返回结果 }
 * ===================================================================================== */

/** Bridge 全量方法签名表（key 与 C# 白名单字符串逐字一致） */
export interface BridgeMethodTable {
  /* ---- 项目域：生命周期与最近列表 ---- */
  'Project.Create': { params: { name: string; parentDir?: string | null }; result: ProjectInfoDto }
  'Project.Open': { params: { dbPath: string }; result: ProjectInfoDto }
  'Project.Close': { params: Record<string, never>; result: null }
  'Project.GetRecent': { params: Record<string, never>; result: RecentProjectDto[] }
  'Project.RemoveRecent': { params: { dbPath: string }; result: null }
  'Project.Delete': { params: { dbPath: string }; result: null }

  /* ---- 偏好域：项目库内 KV 设置 ---- */
  'Preference.Get': { params: { key: string }; result: string | null }
  'Preference.Set': { params: { key: string; value: string }; result: null }

  /* ---- 章节文档域：编辑器数据门面 ---- */
  'ChapterDocument.Load': {
    params: { chapterId: number }
    result: ChapterDocumentDto
  }
  'ChapterDocument.SaveBody': {
    params: {
      chapterId: number
      bodyText: string
      wordCount: number
      /** 增量偏移表（见 C# OffsetDelta：{position, delta}） */
      deltas: Array<{ position: number; delta: number }>
    }
    result: null
  }
  'ChapterDocument.CreateVersion': {
    params: {
      chapterId: number
      body: string
      name: string
      note: string
      source: 'Manual' | 'Auto' | 'PreRestore' | 'Import'
    }
    result: number
  }
  'ChapterDocument.ListVersions': {
    params: { chapterId: number }
    result: VersionDto[]
  }
  /** 双版本对比（v0.6.4 单一技术栈：运行时计算、绝不写库） */
  'ChapterDocument.Compare': {
    params: { versionAId: number; versionBId: number }
    result: VersionDiffDto
  }
  /** 恢复历史版本（PreRestore 快照 + 覆盖正文 + 广播） */
  'ChapterDocument.RestoreVersion': {
    params: { versionId: number }
    result: null
  }
  /** 回收站章节列表（软删除行） */
  'ChapterDocument.ListRecycled': {
    params: Record<string, never>
    result: ChapterDto[]
  }
  'ChapterDocument.GetAnnotations': {
    params: { chapterId: number }
    result: AnnotationDto[]
  }
  'ChapterDocument.SaveAnnotations': {
    params: { chapterId: number; annotations: AnnotationDto[] }
    result: AnnotationDto[]
  }

  /* ---- 卷章树域 ---- */
  'ChapterTree.GetTree': { params: Record<string, never>; result: ChapterNodeDto[] }
  'ChapterTree.CreateVolume': { params: { title: string }; result: number }
  'ChapterTree.CreateChapter': {
    params: { volumeId: number | null; title: string }
    result: number
  }
  'ChapterTree.Rename': {
    params: { kind: ChapterNodeKind; id: number; newTitle: string }
    result: null
  }
  'ChapterTree.DeleteToRecycle': {
    params: { kind: ChapterNodeKind; id: number }
    result: null
  }
  /** 区内换序（赋值 sort_order，邻位序值由前端计算） */
  'ChapterTree.MoveReorder': {
    params: { kind: ChapterNodeKind; id: number; newVolumeId: number | null; newSortOrder: number }
    result: null
  }
  /** 从回收站恢复章节 */
  'ChapterTree.RestoreRecycled': {
    params: { chapterId: number }
    result: null
  }
  /** 彻底删除回收站章节 */
  'ChapterTree.PurgeRecycled': {
    params: { chapterId: number }
    result: null
  }

  /* ---- 导出域（v0.6.4 单一技术栈） ---- */
  'Export.Txt': {
    params: {
      volumeId: number | null
      chapterIds: number[] | null
      volumeSeparator: string | null
      encoding: 'Utf8' | 'Gb18030'
      targetPath: string
    }
    result: ExportResultDto
  }
  'Export.Markdown': {
    params: { volumeId: number | null; chapterIds: number[] | null; targetPath: string }
    result: ExportResultDto
  }

  /* ---- 素材域：素材库 ---- */
  'Material.Search': {
    params: { keyword: string; tagNames: string[] | null; limit: number }
    result: MaterialDto[]
  }
  'Material.ListTags': { params: Record<string, never>; result: string[] }
  'Material.ImportFile': { params: { filePath: string }; result: MaterialDto }
  'Material.Update': { params: MaterialDto; result: MaterialDto }
  'Material.Delete': { params: { materialId: number }; result: null }
  /**
   * 批次 3A 先行登记、批次 4 已完成 C# 白名单登记：IMaterialService.LinkTagAsync
   * （标签不存在自动创建、重复挂载幂等）→ BridgeDispatcher "Material.LinkTag"。
   */
  'Material.LinkTag': {
    params: { materialId: number; tagName: string }
    result: null
  }
  /** 批次 3A 先行登记、批次 4 已完成 C# 登记：IMaterialService.UnlinkTagAsync（未挂载时静默返回） */
  'Material.UnlinkTag': {
    params: { materialId: number; tagName: string }
    result: null
  }
  /**
   * 批次 3A 先行登记、批次 4 已完成 C# 登记：IMaterialService.ImportTextAsync
   * （纯文本导入：剪贴板/文本路径，标题取首行 ≤20 字；sourceType 仅 Clipboard/Manual 两态）。
   * 设定说明：C# 导入队列服务 IMaterialImportService（六态状态机 + QueueChanged 事件）整体未过桥，
   * 素材参考页导入队列区以本方法 + Material.ImportFile 直连导入，队列六态中
   * Queued/Parsing 为前端本地模拟态，Duplicate/Cancelled 仅在队列服务过桥后可达（UI 已如实标注）。
   */
  'Material.ImportText': {
    params: { rawText: string; sourceType: 'Clipboard' | 'Manual'; originRef: string | null }
    result: MaterialDto
  }

  /* ---- 素材域：摘录系列 ---- */
  'Excerpt.CreateFromMaterial': {
    params: { materialId: number; start: number; end: number }
    result: ExcerptDto
  }
  'Excerpt.CreateFromClipboard': {
    params: { contentText: string; title: string | null }
    result: ExcerptDto
  }
  'Excerpt.Update': { params: ExcerptDto; result: ExcerptDto }
  'Excerpt.Delete': { params: { excerptId: number }; result: null }
  'Excerpt.List': { params: Partial<ExcerptQuery>; result: ExcerptDto[] }
  'Excerpt.SetFavorite': {
    params: { excerptId: number; favorite: boolean }
    result: null
  }
  'Excerpt.BuildInsertPayload': {
    params: { excerptId: number }
    result: InsertPayloadDto
  }

  /* ---- 词条域：设定库（全量） ---- */
  'Entry.Search': {
    params: { keyword: string; entryType: string | null }
    result: EntryDto[]
  }
  'Entry.GetDetail': { params: { entryId: number }; result: EntryDetailDto }
  'Entry.Create': {
    params: { entryType: string; name: string; summary: string }
    result: number
  }
  'Entry.Update': {
    params: {
      entryId: number
      /** null = 该列不变 */
      name: string | null
      summary: string | null
      detailText: string | null
    }
    result: null
  }
  'Entry.Delete': { params: { entryId: number }; result: EntryDeleteImpactDto }
  'Entry.GetRelations': {
    params: { entryId: number }
    result: EntryRelationDto[]
  }
  'Entry.GetAppearance': {
    params: { entryId: number; includeCandidates: boolean }
    result: MentionDto[]
  }
  /* =================================================================================
   * 批次 3A 先行登记区块（设定库详情页写操作），批次 4 已全部完成 C# 白名单登记：
   * Entry.SaveField / AddAlias / RemoveAlias / AddRelation / RemoveRelation 五项
   * 对应 BridgeDispatcher 同名注册（零业务逻辑，纯转发到 IEntryService）。
   * 调用方仍保留 UnknownMethod 容错分支，作为白名单回退时的防御。
   * ================================================================================= */
  /**
   * 保存属性字段值（C# SaveFieldAsync：upsert UNIQUE(entry_id, field_id)；valueText 恒 TEXT——
   * Bool 存 "0"/"1"、Number 存不变式十进制字符串、MultiOption 存竖线分隔多值，服务端即时校验）。
   */
  'Entry.SaveField': {
    params: { entryId: number; definitionId: number; valueText: string }
    result: null
  }
  /** 新增别名（C# AddAliasAsync：UNIQUE 去重，重复抛 InvalidArgument；返回别名行主键） */
  'Entry.AddAlias': {
    params: { entryId: number; aliasText: string }
    result: number
  }
  /** 删除别名行（C# RemoveAliasAsync：不存在抛 InvalidArgument） */
  'Entry.RemoveAlias': { params: { aliasId: number }; result: null }
  /**
   * 新增类型化语义关系（C# AddRelationAsync：同向+反向去重、自环拒绝；relType 开放词表，
   * Custom 时 relText 必填；返回新关系行主键）
   */
  'Entry.AddRelation': {
    params: {
      fromEntryId: number
      toEntryId: number
      relType: string
      relText: string
      bidirectional: boolean
    }
    result: number
  }
  /** 删除语义关系行（C# RemoveRelationAsync：不存在抛 InvalidArgument） */
  'Entry.RemoveRelation': { params: { relationId: number }; result: null }
  /**
   * 添加词条图片（v0.7.3 补齐 React 图片导入缺口；C# AddImageAsync：AssetService 白名单/大小校验、
   * sha256 去重 + 缩略图 + EntryImage 登记；filePath 来自 App.PickOpenFile）。返回 EntryImage 行主键。
   */
  'Entry.AddImage': { params: { entryId: number; filePath: string }; result: number }
  /** 删除词条图片（C# RemoveImageAsync：EntryImage 行删除 + 资源引用计数-1） */
  'Entry.RemoveImage': { params: { entryImageId: number }; result: null }
  /**
   * 人工确认候选提及（C# IMentionScanService.ConfirmAsync：status→Confirmed，计入出场统计）
   */
  'Mention.Confirm': { params: { mentionId: number }; result: null }
  /** 人工忽略提及（C# IMentionScanService.IgnoreAsync：status→Ignored，永不再入候选） */
  'Mention.Ignore': { params: { mentionId: number }; result: null }

  /* ---- 时间线域 ---- */
  'Timeline.GetEras': { params: Record<string, never>; result: StoryEraDto[] }
  /** 新建纪元（v0.7.2 补齐 v0.6.4 迁移缺口：React 版此前无纪元创建入口，导致新项目无法登记第一个事件） */
  'Timeline.CreateEra': { params: { name: string }; result: StoryEraDto }
  /* ---- v1.0.16：纪元重命名 / 删除 ---- */
  'Timeline.RenameEra': { params: { eraId: number; name: string }; result: StoryEraDto }
  'Timeline.DeleteEra': { params: { eraId: number }; result: null }
  'Timeline.GetEvents': { params: Partial<TimelineFilter>; result: TimelineEventDto[] }
  'Timeline.CreateEvent': {
    params: TimelineEventEditDto
    result: TimelineEventDto
  }
  'Timeline.UpdateEvent': {
    params: { eventId: number; edit: TimelineEventEditDto }
    result: null
  }
  /**
   * 批次 3B 先行登记、批次 4 已完成 C# 白名单登记：ITimelineService.DeleteEventAsync
   * → BridgeDispatcher "Timeline.DeleteEvent"（删除事件并级联清理关联链接）。
   */
  'Timeline.DeleteEvent': { params: { eventId: number }; result: null }
  /** 同上先例：事件↔词条关联三方法（C# ITimelineService.LinkEntry/UnlinkEntry/GetLinkedEntriesAsync） */
  'Timeline.LinkEntry': {
    params: { eventId: number; entryId: number; role: TimelineRole }
    result: null
  }
  'Timeline.UnlinkEntry': {
    params: { eventId: number; entryId: number; role: TimelineRole }
    result: null
  }
  'Timeline.GetLinkedEntries': {
    params: { eventId: number }
    result: EntryBriefDto[]
  }

  /* ---- 剧情板域 ---- */
  'PlotBoard.GetArcs': { params: Record<string, never>; result: StoryArcDto[] }
  /** 新建故事线（v0.7.2 补齐迁移缺口：此前 React 版无故事线创建入口，新项目无法创建剧情卡） */
  'PlotBoard.CreateArc': { params: { name: string; kind: StoryArcKind }; result: StoryArcDto }
  'PlotBoard.GetCards': { params: { arcId: number | null }; result: PlotCardDto[] }
  'PlotBoard.CreateCard': { params: PlotCardEditDto; result: PlotCardDto }
  'PlotBoard.UpdateCard': {
    params: { cardId: number; edit: PlotCardEditDto }
    result: null
  }
  'PlotBoard.MoveCard': {
    params: { cardId: number; newStatus: PlotCardStatus; newSortOrder: number }
    result: null
  }
  'PlotBoard.LinkChapter': {
    params: { cardId: number; chapterId: number }
    result: null
  }
  'PlotBoard.UnlinkChapter': {
    params: { cardId: number; chapterId: number }
    result: null
  }
  'PlotBoard.GetProgress': {
    params: Record<string, never>
    result: PlotProgressDto
  }
  /**
   * 批次 3B 先行登记、批次 4 已完成 C# 白名单登记：卡↔时间轴事件关联两方法
   * （IPlotBoardService.LinkEvent/UnlinkEventAsync → "PlotBoard.LinkEvent/UnlinkEvent"）。
   */
  'PlotBoard.LinkEvent': {
    params: { cardId: number; eventId: number }
    result: null
  }
  'PlotBoard.UnlinkEvent': {
    params: { cardId: number; eventId: number }
    result: null
  }

  /* ---- 伏笔域 ---- */
  'Foreshadow.GetList': { params: { status: ForeshadowStatus | null }; result: ForeshadowDto[] }
  'Foreshadow.Create': { params: ForeshadowEditDto; result: ForeshadowDto }
  'Foreshadow.Update': {
    params: {
      foreshadowId: number
      title: string
      description: string
      expectedPayoffChapterId: number | null
    }
    result: null
  }
  'Foreshadow.MarkPaid': {
    params: { id: number; payoffChapterId: number }
    result: null
  }
  'Foreshadow.MarkPlanted': {
    params: { id: number; auditNote: string | null }
    result: null
  }
  'Foreshadow.MarkPendingPayoff': {
    params: { id: number; auditNote: string | null }
    result: null
  }
  'Foreshadow.MarkDropped': {
    params: { id: number; note: string }
    result: null
  }
  'Foreshadow.GetUnpaidReminders': {
    params: { minGapChapters: number }
    result: ForeshadowDto[]
  }
  'Foreshadow.LinkEntry': {
    params: { id: number; entryId: number }
    result: null
  }
  'Foreshadow.UnlinkEntry': {
    params: { id: number; entryId: number }
    result: null
  }

  /* ---- 写作统计域 ---- */
  'WritingStats.GetGoal': { params: Record<string, never>; result: WritingGoalDto }
  'WritingStats.SaveGoal': { params: WritingGoalDto; result: WritingGoalDto }
  'WritingStats.GetDaily': {
    /** 日期范围两端含（ISO yyyy-MM-dd，对齐 C# DateRange 的 ISO 传输格式） */
    params: { range: { from: string; to: string } }
    result: { days: Array<{ statDate: string; wordsAdded: number; wordsDeleted: number; wordsNet: number; chaptersTouched: number }>; writingStreakDays: number }
  }
  'WritingStats.GetChapterStats': {
    params: Record<string, never>
    result: ChapterStatsDto
  }
  'WritingStats.GetProgress': {
    params: Record<string, never>
    result: WritingProgressDto
  }

  /* ---- 备份域 ---- */
  'Backup.BackupNow': { params: { type: BackupType }; result: BackupResultDto }
  'Backup.List': { params: Record<string, never>; result: BackupRecordDto[] }
  'Backup.Restore': {
    /** targetDir 可省（null = 当前项目目录） */
    params: { backupPath: string; targetDir: string | null }
    result: null
  }
  'Backup.RunIntegrityCheck': {
    params: { full: boolean }
    result: IntegrityReportDto
  }

  /* ---- 全局搜索域（12 域聚合） ---- */
  'GlobalSearch.Search': {
    params: {
      keyword: string
      /** null/空 = 全部 12 域 */
      domains: SearchDomain[] | null
      exactMatch: boolean
      includeAlias: boolean
      limit: number
    }
    result: GlobalSearchResultDto
  }

  /* ---- 宿主路由跳转（AD-076 宿主路由；批次 6 扩参 chapterId/offset/length 触发宿主跳章定位；
   *      v0.6.3 P2-1 扩参 entryId：宿主内存态记录当前选中词条（RelationGraph/Worldbuilding 联动） ---- */
  'App.Navigate': {
    params: {
      page: string
      /** 跳章定位：目标章节 id（有值时宿主切写作台层并定位编辑器） */
      chapterId?: number
      /** 命中起点偏移（UTF-16 char 0 基） */
      offset?: number
      /** 命中长度（0 = 仅落光标） */
      length?: number
      /** 词条选中联动：目标词条 id（宿主记录选中态，供原生设定库页恢复选中） */
      entryId?: number
    }
    result: null
  }

  /* ---- 全局设置（v0.6.3 P2-2）：数据根 settings.json 全局键（AppPaths.Get/SetGlobalSetting），
   *      未打开项目同样生效；仅开放 ui.* 前缀键（数据根 dataRoot 等系统键禁止前端改写） ---- */
  'App.GetGlobalSetting': {
    params: { key: string }
    result: string | null
  }
  'App.SetGlobalSetting': {
    params: { key: string; value: string }
    result: null
  }
  /** 开关内嵌浏览器侧栏（v0.7.8：url 缺省=开关；写作台工具栏「浏览器」按钮调用） */
  /** v1.0.13：前端热区窗口缩放（edge: l/r/t/b/tl/tr/bl/br；坐标=DIP screenX/Y） */
  'App.WindowResizeBegin': { params: { edge: string; x: number; y: number }; result: null }
  'App.WindowResizeMoveTo': { params: { x: number; y: number }; result: null }
  'App.WindowResizeEnd': { params: Record<string, never>; result: null }
  /** v1.0.12 探针：前端诊断日志回传（拖拽流死因定位用） */
  'App.DebugLog': { params: { text: string }; result: null }
  'App.WindowDragBegin': { params: { x: number; y: number }; result: null }
  'App.WindowDragMoveTo': { params: { x: number; y: number }; result: null }
  'App.WindowDragEnd': { params: Record<string, never>; result: null }
  'App.WindowMinimize': { params: Record<string, never>; result: null }
  'App.WindowMaximizeToggle': { params: Record<string, never>; result: null }
  'App.WindowClose': { params: Record<string, never>; result: null }
  'App.BrowserToggle': { params: Record<string, never>; result: null }
  /** 浏览器侧栏导航（空网址 = 打开必应首页） */
  'App.BrowserNavigate': { params: { url: string }; result: null }

  /* ---- 文件保存域（v0.7.0）：草稿另存到自选磁盘位置 ---- */
  'App.PickSaveFile': {
    params: { title?: string | null; defaultName?: string | null; filter?: string | null }
    result: string | null
  }
  'App.SaveTextFile': {
    params: { path: string; content: string }
    result: null
  }
  'App.PickFolder': {
    params: { title?: string | null; initialDir?: string | null }
    result: string | null
  }
  'App.PickOpenFile': {
    params: { title?: string | null; filter?: string | null }
    result: string | null
  }

  /* ---- v1.0.14：工作台项目级导出（自动分卷分章） ---- */
  'Export.ProjectBundle': {
    params: { dbPath: string; outDir?: string | null; format?: string | null }
    result: { projectName: string; volumeCount: number; chapterCount: number; outputPath: string }
  }
}

/** 方法表 key 联合类型 */
export type BridgeMethod = keyof BridgeMethodTable

/** 取某方法的请求参数类型 */
export type MethodParams<M extends BridgeMethod> = BridgeMethodTable[M]['params']

/** 取某方法的返回结果类型 */
export type MethodResult<M extends BridgeMethod> = BridgeMethodTable[M]['result']

/* =====================================================================================
 * 全局搜索 12 域静态清单（分组渲染与筛选 UI 共用；标签对齐 C# SearchDomainLabels）
 * ===================================================================================== */

/** 12 域枚举值与中文标签（顺序即 UI 展示顺序） */
export const SEARCH_DOMAINS: ReadonlyArray<{ value: SearchDomain; label: string }> = [
  { value: 'ChapterBody', label: '正文' },
  { value: 'ChapterTitle', label: '章节' },
  { value: 'Annotation', label: '批注' },
  { value: 'Material', label: '素材' },
  { value: 'EntryCharacter', label: '人物' },
  { value: 'EntryLocation', label: '地点' },
  { value: 'EntryOrganization', label: '组织' },
  { value: 'EntryItem', label: '物品' },
  { value: 'EntryEvent', label: '事件' },
  { value: 'EntryConcept', label: '概念' },
  { value: 'PlotCard', label: '剧情卡' },
  { value: 'Foreshadow', label: '伏笔' },
]

/* =====================================================================================
 * 软件设置页的偏好键约定（C# IPreferenceService：<域>.<键> 约定，值为 TEXT 字符串）
 * ===================================================================================== */

/** 编辑器四项设置键（批次 2 约定键名，C# 侧为自由 KV 无需登记） */
export const PREFERENCE_KEYS = {
  /** 编辑器正文字体族（CSS font-family 字符串） */
  editorFontFamily: 'editor.fontFamily',
  /** 编辑器字号（px 数值文本） */
  editorFontSize: 'editor.fontSize',
  /** 编辑器行高（1.5~2.4 数值文本） */
  editorLineHeight: 'editor.lineHeight',
  /** 自动保存间隔（毫秒数值文本） */
  editorAutosaveIntervalMs: 'editor.autosaveIntervalMs',
  /** 主题（light / dark） */
  uiTheme: 'ui.theme',
} as const

/** 备份类型中文标签（列表与结果展示共用） */
export const BACKUP_TYPE_LABELS: Record<BackupType, string> = {
  Manual: '手动备份',
  AutoExit: '退出自动备份',
  PreMigration: '迁移前备份',
  PreRestore: '恢复前备份',
}

/* =====================================================================================
 * 批次 3A：素材参考 / 设定库两模块共用展示常量（值与 C# 枚举/DB CHECK 锁定值逐字一致）
 * ===================================================================================== */

/** 素材来源类型（对齐 C# SourceType 枚举 / Material.source_type CHECK） */
export type MaterialSourceType = MaterialDto['sourceType']

/** 素材来源类型中文标签（列表行与详情元信息共用） */
export const SOURCE_TYPE_LABELS: Record<MaterialSourceType, string> = {
  Manual: '手动',
  Txt: 'TXT',
  Epub: 'EPUB',
  Pdf: 'PDF',
  Html: 'HTML',
  Mhtml: 'MHTML',
  Clipboard: '剪贴板',
}

/** 词条六大类型（对齐 C# EntryType 枚举 / Entry.type CHECK） */
export type EntryTypeValue =
  | 'Character'
  | 'Location'
  | 'Organization'
  | 'Item'
  | 'Event'
  | 'Concept'

/** 词条类型中文标签（页签与列表类型徽标共用；顺序即 UI 展示顺序） */
export const ENTRY_TYPE_LABELS: ReadonlyArray<{ value: EntryTypeValue; label: string }> = [
  { value: 'Character', label: '人物' },
  { value: 'Location', label: '地点' },
  { value: 'Organization', label: '组织' },
  { value: 'Item', label: '物品' },
  { value: 'Event', label: '事件' },
  { value: 'Concept', label: '概念' },
]

/** 词条类型值 → 中文标签反查表 */
export const ENTRY_TYPE_LABEL_MAP: Record<EntryTypeValue, string> = Object.fromEntries(
  ENTRY_TYPE_LABELS.map((t) => [t.value, t.label]),
) as Record<EntryTypeValue, string>

/** 属性字段值类型中文标签（对齐 C# EntryFieldValueType 九值，AD-057） */
export const FIELD_VALUE_TYPE_LABELS: Record<string, string> = {
  Text: '单行文本',
  MultiText: '多行文本',
  Number: '数字',
  Date: '日期',
  FuzzyDate: '模糊日期',
  Option: '单选',
  MultiOption: '多选',
  Bool: '开关',
  EntryRef: '词条引用',
}

/** 关系类型下拉项（对齐 C# EntryRelationType 枚举；rel_type 无 CHECK、开放词表，Custom 需填说明） */
export const ENTRY_RELATION_TYPES: ReadonlyArray<{ value: string; label: string }> = [
  { value: 'ParentChild', label: '亲子' },
  { value: 'MasterStudent', label: '师徒' },
  { value: 'Hostile', label: '敌对' },
  { value: 'BelongsTo', label: '隶属' },
  { value: 'LocatedAt', label: '位于' },
  { value: 'Owns', label: '持有' },
  { value: 'Friend', label: '朋友' },
  { value: 'Lover', label: '恋人' },
  { value: 'Related', label: '泛关联' },
  { value: 'Custom', label: '自定义' },
]

/** 关系类型值 → 中文标签（未知开放词表值原样回显） */
export function relationTypeLabel(relType: string): string {
  return ENTRY_RELATION_TYPES.find((t) => t.value === relType)?.label ?? relType
}

/** 导入队列六态中文标签（对齐 C# ImportQueueState 状态机，Modules/03 §3.1） */
export const IMPORT_QUEUE_STATE_LABELS: Record<
  'Queued' | 'Parsing' | 'Succeeded' | 'Failed' | 'Duplicate' | 'Cancelled',
  string
> = {
  Queued: '已入队',
  Parsing: '解析中',
  Succeeded: '成功',
  Failed: '失败',
  Duplicate: '重复跳过',
  Cancelled: '已取消',
}
