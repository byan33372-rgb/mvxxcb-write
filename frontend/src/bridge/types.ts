/**
 * Bridge 通信协议类型定义（UI ↔ C# 宿主）
 *
 * 协议对齐说明（批次 2，与 C# Mojing.App/Bridge/BridgeDispatcher.cs 一一对应）：
 * - 请求：前端 postMessage 一条 JSON 文本 { id, method, params }
 *   （method 为 C# 白名单方法名，命名规则 {Domain}.{Method} 帕斯卡式，如 "Project.GetRecent"）
 * - 响应：宿主回写 { id, result, error }，result / error 互补恒回填其一为 null；
 *   error 结构为 { code, message }（code 为统一错误码，message 为中文话术）
 * - 事件：宿主主动推送 { kind:'event', name, payload }（C# 侧推送格式批次 2 由并行 Agent 定稿，
 *   前端解析层做宽容兼容：无 kind 但带 name 的对象同样按事件处理）
 *
 * 所有消息统一为 JSON 文本经 window.chrome.webview.postMessage 传输。
 */

/** UI → 宿主的请求消息（对齐 C# BridgeDispatcher.HandleMessageAsync 的入参约定） */
export interface BridgeRequest {
  /** 递增的唯一请求 ID，用于匹配响应（字符串；C# 接受字符串或数字） */
  id: string
  /** C# 白名单方法名（{Domain}.{Method} 帕斯卡式），完整清单见 ./methods.ts */
  method: string
  /** 请求参数（按 methods.ts 中各方法的 params 结构传；可省略 = 空对象） */
  params?: unknown
}

/** 宿主 → UI 的错误对象（对齐 C# BridgeDispatcher 内 BridgeError：{code,message}） */
export interface BridgeErrorPayload {
  /** 统一错误码（UnknownMethod / InvalidParams / DuplicateRequest / 业务错误码 / InternalError 等） */
  code: string
  /** 中文话术（业务异常取 MojingException.UserMessage） */
  message: string
}

/** 宿主 → UI 的响应消息（对齐 C# BridgeResponse 记录：{id,result,error}） */
export interface BridgeResponse<T = unknown> {
  /** 与请求一致的 id；宿主解析失败时可能为 null（无 id 可配对，前端忽略） */
  id: string | null
  /** 成功时的结果载荷（无返回值方法为 null） */
  result: T | null
  /** 失败时的错误（成功恒为 null） */
  error: BridgeErrorPayload | null
}

/** 宿主 → UI 的主动事件消息（无 id；C# 侧格式批次 2 并行定稿，此处按清单预留） */
export interface BridgeEvent<T = unknown> {
  kind: 'event'
  /** 事件名，清单见 ./events.ts（如 'chapter.saved'、'autosave.status'） */
  name: string
  payload: T
}

/** 宿主→UI 所有消息的联合类型（响应优先判定，其次事件） */
export type BridgeMessage = BridgeResponse | BridgeEvent

/* =====================================================================================
 * 领域 DTO（镜像 C# Mojing.Core/Dtos 与各 Service 接口记录，字段名 camelCase——
 * C# 端序列化经 PropertyNameCaseInsensitive 反序列化/直出 PascalCase，
 * 前端读取时按 camelCase 声明并做防御性兼容：json 侧 PascalCase 与 camelCase 均可能到达。
 * ——为兼容两侧，统一在前端读取时经 normalize 工具（./normalize.ts）把 PascalCase 转下驼峰。
 * ===================================================================================== */

/* ---- 项目域（IProjectService） ---- */

/** 项目信息（Project.Create / Project.Open 返回） */
export interface ProjectInfoDto {
  /** 库文件绝对路径（项目唯一标识） */
  dbPath: string
  /** 项目名 */
  name: string
  /** 项目创建时间（ISO-8601 UTC） */
  createdAtUtc: string
  /** 当前库 user_version（打开时迁移后的版本号） */
  schemaVersion: number
}

/** 最近项目条目（Project.GetRecent 返回，按 lastOpenedUtc 倒序） */
export interface RecentProjectDto {
  /** 库文件绝对路径 */
  dbPath: string
  /** 项目名 */
  name: string
  /** 最近一次打开时间 */
  lastOpenedUtc: string
  /** 库文件当前是否存在（false → 卡片显示"文件缺失"态） */
  exists: boolean
}

