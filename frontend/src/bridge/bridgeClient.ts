/**
 * Bridge 客户端抽象层
 *
 * 设计要点：
 * - 唯一出口：所有模块页通过 `import { bridge } from '@/bridge'` 调用宿主，
 *   不允许直接触碰 window.chrome.webview；
 * - 协议（与 C# Mojing.App/Bridge/BridgeDispatcher.cs 逐字对齐）：
 *     请求：{ id, method, params } —— method 为 C# 白名单方法名（{Domain}.{Method} 帕斯卡式）；
 *     响应：{ id, result, error } —— result/error 互补恒回填其一为 null，error = {code, message}；
 *     事件：{ kind:'event', name, payload }（宿主推送，解析层宽容兼容缺 kind 的简化形）；
 * - 降级策略：当前环境没有 WebView2 宿主（window.chrome.webview 不存在）时，
 *   自动切换为 Mock 数据源——请求立即以"结构化空态"数据 resolve、事件无来源，
 *   模块页因此可安全渲染空态，而不是报错（禁止假数据，见 mockRespond 注释）；
 * - Bridge 就绪后无缝切换：C# 侧注入 webview 消息回路后，无需改动任何 UI 代码。
 */
import { normalizeKeys } from './normalize'
import type {
  BridgeEvent,
  BridgeErrorPayload,
  BridgeRequest,
  BridgeResponse,
  WorkspaceStatus,
} from './types'
import type {
  BridgeMethodTable,
  MethodParams,
  MethodResult,
} from './methods'

/** WebView2 注入的宿主桥最小接口 */
interface WebView2Host {
  postMessage(message: string): void
  addEventListener(
    type: 'message',
    listener: (event: { data: unknown }) => void,
  ): void
  removeEventListener(
    type: 'message',
    listener: (event: { data: unknown }) => void,
  ): void
}

/** 请求超时时间：宿主无响应时避免 Promise 永久悬挂 */
const REQUEST_TIMEOUT_MS = 15_000

function detectHost(): WebView2Host | null {
  // WebView2 环境下 window.chrome.webview 由宿主注入
  const webview = (window as unknown as { chrome?: { webview?: WebView2Host } })
    .chrome?.webview
  return webview ?? null
}

/** 挂起请求条目：resolve 参数用 never（底型），任意具体 T 的 resolve 都可安全入表 */
interface PendingEntry {
  resolve: (value: never) => void
  reject: (reason: Error) => void
  timer: ReturnType<typeof setTimeout>
}

class BridgeClient {
  /** 是否连接了真实 C# 宿主（false = Mock 模式） */
  public readonly isHostAvailable: boolean

  private readonly host: WebView2Host | null
  private nextRequestId = 0
  /** 请求 id → 挂起请求条目 */
  private readonly pending = new Map<string, PendingEntry>()
  /** 事件名 → 监听器集合 */
  private readonly listeners = new Map<
    string,
    Set<(payload: unknown) => void>
  >()

  constructor() {
    this.host = detectHost()
    this.isHostAvailable = this.host !== null
    if (this.host) {
      // 真实宿主：监听宿主回写的 message 事件
      this.host.addEventListener('message', this.onHostMessage)
    }
    // Mock 模式不需要任何初始化——call() 直接走 mock 分支
  }

  /* ==================================================================================
   * 对外 API
   * ================================================================================== */

  /**
   * 发起白名单方法调用（模块页唯一入口，方法名受 methods.ts 类型约束）。
   * 真实环境：postMessage → 宿主白名单分发 → {id,result,error} 回包；
   * Mock 环境：按方法名返回结构化空态数据。
   */
  public async call<M extends keyof BridgeMethodTable>(
    method: M,
    params?: MethodParams<M>,
  ): Promise<MethodResult<M>> {
    const raw = await this.requestInternal<unknown>(
      method as string,
      params as unknown,
    )
    // C# 直出 PascalCase 属性名：统一规范化为 camelCase 后再交给调用方（键名重写，不改值语义）
    return normalizeKeys(raw) as MethodResult<M>
  }

  /** 订阅宿主事件，返回取消订阅函数 */
  public subscribe<T>(name: string, listener: (payload: T) => void): () => void {
    let set = this.listeners.get(name)
    if (!set) {
      set = new Set()
      this.listeners.set(name, set)
    }
    set.add(listener as (payload: unknown) => void)
    return () => {
      set?.delete(listener as (payload: unknown) => void)
    }
  }

