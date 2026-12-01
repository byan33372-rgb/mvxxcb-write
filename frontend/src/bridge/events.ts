/**
 * Bridge 宿主事件清单（宿主 → UI 主动推送）
 *
 * 事件名对齐结果（批次 2，与 C# Mojing.App/Bridge/BridgeEventPusher.cs / BridgeHost.PushEvent 逐字一致）：
 * C# 侧推送形 = { kind:'event', name, payload }，payload 键经 camelCase 序列化（BridgeHost.EventJsonOptions）。
 *
 *   | 前端事件名常量       | C# 推送事件名（逐字）     | C# 来源消息                  | payload                            |
 *   |----------------------|---------------------------|------------------------------|------------------------------------|
 *   | chapterSaved         | "ChapterSaved"            | ChapterSavedMessage          | {chapterId, savedAtUtc, deltas[]}  |
 *   | materialChanged      | "MaterialChanged"         | MaterialChangedMessage       | {materialId, changeKind}           |
 *   | excerptChanged       | "MaterialExcerptChanged"  | MaterialExcerptChangedMessage| {excerptId, changeKind}            |
 *   | entriesChanged       | "EntriesChanged"          | EntriesChangedMessage        | {entryIds[], kind}                 |
 *   | statsChanged         | "StatsChanged"            | StatsChangedMessage          | {statDate}                         |
 *   | timelineChanged      | "TimelineChanged"         | TimelineChangedMessage       | {eventIds[]}                       |
 *   | plotCardStatus       | "CardStatusChanged"       | CardStatusChangedMessage     | {cardId, oldStatus, newStatus}     |
 *   | foreshadowChanged    | "ForeshadowChanged"       | ForeshadowChangedMessage     | {foreshadowId}                     |
 *   | appNavigate          | "app.navigate"            | App.Navigate 方法触发的路由确认 | {page}                           |
 *   | autosaveStatus       | "autosave.status"（预留） | 编辑器保存状态（C# 尚未推送） | 见 AutosaveStatusPayload           |
 *   | workspaceStatus      | "workspace.status"（预留）| 工作区快照（C# 尚未推送）     | 见 WorkspaceStatusPayload          |
 *
 * 标注"预留"的事件：前端订阅已就位，C# 侧推送上线后自动生效（状态栏当前保持空态占位）。
 */

/** 自动保存状态事件载荷（autosave.status，预留） */
export interface AutosaveStatusPayload {
  /** saved = 已保存 / saving = 保存中 / error = 失败 */
  state: 'saved' | 'saving' | 'error'
  /** 最近一次成功保存的本地时间文本（如 14:23） */
  savedTime?: string
  /** 失败时的中文原因（state=error 时有值） */
  errorMessage?: string
}

/** 章节保存事件载荷（ChapterSaved，对齐 C# ChapterSavedMessage） */
export interface ChapterSavedPayload {
  chapterId: number
  savedAtUtc: string
  /** 本次保存的编辑增量（空列表 = 整章级替换） */
  deltas: Array<{ position: number; delta: number }>
}

/** 素材/摘录变更事件载荷（MaterialChanged / MaterialExcerptChanged） */
export interface MaterialChangedPayload {
  materialId?: number
  excerptId?: number
  changeKind: 'Created' | 'Updated' | 'Deleted' | 'TagChanged'
}

/** 词条变更事件载荷（EntriesChanged） */
export interface EntriesChangedPayload {
  entryIds: number[]
  kind: 'Created' | 'Updated' | 'Deleted'
}

/** 统计变更事件载荷（StatsChanged） */
export interface StatsChangedPayload {
  /** 变更统计日（ISO yyyy-MM-dd） */
  statDate: string
}

/** 时间线变更事件载荷（TimelineChanged） */
export interface TimelineChangedPayload {
  eventIds: number[]
}

/** 剧情卡状态流转事件载荷（CardStatusChanged） */
export interface CardStatusChangedPayload {
  cardId: number
  oldStatus: string
  newStatus: string
}

/** 伏笔变更事件载荷（ForeshadowChanged） */
export interface ForeshadowChangedPayload {
  foreshadowId: number
}

/** 宿主路由确认事件载荷（app.navigate：App.Navigate 请求后宿主回推最终路由） */
/** 内嵌浏览器侧栏开关推送（v0.7.9）：React 收起批注面板/收窄章节树防常态挤压 */
export interface BrowserSidebarChangedPayload {
  /** true=侧栏打开（写作区让位收起右面板） */
  open?: boolean
}

export interface AppNavigatePayload {
  page: string
}

/** 工作区快照事件载荷（workspace.status，预留：状态栏数据源） */
export interface WorkspaceStatusPayload {
  projectName?: string | null
  /** 当前项目库绝对路径（v0.6.4：原生顶栏切换项目时随事件推送，图片虚拟主机按此取图） */
  projectDbPath?: string | null
  chapterTitle?: string | null
  wordCount?: number | null
  /** 写作进度 0~100 */
  progressPercent?: number | null
}

/** 事件名常量表（前端模块统一引用，禁止手写事件名字符串；值与 C# 推送逐字一致） */
export const BRIDGE_EVENTS = {
  /** 章节正文已保存（C# "ChapterSaved"） */
  chapterSaved: 'ChapterSaved',
  /** 素材变更（C# "MaterialChanged"） */
  materialChanged: 'MaterialChanged',
  /** 摘录变更（C# "MaterialExcerptChanged"） */
  excerptChanged: 'MaterialExcerptChanged',
  /** 词条变更（C# "EntriesChanged"） */
  entriesChanged: 'EntriesChanged',
  /** 每日统计变更（C# "StatsChanged"） */
  statsChanged: 'StatsChanged',
  /** 时间线变更（C# "TimelineChanged"） */
  timelineChanged: 'TimelineChanged',
  /** 剧情卡状态流转（C# "CardStatusChanged"） */
  plotCardStatus: 'CardStatusChanged',
  /** 伏笔变更（C# "ForeshadowChanged"） */
  foreshadowChanged: 'ForeshadowChanged',
  /** 宿主路由确认（C# "app.navigate"） */
  appNavigate: 'app.navigate',
  /** 内嵌浏览器侧栏开关（v0.7.9，C# "BrowserSidebarChanged"） */
  browserSidebarChanged: 'BrowserSidebarChanged',
  /** 自动保存状态（预留：C# 尚未推送，订阅先行） */
  autosaveStatus: 'autosave.status',
  /** 工作区状态快照（预留：C# 尚未推送，订阅先行） */
  workspaceStatus: 'workspace.status',
} as const