/* ---- 偏好域（IPreferenceService：项目库内 KV） ---- */

/* ---- 写作统计域（IWritingStatsService） ---- */

/** 项目写作目标（WritingStats.GetGoal 返回；0 = 未设置） */
export interface WritingGoalDto {
  /** 全书目标字数（0=未设置） */
  totalTargetWords: number
  /** 每日写作目标字数（0=未设置） */
  dailyTargetWords: number
  /** 计划完成日期（ISO yyyy-MM-dd；null = 未设置） */
  planDueDate: string | null
  /** 最近更新时间（UTC） */
  updatedAtUtc: string
}

/** 单日写作统计（DailyWritingStat 行映射；三分口径 AD-041） */
export interface DailyStatDto {
  /** 统计日（本地日，ISO yyyy-MM-dd） */
  statDate: string
  /** 当日新增字数 */
  wordsAdded: number
  /** 当日删除字数 */
  wordsDeleted: number
  /** 当日净变化 = 新增 − 删除（可为负） */
  wordsNet: number
  /** 当日保存过的章节去重数（>0 即写作日，AD-062） */
  chaptersTouched: number
}

/** 每日统计聚合（WritingStats.GetDaily 返回：区间行集 + 连续写作天数） */
export interface DailyStatsDto {
  /** 区间内逐日统计（日期升序；无数据日不补零行） */
  days: DailyStatDto[]
  /** 连续写作天数（截至今天，今天未写则截至昨天；中断归零） */
  writingStreakDays: number
}

/** 章节统计行（Chapter 联表） */
export interface ChapterStatDto {
  chapterId: number
  /** 所属卷 id；null = 未分卷 */
  volumeId: number | null
  /** 所属卷标题；未分卷为 null */
  volumeTitle: string | null
  title: string
  /** 字数缓存（非空白字符口径，AD-007） */
  wordCount: number
  /** 章节状态（Draft/Writing/Completed/Locked） */
  status: ChapterStatus
  /** 最近更新时间（UTC） */
  updatedAtUtc: string
}

/** 卷级统计（GetChapterStats 各卷汇总） */
export interface VolumeStatDto {
  /** 卷 id；null = 未分卷组 */
  volumeId: number | null
  /** 卷标题（未分卷组固定"未分卷"） */
  title: string
  words: number
  chapterCount: number
}

/** 章节状态分布计数项 */
export interface StatusCountDto {
  status: ChapterStatus
  count: number
}

/** 章节统计聚合（WritingStats.GetChapterStats 返回） */
export interface ChapterStatsDto {
  /** 全部非删除章节行（updated_at 倒序） */
  chapters: ChapterStatDto[]
  /** 各卷汇总（含"未分卷"组） */
  volumes: VolumeStatDto[]
  /** 全书字数合计 */
  totalWords: number
  /** 平均章节长度（非空章节分母；无章为 0） */
  averageChapterLength: number
  /** 已完成章平均长度 */
  averageCompletedLength: number
  /** 章节状态分布（四态计数） */
  statusCounts: StatusCountDto[]
}

/** 目标进度聚合（WritingStats.GetProgress 返回；净口径 AD-041） */
export interface WritingProgressDto {
  /** 全书目标字数（0=未设置） */
  targetWords: number
  /** 当前总字数（非删除章 Σ word_count） */
  currentWords: number
  /** 剩余字数 = max(0, 目标 − 当前) */
  remainingWords: number
  /** 完成进度百分比（0..100，目标未设置恒 0） */
  progressPercent: number
  /** 计划完成日期；null = 未设置 */
  planDueDate: string | null
  /** 距计划完成日期剩余天数（逾期为负；未设置为 null） */
  daysRemaining: number | null
  /** 倒推每日应写目标；逾期或未设置日期为 null */
  suggestedDailyWords: number | null
  /** 今日每日目标是否达成（目标未设置恒 false） */
  todayTargetMet: boolean
}

/* ---- 全局搜索域（IGlobalSearchService，12 域） ---- */

/** 搜索域（对齐 C# SearchDomain 枚举，字符串枚举传输） */
export type SearchDomain =
  | 'ChapterBody'
  | 'ChapterTitle'
  | 'Annotation'
  | 'Material'
  | 'EntryCharacter'
  | 'EntryLocation'
  | 'EntryOrganization'
  | 'EntryItem'
  | 'EntryEvent'
  | 'EntryConcept'
  | 'PlotCard'
  | 'Foreshadow'