  /* ==================================================================================
   * 内部实现
   * ================================================================================== */

  /** 发起请求（类型化 call 的底座；无宿主走 Mock 空态） */
  private requestInternal<T>(method: string, params: unknown): Promise<T> {
    if (!this.host) {
      return Promise.resolve(mockRespond<T>(method))
    }
    const requestId = `req-${++this.nextRequestId}`
    const request: BridgeRequest = {
      id: requestId,
      method,
      // params 可省略（宿主端 params 缺省走默认构造）
      params: params ?? {},
    }
    return new Promise<T>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(requestId)
        reject(new Error(`Bridge 请求超时: ${method}`))
      }, REQUEST_TIMEOUT_MS)
      this.pending.set(requestId, {
        resolve: resolve as unknown as (value: never) => void,
        reject,
        timer,
      })
      // host 在 requestInternal 开头已判空，这里 TS 需显式断言收窄
      this.host!.postMessage(JSON.stringify(request))
    })
  }

  /** 宿主回写消息：按结构分发到响应表或事件总线 */
  private readonly onHostMessage = (event: { data: unknown }) => {
    const parsed = this.parseMessage(event.data)
    if (!parsed) return
    if (parsed.type === 'response') {
      this.resolvePending(parsed.response)
    } else {
      this.dispatchEvent(parsed.event)
    }
  }

  /**
   * 宽容解析宿主消息，非法数据静默丢弃（防御宿主侧 bug）：
   * - 标准 C# 响应：{id, result, error}（error = {code,message} 或 null）；
   * - 旧脚手架响应形（防御性兼容，宿主现行协议不会发）：{kind:'response', requestId, ok, data, error}；
   * - 事件：{kind:'event', name, payload} 或缺 kind 但带 name 的对象。
   */
  private parseMessage(
    data: unknown,
  ):
    | { type: 'response'; response: BridgeResponse }
    | { type: 'event'; event: BridgeEvent }
    | null {
    if (typeof data === 'string') {
      try {
        data = JSON.parse(data)
      } catch {
        return null
      }
    }
    if (typeof data !== 'object' || data === null) return null
    const msg = data as Record<string, unknown>

    // ---- 事件优先判定：kind=event，或无 id/result/error 但带 name 字段 ----
    const looksLikeEvent =
      msg.kind === 'event' ||
      (msg.name !== undefined &&
        msg.id === undefined &&
        msg.result === undefined &&
        msg.requestId === undefined)
    if (looksLikeEvent && typeof msg.name === 'string') {
      return {
        type: 'event',
        event: { kind: 'event', name: msg.name, payload: msg.payload },
      }
    }

    // ---- C# 标准响应：{id, result, error:{code,message}|null} ----
    if ('result' in msg || 'error' in msg) {
      const errorRaw = msg.error
      let error: BridgeErrorPayload | null = null
      if (typeof errorRaw === 'string') {
        // 防御：宿主若回纯文本错误（旧形），统一包装为结构化错误
        error = { code: 'InternalError', message: errorRaw }
      } else if (
        typeof errorRaw === 'object' &&
        errorRaw !== null &&
        'code' in errorRaw
      ) {
        const e = errorRaw as Record<string, unknown>
        error = {
          code: typeof e.code === 'string' ? e.code : 'InternalError',
          message: typeof e.message === 'string' ? e.message : '未知错误',
        }
      }
      return {
        type: 'response',
        response: {
          id: (msg.id as string | null) ?? null,
          result: (msg.result as unknown) ?? null,
          error,
        },
      }
    }

    // ---- 旧脚手架响应形（防御性兼容）：{kind:'response', requestId, ok, data, error} ----
    if (msg.kind === 'response' && typeof msg.requestId === 'string') {
      const ok = msg.ok === true
      const legacyError = typeof msg.error === 'string' ? msg.error : '宿主返回未知错误'
      return {
        type: 'response',
        response: {
          id: msg.requestId,
          result: ok ? ((msg.data as unknown) ?? null) : null,
          error: ok ? null : { code: 'InternalError', message: legacyError },
        },
      }
    }
    return null
  }

  /** 匹配请求 id，唤醒挂起的 Promise（error.code 也挂到 Error 对象上便于 UI 按码容错） */
  private resolvePending(response: BridgeResponse): void {
    const entry = response.id !== null ? this.pending.get(response.id) : undefined
    if (!entry) return
    clearTimeout(entry.timer)
    if (response.id !== null) this.pending.delete(response.id)
    if (response.error === null) {
      // data 类型由调用方的泛型 T 保证，此处经 never 收窄
      entry.resolve(response.result as never)
    } else {
      const err = new Error(response.error.message) as Error & { code?: string }
      err.code = response.error.code
      entry.reject(err)
    }
  }

  /** 广播宿主事件给所有订阅者 */
  private dispatchEvent(event: BridgeEvent): void {
    const set = this.listeners.get(event.name)
    if (!set) return
    for (const listener of set) listener(event.payload)
  }
}

