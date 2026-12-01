/**
 * 素材参考页 —— 批次 3A 真数据接入
 *
 * 【三区布局】（参考视觉：暖米纸底 + 墨绿强调，样式全部引用 styles/tokens.css 设计令牌）
 *   左栏：标签导航（Material.ListTags + 标签筛选 + 新建标签）＋ 导入队列区（文件/剪贴板导入 + 六态队列）
 *   中栏：素材列表（Material.Search 关键词防抖 + 标签筛选；行 = 标题 + 来源类型 + 字数；卡片视图后补）
 *   右栏：素材详情（正文只读预览 + 来源 origin_ref + 收藏切换）＋ 摘录区（起止偏移创建/打标/收藏/删除）
 *
 * 【数据流】
 *   - 列表：Material.Search(keyword, tagNames, limit)——关键词空白时 C# 返回默认序列（收藏置顶 + 导入时间倒序）；
 *   - 标签：Material.ListTags（按关联素材数倒序）；"新建标签"走 Material.LinkTag（批次 3A 前端先行、
 *           批次 4 已登记 C# 白名单；如遇白名单回退会得到 UnknownMethod 结构化错误，UI 按码容错并如实提示）；
 *   - 详情：Material.Search 行本身即全量 MaterialDto（含 content_text），选中即得，无需二次请求；
 *   - 摘录：Excerpt.List({materialId}) 按素材过滤；创建走 Excerpt.CreateFromMaterial(start,end)；
 *           打标走 Excerpt.Update（整条 DTO 覆盖，position_ref 用户不可改）；收藏 Excerpt.SetFavorite；
 *   - 事件：订阅宿主 MaterialChanged / MaterialExcerptChanged 广播（导入/更新/删除后自动刷新，
 *           含宿主侧或他端变更；本页自身操作后也做主动刷新兜底，事件与手动刷新幂等）。
 *
 * 【导入队列与六态】
 *   C# 导入队列服务（IMaterialImportService：Queued→Parsing→Succeeded/Failed/Duplicate/Cancelled
 *   状态机 + QueueChanged 事件）【整体未过桥】——本页以 Material.ImportFile（白名单内，直连导入）
 *   与 Material.ImportText（批次 4 已登记 C# 白名单）实现导入，队列区以本地任务行呈现六态：
 *   Queued/Parsing 为前端本地模拟态，Succeeded/Failed 为真实结果；Duplicate（队列默认跳过语义）
 *   与 Cancelled（无取消协议）在直连导入下不可达，UI 如实标注而非伪装。
 *
 * 【如实标注项】
 *   - 摘录"鼠标划选"待编辑器接入后启用：当前以起止字符偏移输入框替代（0 基 UTF-16，服务端自动钳制）；
 *   - 导入文件以"绝对路径输入"替代文件选择对话框（宿主未提供文件对话框 Bridge 方法）。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import {
  AlertTriangle,
  ClipboardPaste,
  FileText,
  FileUp,
  Loader2,
  Plus,
  Quote,
  Search,
  Star,
  Tag,
  Trash2,
  X,
} from 'lucide-react'
import {
  bridge,
  BRIDGE_EVENTS,
  IMPORT_QUEUE_STATE_LABELS,
  SOURCE_TYPE_LABELS,
} from '@/bridge'
import type {
  ExcerptDto,
  MaterialChangedPayload,
  MaterialDto,
  MaterialSourceType,
} from '@/bridge'
import styles from './MaterialsPage.module.css'

/* =====================================================================================
 * 通用小工具（本页局部；MojingException 话术由宿主原样下发，此处只做码级补充标注）
 * ===================================================================================== */

/** 统一错误话术：UnknownMethod 码追加"待白名单登记"标注，其余原样透传（宿主已是中文话术） */
function errText(err: unknown): string {
  const e = err as Error & { code?: string }
  if (e instanceof Error) {
    return e.code === 'UnknownMethod'
      ? `${e.message}（接口待 C# Bridge 白名单登记）`
      : e.message
  }
  return '操作失败：未知错误'
}

/** 页内轻提示（自动消失；不引第三方弹层，保持模块自治） */
interface ToastItem {
  id: number
  kind: 'ok' | 'warn' | 'err'
  text: string
}

/** 队列行（本地导入任务；state 与 C# ImportQueueState 六态同名对齐） */
type ImportQueueState = 'Queued' | 'Parsing' | 'Succeeded' | 'Failed' | 'Duplicate' | 'Cancelled'

interface ImportQueueRow {
  key: string
  name: string
  kind: 'file' | 'clipboard'
  state: ImportQueueState
  message: string | null
  materialId: number | null
}