/** 统一搜索命中 */
export interface GlobalSearchHitDto {
  /** 域内对象主键 */
  objectId: number
  domain: SearchDomain
  /** 域中文标签（正文/章节/批注/素材/人物/地点/组织/物品/事件/概念/剧情卡/伏笔） */
  domainLabel: string
  /** 结果名称 */
  title: string
  /** 上下文片段（命中词前后约 40 字符；摘录/别名命中带前缀标注） */
  context: string
  /** 可跳转章节 id（正文/章节/批注域有值；素材/词条/卡域 null） */
  chapterId: number | null
  /** 命中起点偏移（正文/批注域有值，0 基 char） */
  offset: number | null
  /** 命中长度（UTF-16 char 数） */
  length: number | null
}

/** 单域结果分组 */
export interface GlobalSearchGroupDto {
  domain: SearchDomain
  domainLabel: string
  hits: GlobalSearchHitDto[]
  /** true = 该域 2s 超时仅得部分结果 */
  partial: boolean
}

/** 全局搜索聚合结果（GlobalSearch.Search 返回） */
export interface GlobalSearchResultDto {
  keyword: string
  groups: GlobalSearchGroupDto[]
  /** 全部域命中合计 */
  totalHits: number
}

/* ---- 备份域（IBackupService） ---- */

/** 备份类型（对齐 C# BackupType 枚举） */
export type BackupType = 'Manual' | 'AutoExit' | 'PreMigration' | 'PreRestore'

/** 单次备份结果（Backup.BackupNow 返回） */
export interface BackupResultDto {
  /** 是否成功（失败时 filePath/sha256 为 null 且 message 含中文原因） */
  success: boolean
  /** 备份包落位路径 */
  filePath: string | null
  /** 备份包 SHA-256（十六进制小写） */
  sha256: string | null
  /** 备份包字节数 */
  sizeBytes: number
  /** 中文结果说明 */
  message: string
}

/** 备份历史条目（Backup.List 返回，createdAtUtc 倒序） */
export interface BackupRecordDto {
  id: number
  type: BackupType
  /** 备份包相对项目目录的路径（AD-064 相对化） */
  filePath: string
  /** 备份创建时间（UTC） */
  createdAtUtc: string
  sizeBytes: number
  sha256: string
  /** 磁盘文件是否存在（false → UI 标"文件缺失"） */
  fileExists: boolean
}

/** 完整性检查报告（Backup.RunIntegrityCheck 返回） */
export interface IntegrityReportDto {
  /** 全部通过为 true */
  ok: boolean
  /** 问题明细（中文，每项一行；为空即全部通过） */
  issues: string[]
  /** 检查完成时间（UTC） */
  checkedAtUtc: string
}

/* ---- 章节树 / 章节文档域（IChapterTreeService / IChapterDocumentService） ---- */

/** 卷章节点种类 */
export type ChapterNodeKind = 'Volume' | 'Chapter'

/** 卷章树节点（扁平有序列表，UI 据此渲染树） */
export interface ChapterNodeDto {
  id: number
  kind: ChapterNodeKind
  /** 父卷 id；卷节点恒 null，章节点 null = 未分卷 */
  parentVolumeId: number | null
  title: string
  sortOrder: number
  /** 字数缓存（仅章有值；卷恒 0） */
  wordCount: number
  /** 章节状态（仅章有值） */
  status: ChapterStatus | null
  createdAtUtc: string
  updatedAtUtc: string
}

/** 章节完整文档（编辑器装载一章的返回载荷） */
export interface ChapterDocumentDto {
  chapterId: number
  volumeId: number | null
  title: string
  bodyText: string
  wordCount: number
  status: ChapterStatus
  outline: string
  createdAtUtc: string
  updatedAtUtc: string
}

/** 章节版本快照条目 */
export interface VersionDto {
  id: number
  chapterId: number
  name: string
  note: string
  source: 'Manual' | 'Auto' | 'PreRestore' | 'Import'
  wordCount: number
  createdAtUtc: string
}

/** 回收站章节条目（ChapterDocument.ListRecycled 返回） */
export interface ChapterDto {
  id: number
  /** 原所属卷 id；null = 原未分卷（恢复时原样保留） */
  volumeId: number | null
  title: string
  wordCount: number
  status: ChapterStatus
  /** 删除时间（UTC；null 不应出现于回收站列表） */
  deletedAtUtc: string | null
  updatedAtUtc: string
}