/* ===== Mock 数据源 ===== */

/**
 * Mock 响应：只返回"结构正确但为空/未加载"的空态数据（禁止假数据）。
 * 空列表返回 []、计数返回 0、可空对象返回 null，让模块页渲染合法的空态 UI。
 * 注意：真实宿主直出 PascalCase，Mock 直接给 camelCase 空态即与 normalize 后形状一致。
 */
function mockRespond<T>(method: string): T {
  // 空态集合：方法名 → 结构化空值（未列出的方法统一返回 null，调用方自行判空）
  const empties: Record<string, unknown> = {
    // 项目域
    'Project.GetRecent': [],
    'Project.Create': { dbPath: '', name: '', createdAtUtc: '', schemaVersion: 0 },
    'Project.Open': { dbPath: '', name: '', createdAtUtc: '', schemaVersion: 0 },
    // 偏好域：键不存在 → null（与 C# GetAsync 契约一致）
    'Preference.Get': null,
    // 章节树 / 章节文档域
    'ChapterTree.GetTree': [],
    'ChapterDocument.ListVersions': [],
    'ChapterDocument.GetAnnotations': [],
    // 素材域
    'Material.Search': [],
    'Material.ListTags': [],
    'Excerpt.List': [],
    // 词条域
    'Entry.Search': [],
    'Entry.GetRelations': [],
    'Entry.GetAppearance': [],
    // 时间线域
    'Timeline.GetEras': [],
    'Timeline.GetEvents': [],
    // 剧情板域
    'PlotBoard.GetArcs': [],
    'PlotBoard.GetCards': [],
    // 伏笔域
    'Foreshadow.GetList': [],
    // 写作统计域
    'WritingStats.GetGoal': {
      totalTargetWords: 0,
      dailyTargetWords: 0,
      planDueDate: null,
      updatedAtUtc: '',
    },
    'WritingStats.GetDaily': { days: [], writingStreakDays: 0 },
    'WritingStats.GetChapterStats': {
      chapters: [],
      volumes: [],
      totalWords: 0,
      averageChapterLength: 0,
      averageCompletedLength: 0,
      statusCounts: [
        { status: 'Draft', count: 0 },
        { status: 'Writing', count: 0 },
        { status: 'Completed', count: 0 },
        { status: 'Locked', count: 0 },
      ],
    },
    'WritingStats.GetProgress': {
      targetWords: 0,
      currentWords: 0,
      remainingWords: 0,
      progressPercent: 0,
      planDueDate: null,
      daysRemaining: null,
      suggestedDailyWords: null,
      todayTargetMet: false,
    },
    // 备份域
    'Backup.List': [],
    'Backup.BackupNow': {
      success: false,
      filePath: null,
      sha256: null,
      sizeBytes: 0,
      message: 'Mock 模式：宿主未接入，无法执行备份。',
    },
    'Backup.RunIntegrityCheck': { ok: false, issues: ['Mock 模式：宿主未接入，无法执行完整性检查。'], checkedAtUtc: '' },
    // 全局搜索域
    'GlobalSearch.Search': { keyword: '', groups: [], totalHits: 0 },
    // 无返回值 / 无空态语义的方法 → null
  }
  if (method in empties) return empties[method] as T
  return null as T
}

/** 全局单例：模块页统一从 '@/bridge' 导入使用 */
export const bridge = new BridgeClient()

// 兼容旧引用：状态栏类型再导出
export type { WorkspaceStatus }