/** 队列态 → 徽标配色（全部引用令牌色系，见 module.css） */
const QUEUE_STATE_CLASS: Record<ImportQueueState, string> = {
  Queued: styles.stateQueued,
  Parsing: styles.stateParsing,
  Succeeded: styles.stateSucceeded,
  Failed: styles.stateFailed,
  Duplicate: styles.stateDuplicate,
  Cancelled: styles.stateCancelled,
}

/* =====================================================================================
 * 主组件
 * ===================================================================================== */

export function MaterialsPage() {
  /* ---- Toast ---- */
  const [toasts, setToasts] = useState<ToastItem[]>([])
  const toastSeq = useRef(0)
  const toast = useCallback((text: string, kind: ToastItem['kind'] = 'ok') => {
    const id = ++toastSeq.current
    setToasts((prev) => [...prev.slice(-3), { id, kind, text }])
    setTimeout(() => setToasts((prev) => prev.filter((t) => t.id !== id)), 4200)
  }, [])

  /* ---- 标签导航 ---- */
  const [tags, setTags] = useState<string[] | null>(null)
  const [tagsError, setTagsError] = useState<string | null>(null)
  const [selectedTags, setSelectedTags] = useState<Set<string>>(new Set())
  const [tagModalOpen, setTagModalOpen] = useState(false)
  const [newTagText, setNewTagText] = useState('')
  const [tagCreating, setTagCreating] = useState(false)

  /* ---- 素材列表 ---- */
  const [keyword, setKeyword] = useState('')
  const [materials, setMaterials] = useState<MaterialDto[] | null>(null)
  const [listLoading, setListLoading] = useState(true)
  const [listError, setListError] = useState<string | null>(null)
  const [selectedId, setSelectedId] = useState<number | null>(null)

  /* ---- 素材操作 ---- */
  const [favBusy, setFavBusy] = useState(false)
  const [delMaterialOpen, setDelMaterialOpen] = useState(false)
  const [materialDeleting, setMaterialDeleting] = useState(false)

  /* ---- 摘录区 ---- */
  const [excerpts, setExcerpts] = useState<ExcerptDto[] | null>(null)
  const [excerptsLoading, setExcerptsLoading] = useState(false)
  const [excerptsError, setExcerptsError] = useState<string | null>(null)
  const [exStart, setExStart] = useState('')
  const [exEnd, setExEnd] = useState('')
  const [exCreating, setExCreating] = useState(false)
  const [tagEditId, setTagEditId] = useState<number | null>(null)
  const [tagEditValue, setTagEditValue] = useState('')
  const [delExcerptId, setDelExcerptId] = useState<number | null>(null)

  /* ---- 导入队列 ---- */
  const [queue, setQueue] = useState<ImportQueueRow[]>([])
  const [importPath, setImportPath] = useState('')
  const [clipModalOpen, setClipModalOpen] = useState(false)
  const [clipText, setClipText] = useState('')
  const queueSeq = useRef(0)

  /* ---- 选中素材派生值（列表行即全量 DTO，无需二次请求） ---- */
  const selected: MaterialDto | null =
    (materials ?? []).find((m) => m.id === selectedId) ?? null

  /* ===================================================================================
   * 数据装载（loadXxx 均可重入；事件订阅与手动操作共用）
   * =================================================================================== */

  /** 标签装载：Material.ListTags（按关联素材数倒序） */
  const loadTags = useCallback(async () => {
    setTagsError(null)
    try {
      setTags(await bridge.call('Material.ListTags'))
    } catch (err) {
      setTags([])
      setTagsError(errText(err))
    }
  }, [])

  /**
   * 素材列表装载：Material.Search——keyword 空白时 C# 返回默认序列（收藏置顶 + 导入时间倒序）；
   * 标签多选交集过滤（tagNames 非空才传，null = 不过滤）。
   * 选中态跨刷新保持：素材被删除后自动清空选中。
   */
  const loadMaterials = useCallback(async (kw: string, tagSet: Set<string>) => {
    setListLoading(true)
    setListError(null)
    try {
      const rows = await bridge.call('Material.Search', {
        keyword: kw,
        tagNames: tagSet.size > 0 ? [...tagSet] : null,
        limit: 200,
      })
      setMaterials(rows)
      setSelectedId((prev) => (prev !== null && rows.some((r) => r.id === prev) ? prev : null))
    } catch (err) {
      setMaterials([])
      setListError(errText(err))
    } finally {
      setListLoading(false)
    }
  }, [])

  /** 摘录装载：Excerpt.List 按素材过滤（Offset/Limit 必传——C# 契约为无默认值整型） */
  const loadExcerpts = useCallback(async (materialId: number) => {
    setExcerptsLoading(true)
    setExcerptsError(null)
    try {
      setExcerpts(
        await bridge.call('Excerpt.List', {
          keyword: null,
          tagNames: null,
          favoriteOnly: null,
          materialId,
          offset: 0,
          limit: 200,
        }),
      )
    } catch (err) {
      setExcerpts([])
      setExcerptsError(errText(err))
    } finally {
      setExcerptsLoading(false)
    }
  }, [])

  /* ---- 首次装载 + 宿主事件订阅（事件名取自 BRIDGE_EVENTS 常量表，禁止手写字符串） ---- */
  // 事件回调内需要最新筛选条件：用 ref 镜像，避免每次筛选变化重订事件
  const filterRef = useRef({ keyword: '', tags: new Set<string>() })
  filterRef.current = { keyword, tags: selectedTags }
  const selectedIdRef = useRef<number | null>(null)
  selectedIdRef.current = selectedId

  useEffect(() => {
    void loadTags()
    // 首次素材装载由下方关键词防抖 effect 兜住（keyword='' 走 C# 默认序列），此处不重复请求
    const offMaterial = bridge.subscribe<MaterialChangedPayload>(
      BRIDGE_EVENTS.materialChanged,
      () => {
        // 宿主侧素材增删改广播：列表 + 标签计数联动刷新（幂等，含本页自身操作触发的回声）
        void loadTags()
        void loadMaterials(filterRef.current.keyword, filterRef.current.tags)
      },
    )
    const offExcerpt = bridge.subscribe(BRIDGE_EVENTS.excerptChanged, () => {
      const mid = selectedIdRef.current
      if (mid !== null) void loadExcerpts(mid)
    })
    return () => {
      offMaterial()
      offExcerpt()
    }
  }, [loadTags, loadMaterials, loadExcerpts])

  /* ---- 关键词防抖检索（FTS trigram + LIKE 降级，本地 SQLite 开销可忽略） ---- */
  useEffect(() => {
    const timer = setTimeout(() => {
      void loadMaterials(keyword, selectedTags)
    }, 350)
    return () => clearTimeout(timer)
    // selectedTags 变化也走同一防抖通道（toggle 时立即清 timer 重排）
  }, [keyword, selectedTags, loadMaterials])

  /* ---- 选中素材变化 → 装载其摘录列表（Excerpt.List 按素材过滤） ---- */
  useEffect(() => {
    if (selectedId !== null) void loadExcerpts(selectedId)
  }, [selectedId, loadExcerpts])

  /* ===================================================================================
   * 标签导航交互
   * =================================================================================== */

  /** 标签筛选切换（多选交集） */
  const toggleTag = useCallback((name: string) => {
    setSelectedTags((prev) => {
      const next = new Set(prev)
      if (next.has(name)) next.delete(name)
      else next.add(name)
      return next
    })
  }, [])

  /**
   * 新建标签：C# 契约为"标签随素材挂载自动创建"（LinkTagAsync），
   * 无独立建标签方法——要求当前已选中素材，将新标签挂到其上并刷新标签栏。
   */
  const doCreateTag = useCallback(async () => {
    const name = newTagText.trim()
    if (name === '') {
      toast('请输入标签名', 'warn')
      return
    }
    if (selectedId === null) {
      toast('标签随素材挂载创建：请先在中列选中一个素材', 'warn')
      return
    }
    setTagCreating(true)
    try {
      // 批次 4 已登记 C# 白名单；如白名单回退得 UnknownMethod，errText 已带标注
      await bridge.call('Material.LinkTag', { materialId: selectedId, tagName: name })
      toast(`标签「${name}」已挂到当前素材`)
      setTagModalOpen(false)
      setNewTagText('')
      await loadTags()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setTagCreating(false)
    }
  }, [newTagText, selectedId, toast, loadTags])

  /* ===================================================================================
   * 素材操作（收藏 / 删除）
   * =================================================================================== */

  /** 收藏切换：Material.Update 整条 DTO 覆盖式更新（title/content_text/favorite 三列语义） */
  const toggleFavorite = useCallback(
    async (mat: MaterialDto) => {
      setFavBusy(true)
      try {
        const updated = await bridge.call('Material.Update', {
          ...mat,
          favorite: !mat.favorite,
        })
        if (updated) {
          setMaterials((prev) =>
            (prev ?? []).map((m) => (m.id === updated.id ? updated : m)),
          )
        }
      } catch (err) {
        toast(errText(err), 'err')
      } finally {
        setFavBusy(false)
      }
    },
    [toast],
  )

  /** 删除素材：级联清除摘录与标签关联（C# 单事务），确认弹窗在前 */
  const doDeleteMaterial = useCallback(async () => {
    if (selectedId === null) return
    setMaterialDeleting(true)
    try {
      await bridge.call('Material.Delete', { materialId: selectedId })
      toast('素材已删除（关联摘录一并清除）')
      setDelMaterialOpen(false)
      setSelectedId(null)
      // 宿主 MaterialChanged 广播亦会刷新，此处主动刷新兜底（Mock 模式无事件）
      await loadMaterials(filterRef.current.keyword, filterRef.current.tags)
      await loadTags()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setMaterialDeleting(false)
    }
  }, [selectedId, toast, loadMaterials, loadTags])

  /* ===================================================================================
   * 摘录交互（创建 / 打标 / 收藏 / 删除）
   * =================================================================================== */

  /** 创建摘录：起止偏移输入替代鼠标划选（服务端 CreateFromMaterialAsync 偏移越界自动钳制） */
  const doCreateExcerpt = useCallback(async () => {
    if (!selected) return
    const s = Number(exStart)
    const e = Number(exEnd)
    if (!Number.isInteger(s) || !Number.isInteger(e) || s < 0 || e < s) {
      toast('请输入合法的起止偏移（0 基字符数，起点 ≤ 终点）', 'warn')
      return
    }
    setExCreating(true)
    try {
      await bridge.call('Excerpt.CreateFromMaterial', {
        materialId: selected.id,
        start: s,
        end: e,
      })
      toast('摘录已创建')
      setExStart('')
      setExEnd('')
      await loadExcerpts(selected.id)
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setExCreating(false)
    }
  }, [selected, exStart, exEnd, toast, loadExcerpts])

  /** 摘录打标保存：逗号/顿号/分号分隔解析为标签数组，整条 DTO 覆盖回写（position_ref 不改） */
  const saveExcerptTags = useCallback(
    async (excerpt: ExcerptDto) => {
      const tags = tagEditValue
        .split(/[，,、;；\s]+/)
        .map((t) => t.trim())
        .filter((t) => t !== '')
      try {
        const updated = await bridge.call('Excerpt.Update', { ...excerpt, tags })
        // Mock 模式回包可能为 null：有回执才做本地替换，无回执仅刷新提示
        if (updated) {
          setExcerpts((prev) => (prev ?? []).map((e) => (e.id === updated.id ? updated : e)))
        }
        setTagEditId(null)
        toast('摘录标签已保存')
      } catch (err) {
        toast(errText(err), 'err')
      }
    },
    [tagEditValue, toast],
  )

  /** 摘录收藏切换 */
  const toggleExcerptFavorite = useCallback(
    async (excerpt: ExcerptDto) => {
      try {
        await bridge.call('Excerpt.SetFavorite', {
          excerptId: excerpt.id,
          favorite: !excerpt.favorite,
        })
        setExcerpts((prev) =>
          (prev ?? []).map((e) =>
            e.id === excerpt.id ? { ...e, favorite: !e.favorite } : e,
          ),
        )
      } catch (err) {
        toast(errText(err), 'err')
      }
    },
    [toast],
  )

  /** 摘录删除（确认弹窗在前） */
  const doDeleteExcerpt = useCallback(async () => {
    if (delExcerptId === null) return
    const target = delExcerptId
    setDelExcerptId(null)
    try {
      await bridge.call('Excerpt.Delete', { excerptId: target })
      toast('摘录已删除（不影响素材原文）')
      setExcerpts((prev) => (prev ?? []).filter((e) => e.id !== target))
    } catch (err) {
      toast(errText(err), 'err')
    }
  }, [delExcerptId, toast])

  /* ===================================================================================
   * 导入队列（文件直连导入 / 剪贴板导入；六态本地呈现）
   * =================================================================================== */

  const pushQueue = useCallback((name: string, kind: 'file' | 'clipboard'): ImportQueueRow => {
    const row: ImportQueueRow = {
      key: `q${++queueSeq.current}`,
      name,
      kind,
      state: 'Queued',
      message: null,
      materialId: null,
    }
    setQueue((prev) => [row, ...prev])
    return row
  }, [])

  const patchQueue = useCallback((key: string, patch: Partial<ImportQueueRow>) => {
    setQueue((prev) => prev.map((r) => (r.key === key ? { ...r, ...patch } : r)))
  }, [])

  /**
   * 按路径导入：Material.ImportFile（白名单内，直连导入——解析 + 落库 + FTS 同步 + 广播）。
   * 宿主未提供文件选择对话框 Bridge 方法，暂以绝对路径输入替代（如实标注）。
   */
  const doImportFile = useCallback(async () => {
    const p = importPath.trim()
    if (p === '') {
      toast('请输入要导入的文件绝对路径', 'warn')
      return
    }
    const row = pushQueue(p, 'file')
    patchQueue(row.key, { state: 'Parsing', message: '正在解析并落库…' })
    try {
      const mat = await bridge.call('Material.ImportFile', { filePath: p })
      patchQueue(row.key, {
        state: 'Succeeded',
        message: `已导入《${mat?.title ?? p}》`,
        materialId: mat?.id ?? null,
      })
      toast('导入成功')
      setImportPath('')
      await loadMaterials(filterRef.current.keyword, filterRef.current.tags)
      await loadTags()
    } catch (err) {
      patchQueue(row.key, { state: 'Failed', message: errText(err) })
    }
  }, [importPath, pushQueue, patchQueue, toast, loadMaterials, loadTags])

  /** 纯文本导入公共体：Material.ImportText（批次 4 已登记 C# 白名单；剪贴板/文本两入口共用） */
  const importTextNow = useCallback(
    async (raw: string, name: string) => {
      const row = pushQueue(name, 'clipboard')
      patchQueue(row.key, { state: 'Parsing', message: '正在落库…' })
      try {
        const mat = await bridge.call('Material.ImportText', {
          rawText: raw,
          sourceType: 'Clipboard',
          originRef: `clipboard://${new Date().toISOString()}`,
        })
        patchQueue(row.key, {
          state: 'Succeeded',
          message: `已导入《${mat?.title ?? name}》`,
          materialId: mat?.id ?? null,
        })
        toast('剪贴板导入成功')
        await loadMaterials(filterRef.current.keyword, filterRef.current.tags)
        await loadTags()
      } catch (err) {
        patchQueue(row.key, { state: 'Failed', message: errText(err) })
      }
    },
    [pushQueue, patchQueue, toast, loadMaterials, loadTags],
  )

  /**
   * 剪贴板导入：优先 navigator.clipboard.readText()（WebView2 受权限策略约束），
   * 读取失败或为空时回退到粘贴框（textarea 手动粘贴），最终统一走 Material.ImportText。
   */
  const doImportClipboard = useCallback(async () => {
    let text: string | null = null
    try {
      text = await navigator.clipboard.readText()
    } catch {
      text = null // 权限被拒 / 非安全上下文：回退粘贴框
    }
    if (text !== null && text.trim() !== '') {
      await importTextNow(text, '剪贴板')
      return
    }
    setClipText(text ?? '')
    setClipModalOpen(true)
  }, [importTextNow])

  /* ===================================================================================
   * 渲染
   * =================================================================================== */

  return (
    <div className={styles.page}>
      {/* ============ 左栏：标签导航 + 导入队列 ============ */}
      <aside className={styles.leftCol}>
        <section className={styles.leftSection}>
          <div className={styles.sectionHead}>
            <Tag size={14} aria-hidden />
            <h2>标签</h2>
            <button
              type="button"
              className={styles.iconBtn}
              title="新建标签（随当前选中素材挂载创建）"
              onClick={() => setTagModalOpen(true)}
            >
              <Plus size={14} aria-hidden />
            </button>
          </div>
          <div className={styles.tagChips}>
            <button
              type="button"
              className={`${styles.tagChip} ${selectedTags.size === 0 ? styles.tagChipOn : ''}`}
              onClick={() => setSelectedTags(new Set())}
            >
              全部素材
            </button>
            {(tags ?? []).map((name) => (
              <button
                key={name}
                type="button"
                className={`${styles.tagChip} ${selectedTags.has(name) ? styles.tagChipOn : ''}`}
                onClick={() => toggleTag(name)}
              >
                {name}
              </button>
            ))}
          </div>
          {tags === null && !tagsError && (
            <div className={styles.hintBox}>
              <Loader2 size={14} className={styles.spin} aria-hidden /> 标签加载中…
            </div>
          )}
          {tagsError !== null && <div className={styles.errorBox}>{tagsError}</div>}
        </section>

        <section className={styles.leftSection}>
          <div className={styles.sectionHead}>
            <FileUp size={14} aria-hidden />
            <h2>导入</h2>
          </div>
          <div className={styles.importForm}>
            <input
              className={styles.pathInput}
              placeholder="文件绝对路径（例如 D:\小说\素材\第一章.txt）"
              value={importPath}
              onChange={(e) => setImportPath(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && !e.nativeEvent.isComposing) void doImportFile()
              }}
            />
            <div className={styles.importBtnRow}>
              <button
                type="button"
                className={styles.primaryBtn}
                onClick={() => void doImportFile()}
              >
                <FileUp size={14} aria-hidden /> 导入文件
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => void doImportClipboard()}
              >
                <ClipboardPaste size={14} aria-hidden /> 剪贴板导入
              </button>
            </div>
          </div>

          {/* 队列列表：六态徽标（Queued/Parsing 本地模拟态，Succeeded/Failed 真实结果，
              Duplicate/Cancelled 仅在 C# 导入队列服务过桥后可达——如实标注不伪装） */}
          <ul className={styles.queueList}>
            {queue.length === 0 && (
              <li className={styles.queueEmpty}>暂无导入任务</li>
            )}
            {queue.map((row) => (
              <li key={row.key} className={styles.queueItem}>
                <div className={styles.queueItemHead}>
                  <span className={styles.queueName} title={row.name}>
                    {row.kind === 'clipboard' ? '📋 ' : '📄 '}
                    {row.name}
                  </span>
                  <span className={`${styles.queueState} ${QUEUE_STATE_CLASS[row.state]}`}>
                    {IMPORT_QUEUE_STATE_LABELS[row.state]}
                  </span>
                </div>
                {row.message !== null && (
                  <div className={styles.queueMsg} title={row.message}>
                    {row.message}
                  </div>
                )}
              </li>
            ))}
          </ul>
          <p className={styles.queueNote}>
            导入完成后会立即出现在素材列表；「重复跳过 / 已取消」状态将在后续版本提供。
          </p>
        </section>
      </aside>

      {/* ============ 中栏：搜索 + 素材列表 ============ */}
      <section className={styles.midCol}>
        <div className={styles.searchRow}>
          <Search size={15} className={styles.searchIcon} aria-hidden />
          <input
            className={styles.searchInput}
            placeholder="检索素材标题与全文（FTS；空 = 默认序列）"
            value={keyword}
            onChange={(e) => setKeyword(e.target.value)}
          />
          {keyword !== '' && (
            <button
              type="button"
              className={styles.iconBtn}
              title="清空关键词"
              onClick={() => setKeyword('')}
            >
              <X size={14} aria-hidden />
            </button>
          )}
        </div>

        <div className={styles.listMeta}>
          {materials === null
            ? '加载中…'
            : `共 ${materials.length} 条${selectedTags.size > 0 ? '（按标签过滤）' : ''}`}
        </div>

        {/* 列表三态：加载 / 错误 / 空（数据齐备则渲染行集） */}
        {listLoading && materials === null && (
          <div className={styles.stateBox}>
            <Loader2 size={16} className={styles.spin} aria-hidden /> 素材加载中…
          </div>
        )}
        {listError !== null && (
          <div className={styles.stateBox}>
            <AlertTriangle size={16} aria-hidden /> {listError}
          </div>
        )}
        {!listLoading && listError === null && materials !== null && materials.length === 0 && (
          <div className={styles.stateBox}>
            <FileText size={16} aria-hidden />
            {keyword === '' && selectedTags.size === 0
              ? '素材库为空：用左栏「导入」收入第一份素材'
              : '没有符合筛选条件的素材：换个关键词或标签试试'}
          </div>
        )}

        <ul className={styles.materialList}>
          {(materials ?? []).map((mat) => (
            <li key={mat.id}>
              <button
                type="button"
                className={`${styles.materialRow} ${mat.id === selectedId ? styles.materialRowOn : ''}`}
                onClick={() => setSelectedId(mat.id)}
              >
                <div className={styles.rowTitle}>
                  {mat.favorite && <Star size={12} className={styles.rowStar} aria-hidden />}
                  <span className={styles.rowTitleText}>{mat.title}</span>
                </div>
                <div className={styles.rowMeta}>
                  <span className={styles.rowSource}>
                    {SOURCE_TYPE_LABELS[mat.sourceType as MaterialSourceType] ?? mat.sourceType}
                  </span>
                  <span>{mat.contentText.length} 字</span>
                </div>
              </button>
            </li>
          ))}
        </ul>
      </section>

      {/* ============ 右栏：素材详情 + 摘录 ============ */}
      <section className={styles.rightCol}>
        {selected === null ? (
          <div className={styles.detailEmpty}>
            <FileText size={28} aria-hidden />
            <p>从中间列表选择素材查看详情</p>
          </div>
        ) : (
          <>
            {/* 详情头：标题 + 收藏 + 删除 */}
            <div className={styles.detailHead}>
              <h2 className={styles.detailTitle}>{selected.title}</h2>
              <div className={styles.detailActions}>
                <button
                  type="button"
                  className={styles.iconBtn}
                  disabled={favBusy}
                  title={selected.favorite ? '取消收藏' : '收藏'}
                  onClick={() => void toggleFavorite(selected)}
                >
                  <Star
                    size={16}
                    className={selected.favorite ? styles.starOn : undefined}
                    aria-hidden
                  />
                </button>
                <button
                  type="button"
                  className={styles.iconBtn}
                  title="删除素材"
                  onClick={() => setDelMaterialOpen(true)}
                >
                  <Trash2 size={16} aria-hidden />
                </button>
              </div>
            </div>
            {/* 来源元信息（origin_ref 溯源规则：文件绝对路径或 clipboard://<时刻>） */}
            <div className={styles.originRow}>
              <span className={styles.originChip}>
                {SOURCE_TYPE_LABELS[selected.sourceType as MaterialSourceType] ??
                  selected.sourceType}
              </span>
              <span className={styles.originRef} title={selected.originRef}>
                {selected.originRef}
              </span>
            </div>

            {/* 正文只读预览（content_text 全文；插入正文载荷 BuildInsertPayload 属编辑器联动，后补） */}
            <pre className={styles.contentPreview}>{selected.contentText}</pre>

            {/* 摘录区：创建 + 列表 */}
            <div className={styles.excerptSection}>
              <div className={styles.sectionHead}>
                <Quote size={14} aria-hidden />
                <h2>摘录</h2>
                {excerpts !== null && <span className={styles.hitCount}>（{excerpts.length}）</span>}
              </div>

              <div className={styles.excerptForm}>
                <label className={styles.excerptLabel}>
                  起
                  <input
                    className={styles.offsetInput}
                    inputMode="numeric"
                    placeholder="0"
                    value={exStart}
                    onChange={(e) => setExStart(e.target.value.replace(/\D/g, ''))}
                  />
                </label>
                <label className={styles.excerptLabel}>
                  止
                  <input
                    className={styles.offsetInput}
                    inputMode="numeric"
                    placeholder="0"
                    value={exEnd}
                    onChange={(e) => setExEnd(e.target.value.replace(/\D/g, ''))}
                  />
                </label>
                <button
                  type="button"
                  className={styles.primaryBtn}
                  disabled={exCreating}
                  onClick={() => void doCreateExcerpt()}
                >
                  {exCreating && <Loader2 size={13} className={styles.spin} aria-hidden />}
                  创建摘录
                </button>
              </div>
              <p className={styles.excerptNote}>
                鼠标划选待编辑器接入后启用——当前以起止字符偏移输入替代
                （0 基 UTF-16，共 {selected.contentText.length} 字符；越界由服务端自动钳制）。
              </p>

              {excerptsLoading && excerpts === null && (
                <div className={styles.hintBox}>
                  <Loader2 size={14} className={styles.spin} aria-hidden /> 摘录加载中…
                </div>
              )}
              {excerptsError !== null && <div className={styles.errorBox}>{excerptsError}</div>}
              {excerpts !== null && excerpts.length === 0 && (
                <div className={styles.hintBox}>该素材暂无摘录：输入偏移后点击「创建摘录」</div>
              )}

              <ul className={styles.excerptList}>
                {(excerpts ?? []).map((ex) => (
                  <li key={ex.id} className={styles.excerptItem}>
                    <div className={styles.excerptHead}>
                      <span className={styles.excerptTitle} title={ex.title}>
                        {ex.title}
                      </span>
                      <span className={styles.excerptPos}>{ex.positionRef}</span>
                      <button
                        type="button"
                        className={styles.iconBtn}
                        title={ex.favorite ? '取消收藏' : '收藏摘录'}
                        onClick={() => void toggleExcerptFavorite(ex)}
                      >
                        <Star
                          size={13}
                          className={ex.favorite ? styles.starOn : undefined}
                          aria-hidden
                        />
                      </button>
                      <button
                        type="button"
                        className={styles.iconBtn}
                        title="删除摘录"
                        onClick={() => setDelExcerptId(ex.id)}
                      >
                        <Trash2 size={13} aria-hidden />
                      </button>
                    </div>
                    <p className={styles.excerptText}>{ex.contentText}</p>
                    <div className={styles.excerptTags}>
                      {ex.tags.length === 0 ? (
                        <button
                          type="button"
                          className={styles.tagAddBtn}
                          onClick={() => {
                            setTagEditId(ex.id)
                            setTagEditValue('')
                          }}
                        >
                          <Plus size={11} aria-hidden /> 打标
                        </button>
                      ) : (
                        <>
                          {ex.tags.map((t) => (
                            <span key={t} className={styles.tagMini}>
                              {t}
                            </span>
                          ))}
                          <button
                            type="button"
                            className={styles.tagAddBtn}
                            onClick={() => {
                              setTagEditId(ex.id)
                              setTagEditValue(ex.tags.join('、'))
                            }}
                          >
                            编辑
                          </button>
                        </>
                      )}
                      {tagEditId === ex.id && (
                        <span className={styles.tagEditBox}>
                          <input
                            className={styles.tagEditInput}
                            autoFocus
                            placeholder="多个标签用顿号/逗号分隔"
                            value={tagEditValue}
                            onChange={(e) => setTagEditValue(e.target.value)}
                            onKeyDown={(e) => {
                              if (e.key === 'Enter' && !e.nativeEvent.isComposing) void saveExcerptTags(ex)
                              if (e.key === 'Escape') setTagEditId(null)
                            }}
                          />
                          <button
                            type="button"
                            className={styles.tagAddBtn}
                            onClick={() => void saveExcerptTags(ex)}
                          >
                            保存
                          </button>
                          <button
                            type="button"
                            className={styles.tagAddBtn}
                            onClick={() => setTagEditId(null)}
                          >
                            取消
                          </button>
                        </span>
                      )}
                    </div>
                  </li>
                ))}
              </ul>
            </div>
          </>
        )}
      </section>

      {/* ============ Toast 轻提示 ============ */}
      <div className={styles.toastWrap}>
        {toasts.map((t) => (
          <div key={t.id} className={`${styles.toast} ${styles['toast_' + t.kind]}`}>
            {t.text}
          </div>
        ))}
      </div>

      {/* ============ 弹层：新建标签 ============ */}
      {tagModalOpen && (
        <div
          className={styles.mask}
          onClick={() => setTagModalOpen(false)}
          role="presentation"
        >
          <div
            className={styles.modal}
            role="dialog"
            aria-modal="true"
            aria-label="新建标签"
            onClick={(e) => e.stopPropagation()}
          >
            <div className={styles.modalHead}>
              <h3>新建标签</h3>
              <button
                type="button"
                className={styles.iconBtn}
                onClick={() => setTagModalOpen(false)}
              >
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.modalNote}>
              标签随素材挂载创建（Material.LinkTag，批次 4 已登记 C# 白名单）：请先在中列选中一个素材，
              新标签将挂到该素材上。
            </p>
            <input
              className={styles.modalInput}
              autoFocus
              placeholder="标签名"
              value={newTagText}
              onChange={(e) => setNewTagText(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && !e.nativeEvent.isComposing) void doCreateTag()
              }}
            />
            <div className={styles.modalBtns}>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={tagCreating}
                onClick={() => void doCreateTag()}
              >
                {tagCreating && <Loader2 size={13} className={styles.spin} aria-hidden />}
                创建并挂载
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setTagModalOpen(false)}
              >
                取消
              </button>
            </div>
          </div>
        </div>
      )}

      {/* ============ 弹层：剪贴板粘贴回退 ============ */}
      {clipModalOpen && (
        <div
          className={styles.mask}
          onClick={() => setClipModalOpen(false)}
          role="presentation"
        >
          <div
            className={styles.modal}
            role="dialog"
            aria-modal="true"
            aria-label="剪贴板导入"
            onClick={(e) => e.stopPropagation()}
          >
            <div className={styles.modalHead}>
              <h3>剪贴板导入</h3>
              <button
                type="button"
                className={styles.iconBtn}
                onClick={() => setClipModalOpen(false)}
              >
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.modalNote}>
              浏览器剪贴板读取被拒或为空，请在下方手动粘贴文本
              （来源将记为 clipboard://导入时刻）。
            </p>
            <textarea
              className={styles.modalTextarea}
              autoFocus
              placeholder="在此粘贴文本…"
              value={clipText}
              onChange={(e) => setClipText(e.target.value)}
            />
            <div className={styles.modalBtns}>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={clipText.trim() === ''}
                onClick={() => {
                  const raw = clipText
                  setClipModalOpen(false)
                  void importTextNow(raw, '剪贴板粘贴')
                }}
              >
                导入
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setClipModalOpen(false)}
              >
                取消
              </button>
            </div>
          </div>
        </div>
      )}

      {/* ============ 弹层：删除素材确认 ============ */}
      {delMaterialOpen && selected !== null && (
        <div
          className={styles.mask}
          onClick={() => setDelMaterialOpen(false)}
          role="presentation"
        >
          <div
            className={styles.modal}
            role="dialog"
            aria-modal="true"
            aria-label="删除素材"
            onClick={(e) => e.stopPropagation()}
          >
            <div className={styles.modalHead}>
              <h3>删除素材</h3>
              <button
                type="button"
                className={styles.iconBtn}
                onClick={() => setDelMaterialOpen(false)}
              >
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.modalNote}>
              确定删除《{selected.title}》吗？关联的摘录与标签关联将一并清除，此操作不可撤销。
            </p>
            <div className={styles.modalBtns}>
              <button
                type="button"
                className={styles.dangerBtn}
                disabled={materialDeleting}
                onClick={() => void doDeleteMaterial()}
              >
                {materialDeleting && <Loader2 size={13} className={styles.spin} aria-hidden />}
                删除
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setDelMaterialOpen(false)}
              >
                取消
              </button>
            </div>
          </div>
        </div>
      )}

      {/* ============ 弹层：删除摘录确认 ============ */}
      {delExcerptId !== null && (
        <div
          className={styles.mask}
          onClick={() => setDelExcerptId(null)}
          role="presentation"
        >
          <div
            className={styles.modal}
            role="dialog"
            aria-modal="true"
            aria-label="删除摘录"
            onClick={(e) => e.stopPropagation()}
          >
            <div className={styles.modalHead}>
              <h3>删除摘录</h3>
              <button
                type="button"
                className={styles.iconBtn}
                onClick={() => setDelExcerptId(null)}
              >
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.modalNote}>确定删除该摘录吗？素材原文不受影响。</p>
            <div className={styles.modalBtns}>
              <button
                type="button"
                className={styles.dangerBtn}
                onClick={() => void doDeleteExcerpt()}
              >
                删除
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setDelExcerptId(null)}
              >
                取消
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