/** 版本对比段类型 */
export type DiffSegmentKind = 'Unchanged' | 'Added' | 'Deleted' | 'Modified'

/** 单个对比段（旧新双栏对照的一行） */
export interface VersionDiffSegmentDto {
  kind: DiffSegmentKind
  oldText: string
  newText: string
}

/** 版本对比结果（运行时计算、绝不写库） */
export interface VersionDiffDto {
  segments: VersionDiffSegmentDto[]
  wordsAdded: number
  wordsDeleted: number
  paragraphsModified: number
  netChange: number
}

/** 稿件导出结果 */
export interface ExportResultDto {
  targetPath: string
  volumeCount: number
  chapterCount: number
  fileBytes: number
}

/** 章内批注 */
export interface AnnotationDto {
  id: number
  chapterId: number
  /** 锚点起点（0 基 char，含） */
  startOffset: number
  /** 锚点终点（含） */
  endOffset: number
  selectedText: string
  noteText: string
  kind: 'Comment' | 'Highlight' | 'Question' | 'MaterialRef'
  status: 'Open' | 'Resolved'
  /** 锚点失配降级标记 */
  degraded: boolean
  contextBefore: string
  contextAfter: string
  createdAtUtc: string
  updatedAtUtc: string
}

/* ---- 素材域（IMaterialService / IMaterialExcerptService） ---- */

/** 素材行 */
export interface MaterialDto {
  id: number
  title: string
  sourceType: 'Manual' | 'Txt' | 'Epub' | 'Pdf' | 'Html' | 'Mhtml' | 'Clipboard'
  /** 来源定位（文件绝对路径或 clipboard://<时刻>） */
  originRef: string
  contentText: string
  favorite: boolean
  sourceSha256: string | null
  createdAtUtc: string
  updatedAtUtc: string
}

/** 摘录行 */
export interface ExcerptDto {
  id: number
  materialId: number
  title: string
  contentText: string
  /** 位置引用（<anchor>[@<start>-<end>]；用户不可改） */
  positionRef: string
  favorite: boolean
  tags: string[]
  createdAtUtc: string
  updatedAtUtc: string
}

/** 摘录查询条件 */
export interface ExcerptQuery {
  keyword: string | null
  tagNames: string[] | null
  favoriteOnly: boolean | null
  materialId: number | null
  offset: number
  limit: number
}

/** 摘录插入正文载荷 */
export interface InsertPayloadDto {
  materialId: number
  title: string
  text: string
  originRef: string
  /** 溯源 JSON 快照 */
  tracingJson: string
}

/* ---- 词条域（IEntryService） ---- */

/** 词条列表行 */
export interface EntryDto {
  id: number
  /** 类型文本（Character/Location/Organization/Item/Event/Concept） */
  type: string
  name: string
  summary: string
  favorite: boolean
  createdAtUtc: string
  updatedAtUtc: string
}

/** 词条别名行 */
export interface EntryAliasDto {
  id: number
  aliasText: string
  createdAtUtc: string
}

/**
 * 词条属性字段行（批次 3A 类型补充：从 EntryDetailDto.fields 内联形状提升为具名接口，
 * 便于设定库详情页按 value_type 渲染编辑控件时引用；列集对齐 C# EntryFieldDto——
 * 值恒为 TEXT，按定义 value_type 解释，Bool 存 "0"/"1"、MultiOption 存竖线分隔多值）。
 */
export interface EntryFieldDto {
  /** 字段定义主键（写入值时的定位键，Entry.SaveField.definitionId） */
  definitionId: number
  /** 字段键（英文标识，如 birth_date） */
  fieldKey: string
  /** 显示名（如"生日"） */
  label: string
  /** 值类型（九值文本：Text/MultiText/Number/Date/FuzzyDate/Option/MultiOption/Bool/EntryRef，AD-057） */
  valueType: string
  /** Option/MultiOption 选项集（竖线分隔） */
  optionsText: string
  /** 同类型域内显示排序 */
  sortOrder: number
  /** 必填标记（缺失由一致性检查 R06 提示，不阻塞编辑） */
  isRequired: boolean
  /** 停用标记（is_archived，AD-057） */
  isArchived: boolean
  /** 当前值文本（空串=未填写） */
  valueText: string
}

/** 词条详情（八区载荷） */
export interface EntryDetailDto {
  id: number
  type: string
  name: string
  summary: string
  detailText: string
  favorite: boolean
  createdAtUtc: string
  updatedAtUtc: string
  aliases: EntryAliasDto[]
  /** 属性字段当前值（批次 3A 起引用具名 EntryFieldDto；设定库页按 value_type 细化渲染） */
  fields: EntryFieldDto[]
  /** 图片集（relPath 相对项目 attachments/） */
  images: Array<{
    id: number
    entryId: number
    assetId: number
    sortOrder: number
    caption: string
    relPath: string
    thumbRelPath: string | null
    width: number | null
    height: number | null
  }>
  relations: EntryRelationDto[]
  /** 参见链接（from+to 双向合并） */
  links: Array<{
    id: number
    fromEntryId: number
    fromName: string
    toEntryId: number
    toName: string
    note: string
    isOutgoing: boolean
  }>
  confirmedCount: number
  candidateCount: number
  chapterCount: number
  firstChapterId: number | null
  firstChapterTitle: string | null
}

/** 删除词条影响面汇总（删除前确认弹窗数据） */
export interface EntryDeleteImpactDto {
  entryId: number
  name: string
  aliasCount: number
  fieldValueCount: number
  relationCount: number
  linkCount: number
  mentionCount: number
  imageCount: number
}

/** 词条类型化语义关系 */
export interface EntryRelationDto {
  id: number
  fromEntryId: number
  fromName: string
  toEntryId: number
  toName: string
  relType: string
  relText: string
  bidirectional: boolean
  isOutgoing: boolean
}

/** 正文提及行 */
export interface MentionDto {
  id: number
  chapterId: number
  chapterTitle: string
  startOffset: number
  endOffset: number
  matchedText: string
  status: 'Candidate' | 'Confirmed' | 'Ignored'
  contextBefore: string
  contextAfter: string
  createdAtUtc: string
}

/* ---- 时间线域（ITimelineService） ---- */

/** 故事纪元 */
export interface StoryEraDto {
  id: number
  name: string
  sortOrder: number
  createdAtUtc: string
  updatedAtUtc: string
}

/** 时间线事件过滤条件 */
export interface TimelineFilter {
  eraIds: number[] | null
  arcIds: number[] | null
  entryIds: number[] | null
  minSortKey: number | null
  maxSortKey: number | null
}

/**
 * 事件↔词条关联角色（对齐 C# TimelineRole 枚举，批次 3B 补登记）：
 * Timeline.LinkEntry / Timeline.UnlinkEntry 的 role 参数取值。
 */
export type TimelineRole =
  | 'Participant'
  | 'Location'
  | 'Item'
  | 'Cause'
  | 'Result'
  | 'Other'

/** 事件关联词条摘要（对齐 C# EntryBriefDto；Timeline.GetLinkedEntries 返回行） */
export interface EntryBriefDto {
  entryId: number
  /** 词条名（Entry 现值） */
  name: string
  /** 关联角色（TimelineRole 六值文本） */
  role: TimelineRole
}

/** 时间线事件编辑载荷（Create/Update 共用） */
export interface TimelineEventEditDto {
  eraId: number
  title: string
  description: string
  /** 时间原文（null/空白 = 仅先后关系） */
  storyTimeRaw: string | null
  /** 相对时间锚点事件 id */
  anchorEventId: number | null
  /** 泳道故事线 id；null = 未分组 */
  arcId: number | null
  /** 叙事轴挂载章节 id */
  narrativeChapterId: number | null
}

/** 时间轴事件完整行 */
export interface TimelineEventDto {
  id: number
  eraId: number
  title: string
  description: string
  /** 十六位分段排序键；0 = 未锚定待定区哨兵 */
  storySortKey: number
  /** 时间原文，原样保留原样显示 */
  storyTimeRaw: string
  /** 时间精度（Exact/Month/Fuzzy/OrderOnly；OrderOnly=仅先后关系，M6 §9-Q1） */
  timePrecision: 'Exact' | 'Month' | 'Fuzzy' | 'OrderOnly'
  arcId: number | null
  arcName: string | null
  narrativeChapterId: number | null
  chapterTitle: string | null
  createdAtUtc: string
  updatedAtUtc: string
}

/* ---- 剧情板域（IPlotBoardService） ---- */

/**
 * 故事线种类（对齐 C# StoryArcKind 枚举）：PlotBoard.CreateArc 的 kind 参数取值。
 */
export type StoryArcKind =
  | 'Main'
  | 'Sub'
  | 'Growth'
  | 'Romance'
  | 'Conflict'
  | 'Custom'


/** 故事线 */
export interface StoryArcDto {
  id: number
  name: string
  /** 泳道色块（HEX） */
  color: string
  description: string
  /** 旗下剧情卡数量 */
  cardCount: number
  createdAtUtc: string
  updatedAtUtc: string
}

/** 剧情卡状态（四态看板，AD-010） */
export type PlotCardStatus = 'Idea' | 'Drafted' | 'Final' | 'Discarded'

/** 剧情卡 */
export interface PlotCardDto {
  id: number
  arcId: number
  arcName: string
  title: string
  content: string
  status: PlotCardStatus
  sortOrder: number
  /** 关联章节 id 集 */
  chapterIds: number[]
  /** 关联时间轴事件 id 集 */
  eventIds: number[]
  createdAtUtc: string
  updatedAtUtc: string
}

/** 剧情卡编辑载荷（Create/Update 共用；status 只经 MoveCard 流转） */
export interface PlotCardEditDto {
  arcId: number
  title: string
  content: string | null
  /** 列内预计顺序；null = 追加到末尾 */
  sortOrder: number | null
}

/** 卷级进度（PlotBoard.GetProgress 输出；字数读 Chapter.word_count 缓存） */
export interface VolumeProgressDto {
  /** 卷 id；null = 未分卷组 */
  volumeId: number | null
  /** 卷标题（未分卷组固定"未分卷"） */
  title: string
  /** 卷内非删除章节字数合计 */
  words: number
  /** 卷内非删除章节数 */
  chapterCount: number
  /** 卷内已完成章数（status=Completed） */
  completedChapters: number
}

/** 故事线级进度（字数经 CardLink 折算去重） */
export interface ArcProgressDto {
  arcId: number
  name: string
  color: string
  words: number
  cardCount: number
  /** 已定稿卡片数（status=Final） */
  finalCardCount: number
}

/** 剧情规划进度聚合（PlotBoard.GetProgress 输出） */
export interface PlotProgressDto {
  /** 全书非删除章节字数合计 */
  totalWords: number
  /** 全书非删除章节数 */
  totalChapters: number
  /** 全书已完成章数 */
  completedChapters: number
  volumes: VolumeProgressDto[]
  arcs: ArcProgressDto[]
}

/* ---- 伏笔域（IForeshadowService） ---- */

/** 伏笔五态（AD-046） */
export type ForeshadowStatus = 'Planned' | 'Planted' | 'PendingPayoff' | 'PaidOff' | 'Abandoned'

/** 伏笔台账行 */
export interface ForeshadowDto {
  id: number
  title: string
  description: string
  status: ForeshadowStatus
  plantChapterId: number | null
  plantChapterTitle: string | null
  payoffChapterId: number | null
  payoffChapterTitle: string | null
  expectedPayoffChapterId: number | null
  /** 备注/放弃原因/回退审计 */
  note: string
  entryIds: number[]
  createdAtUtc: string
  updatedAtUtc: string
}

/** 伏笔编辑载荷 */
export interface ForeshadowEditDto {
  title: string
  description: string | null
  /** 首次埋设章节 id（Create 必填） */
  plantChapterId: number | null
  expectedPayoffChapterId: number | null
  note: string | null
}

/* ---- 章节状态（多域复用，对齐 C# ChapterStatus 枚举） ---- */

export type ChapterStatus = 'Draft' | 'Writing' | 'Completed' | 'Locked'

/* ---- 状态栏工作区快照（由 Bridge 事件聚合维护，非单一方法返回值） ---- */

/** 状态栏所需的工作区状态快照 */
export interface WorkspaceStatus {
  projectName: string | null
  chapterTitle: string | null
  wordCount: number | null
  /** 自动保存状态：saved / saving / error / none */
  autosave: 'saved' | 'saving' | 'error' | 'none'
  autosaveTime: string | null
  cursorLine: number | null
  cursorColumn: number | null
  /** 写作进度 0~100 */
  progressPercent: number | null
}
