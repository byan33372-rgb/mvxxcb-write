/**
 * 时间线页 —— 批次 3B 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法，Mock/宿主异常时渲染对应空态/错误态，禁止假数据）：
 * - Timeline.GetEvents：事件查询（eraIds/arcIds/待定区 min=max=0 过滤下推 SQL，AD-026）；
 * - Timeline.GetEras：纪元筛选下拉与轴视图分组；
 * - PlotBoard.GetArcs：故事线（泳道）筛选下拉与色点；
 * - ChapterTree.GetTree：挂载章/章节 Chip 的标题映射与跳转目标。
 *
 * 视图：
 * - 列表视图：行 = 时间原文（原样显示永不改写，AD-013）+ 精度徽标 + 标题 + 梗概 +
 *   关联章节 Chip（点击跳正文）+ 故事线/纪元标记；行内编辑（弹窗）与删除；
 * - 时间轴视图：按 story_sort_key 升序的垂直节点线（key=0 待定区事件排在末段、虚线样式）。
 *
 * 跳转协议（与全局搜索页一致）：App.Navigate（宿主路由，UnknownMethod 静默容错）+
 * 写入 zustand 跳转意图 + 本地路由跳写作台，写作台装载时按 offset 定位。
 */
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { Clock, List, Network, Pencil, Plus } from 'lucide-react'
import { bridge, BRIDGE_EVENTS } from '@/bridge'
import type {
  StoryArcDto,
  StoryEraDto,
  TimelineEventDto,
  TimelineFilter,
} from '@/bridge'
import type { ChapterNodeDto } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import { EventEditorModal, type ChapterOption } from './EventEditorModal'
import styles from './TimelinePage.module.css'

/** 时间精度徽标（模糊时间绝不渲染成伪精确值，AD-026/060） */
const PRECISION_LABELS: Record<TimelineEventDto['timePrecision'], string> = {
  Exact: '精确',
  Month: '精确·月',
  Fuzzy: '模糊',
  OrderOnly: '仅先后',
}

/** 挂载章/锚点等下拉用的章节选项构建：卷名前缀 + 章名 */
function buildChapterOptions(tree: ChapterNodeDto[]): ChapterOption[] {
  const volumeTitles = new Map<number, string>()
  for (const node of tree) {
    if (node.kind === 'Volume') volumeTitles.set(node.id, node.title)
  }
  return tree
    .filter((node) => node.kind === 'Chapter')
    .map((node) => {
      const vol = node.parentVolumeId !== null ? volumeTitles.get(node.parentVolumeId) : undefined
      return { id: node.id, label: vol !== undefined ? `${vol} / ${node.title}` : node.title }
    })
}

export function TimelinePage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const setSearchJump = useAppStore((s) => s.setSearchJump)

  /* ---- 基础数据 ---- */
  const [eras, setEras] = useState<StoryEraDto[]>([])
  const [arcs, setArcs] = useState<StoryArcDto[]>([])
  const [chapterOptions, setChapterOptions] = useState<ChapterOption[]>([])
  const [allEvents, setAllEvents] = useState<TimelineEventDto[]>([])
  const [viewEvents, setViewEvents] = useState<TimelineEventDto[]>([])
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)

  /* ---- 筛选与视图 ---- */
  const [view, setView] = useState<'list' | 'axis'>('list')
  const [eraFilter, setEraFilter] = useState(0) // 0 = 全部纪元
  const [arcFilter, setArcFilter] = useState(0) // 0 = 全部故事线
  const [pendingOnly, setPendingOnly] = useState(false)
  /** 写操作刷新计数：筛选下推查询在保存/删除后重跑，避免筛选视图滞留旧数据 */
  const [refreshTick, setRefreshTick] = useState(0)

  /* ---- 弹窗 ---- */
  const [editor, setEditor] = useState<{
    mode: 'create' | 'edit'
    event: TimelineEventDto | null
  } | null>(null)

  /* ---- 纪元管理弹窗（v1.0.16：新建 + 重命名 + 删除；v0.7.2 起提供创建入口） ---- */
  const [eraDialogOpen, setEraDialogOpen] = useState(false)
  const [eraNameInput, setEraNameInput] = useState('')
  const [eraCreating, setEraCreating] = useState(false)
  const [eraError, setEraError] = useState<string | null>(null)
  const [eraBusyId, setEraBusyId] = useState<number | null>(null)
  const [eraDeleteConfirmId, setEraDeleteConfirmId] = useState<number | null>(null)
  const [editingEraId, setEditingEraId] = useState<number | null>(null)
  const [editingEraName, setEditingEraName] = useState('')

  /* ---- 事件行内删除（两次点击确认） ---- */
  const [confirmEventId, setConfirmEventId] = useState<number | null>(null)
  const [eventBusyId, setEventBusyId] = useState<number | null>(null)
  const [eventError, setEventError] = useState<string | null>(null)

  /* 章节标题映射（Chip 展示与跳转） */
  const chapterTitleMap = useMemo(() => {
    const map = new Map<number, string>()
    for (const opt of chapterOptions) map.set(opt.id, opt.label)
    return map
  }, [chapterOptions])

  const eraNameMap = useMemo(() => {
    const map = new Map<number, string>()
    for (const era of eras) map.set(era.id, era.name)
    return map
  }, [eras])

  const arcMap = useMemo(() => {
    const map = new Map<number, StoryArcDto>()
    for (const arc of arcs) map.set(arc.id, arc)
    return map
  }, [arcs])

  /* ---- 数据加载 ---- */

  /** 全量事件（锚点下拉与编辑数据源；GetEvents 本身按 story_sort_key → id 升序） */
  const reloadAllEvents = useCallback(async () => {
    const events = await bridge.call('Timeline.GetEvents', {})
    setAllEvents(events ?? [])
  }, [])

  /** 基础数据一次性加载（挂载时） */
  useEffect(() => {
    let cancelled = false
    async function load() {
      setLoading(true)
      try {
        const [erasRes, arcsRes, tree, events] = await Promise.all([
          bridge.call('Timeline.GetEras'),
          bridge.call('PlotBoard.GetArcs'),
          bridge.call('ChapterTree.GetTree'),
          bridge.call('Timeline.GetEvents', {}),
        ])
        if (cancelled) return
        setEras(erasRes ?? [])
        setArcs(arcsRes ?? [])
        setChapterOptions(buildChapterOptions(tree ?? []))
        setAllEvents(events ?? [])
        setLoadError(null)
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : '时间线读取失败')
        }
      } finally {
        if (!cancelled) setLoading(false)
      }
    }
    void load()
    return () => {
      cancelled = true
    }
  }, [])

  /** 筛选条件变化：真实下推 GetEvents（eraIds/arcIds/待定区 min=max=0） */
  useEffect(() => {
    let cancelled = false
    async function loadFiltered() {
      try {
        const filter: Partial<TimelineFilter> = {
          eraIds: eraFilter !== 0 ? [eraFilter] : null,
          arcIds: arcFilter !== 0 ? [arcFilter] : null,
          minSortKey: pendingOnly ? 0 : null,
          maxSortKey: pendingOnly ? 0 : null,
        }
        const events = await bridge.call('Timeline.GetEvents', filter)
        if (!cancelled) setViewEvents(events ?? [])
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : '事件查询失败')
        }
      }
    }
    void loadFiltered()
    return () => {
      cancelled = true
    }
  }, [eraFilter, arcFilter, pendingOnly, refreshTick])

  /** 宿主 TimelineChanged 事件 → 自动刷新（写操作广播，AD-066） */
  useEffect(() => {
    const unsubscribe = bridge.subscribe(BRIDGE_EVENTS.timelineChanged, () => {
      void reloadAllEvents()
    })
    return unsubscribe
  }, [reloadAllEvents])

  /** 筛选后视图数据（viewEvents 跟随筛选刷新；首次加载完成前沿用全量） */
  const effectiveEvents = useMemo(() => {
    if (eraFilter === 0 && arcFilter === 0 && !pendingOnly) return allEvents
    return viewEvents
  }, [allEvents, viewEvents, eraFilter, arcFilter, pendingOnly])

  /** 排序切分：锚定事件（C# 已按 key 升序）在前；待定区（key=0）排末段 */
  const { anchoredEvents, pendingEvents } = useMemo(() => {
    const anchored: TimelineEventDto[] = []
    const pending: TimelineEventDto[] = []
    for (const ev of effectiveEvents) {
      if (ev.storySortKey === 0) pending.push(ev)
      else anchored.push(ev)
    }
    return { anchoredEvents: anchored, pendingEvents: pending }
  }, [effectiveEvents])

  /** 轴视图按纪元分组（保持锚定序；纪元顺序按 GetEras 的 sort_order） */
  const axisGroups = useMemo(() => {
    const groups: Array<{ eraId: number; eraName: string; events: TimelineEventDto[] }> = []
    const byEra = new Map<number, TimelineEventDto[]>()
    for (const ev of anchoredEvents) {
      const list = byEra.get(ev.eraId) ?? []
      list.push(ev)
      byEra.set(ev.eraId, list)
    }
    const seen = new Set<number>()
    for (const era of eras) {
      const list = byEra.get(era.id)
      if (list !== undefined) {
        groups.push({ eraId: era.id, eraName: era.name, events: list })
        seen.add(era.id)
      }
    }
    // 数据里存在但纪元表已缺失的兜底组（防御性，不臆造名称）
    for (const [eraId, list] of byEra) {
      if (!seen.has(eraId)) {
        groups.push({ eraId, eraName: `纪元 #${eraId}`, events: list })
      }
    }
    return groups
  }, [anchoredEvents, eras])

  /** 保存/删除成功后的统一刷新 */
  const handleSaved = useCallback(() => {
    void reloadAllEvents()
    setRefreshTick((t) => t + 1)
    void bridge
      .call('Timeline.GetEras')
      .then((res) => setEras(res ?? []))
      .catch(() => undefined)
    void bridge
      .call('PlotBoard.GetArcs')
      .then((res) => setArcs(res ?? []))
      .catch(() => undefined)
  }, [reloadAllEvents])

  /** 新建纪元（v0.7.2）：Timeline.CreateEra → 刷新纪元下拉；成功后即可登记锚定事件 */
  const createEra = useCallback(async () => {
    const name = eraNameInput.trim()
    if (name === '') {
      setEraError('纪元名称不能为空。')
      return
    }
    setEraCreating(true)
    setEraError(null)
    try {
      await bridge.call('Timeline.CreateEra', { name })
      const res = await bridge.call('Timeline.GetEras')
      setEras(res ?? [])
      setEraDialogOpen(false)
      setEraNameInput('')
    } catch (err) {
      setEraError(err instanceof Error ? err.message : '创建失败，请重试。')
    } finally {
      setEraCreating(false)
    }
  }, [eraNameInput])

  /** v1.0.16：每纪元事件数（删除纪元前的客户端提示；后端仍以 SQL 计数为准） */
  const eraEventCounts = useMemo(() => {
    const map = new Map<number, number>()
    for (const ev of allEvents) map.set(ev.eraId, (map.get(ev.eraId) ?? 0) + 1)
    return map
  }, [allEvents])

  const refreshEras = useCallback(async () => {
    const res = await bridge.call('Timeline.GetEras')
    setEras(res ?? [])
  }, [])

  /** v1.0.16：重命名纪元（Enter 提交 / Esc 取消） */
  const renameEra = useCallback(
    async (eraId: number, name: string) => {
      const next = name.trim()
      if (next === '') {
        setEraError('纪元名称不能为空。')
        return
      }
      setEraBusyId(eraId)
      setEraError(null)
      try {
        await bridge.call('Timeline.RenameEra', { eraId, name: next })
        await refreshEras()
        setEditingEraId(null)
      } catch (err) {
        setEraError(err instanceof Error ? err.message : '重命名失败')
      } finally {
        setEraBusyId(null)
      }
    },
    [refreshEras],
  )

  /** v1.0.16：删除纪元（两次点击确认；有事件的纪元由后端拒绝并给出话术） */
  const deleteEra = useCallback(
    async (eraId: number) => {
      setEraBusyId(eraId)
      setEraError(null)
      try {
        await bridge.call('Timeline.DeleteEra', { eraId })
        await refreshEras()
        setEraDeleteConfirmId(null)
        if (eraFilter === eraId) setEraFilter(0)
      } catch (err) {
        setEraError(err instanceof Error ? err.message : '删除失败')
      } finally {
        setEraBusyId(null)
      }
    },
    [refreshEras, eraFilter],
  )

  /** v1.0.16：行内删除事件（两次点击确认；成功后统一刷新） */
  const deleteEvent = useCallback(
    async (eventId: number) => {
      setEventBusyId(eventId)
      setEventError(null)
      try {
        await bridge.call('Timeline.DeleteEvent', { eventId })
        setConfirmEventId(null)
        handleSaved()
      } catch (err) {
        setEventError(err instanceof Error ? err.message : '删除失败')
      } finally {
        setEventBusyId(null)
      }
    },
    [handleSaved],
  )

  /** 章节跳转（与全局搜索页同协议：App.Navigate + 意图入 store + 本地路由） */
  const jumpToChapter = useCallback(
    async (chapterId: number, title: string) => {
      try {
        // 批次 6：定位参数平铺（宿主跳章定位）
        await bridge.call('App.Navigate', {
          page: '/writing-desk',
          chapterId,
          offset: undefined,
          length: undefined,
        })
      } catch {
        // 宿主路由未登记时静默，本地路由兜底
      }
      setSearchJump({ chapterId, offset: null, length: null, title })
      navigateVT('/writing-desk')
    },
    [navigate, setSearchJump],
  )

  if (loading) {
    return (
      <div className={styles.page}>
        <h1 className={styles.title}>时间线</h1>
        <p className={styles.description}>正在从宿主读取故事事件…</p>
      </div>
    )
  }

  return (
    <div className={styles.page}>
      <div className={styles.topRow}>
        <div>
          <h1 className={styles.title}>时间线</h1>
          <p className={styles.description}>
            故事脉络梳理：事件按虚构历法纪元与排序键串成一条主轴，待定区收纳尚未锚定的时间。
          </p>
        </div>
        <div style={{ display: 'flex', gap: 'var(--space-sm)', alignItems: 'center', flexShrink: 0, whiteSpace: 'nowrap' }}>
          <div className={styles.viewToggle}>
            <button
              type="button"
              className={`${styles.viewBtn} ${view === 'list' ? styles.viewBtnOn : ''}`}
              onClick={() => setView('list')}
            >
              <List size={14} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
              列表
            </button>
            <button
              type="button"
              className={`${styles.viewBtn} ${view === 'axis' ? styles.viewBtnOn : ''}`}
              onClick={() => setView('axis')}
            >
              <Clock size={14} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
              时间轴
            </button>
          </div>
          <button
            type="button"
            className={styles.ghostBtn}
            disabled={eraCreating}
            onClick={() => {
              setEraNameInput('')
              setEraError(null)
              setEraDeleteConfirmId(null)
              setEditingEraId(null)
              setEraDialogOpen(true)
            }}
          >
            <Plus size={14} aria-hidden />
            纪元管理
          </button>
          <button
            type="button"
            className={styles.primaryBtn}
            disabled={eras.length === 0}
            title={eras.length === 0 ? '请先在「纪元管理」创建纪元（事件必须归属某个纪元）' : undefined}
            onClick={() => setEditor({ mode: 'create', event: null })}
          >
            <Plus size={14} aria-hidden />
            新建事件
          </button>
        </div>
      </div>

      {/* 筛选行：纪元 / 故事线 / 仅看待定区 */}
      <div className={styles.filterRow}>
        <span className={styles.filterLabel}>纪元</span>
        <select
          className={styles.select}
          value={eraFilter}
          onChange={(e) => setEraFilter(Number(e.target.value))}
        >
          <option value={0}>全部纪元</option>
          {eras.map((era) => (
            <option key={era.id} value={era.id}>
              {era.name}
            </option>
          ))}
        </select>
        <span className={styles.filterLabel}>故事线</span>
        <select
          className={styles.select}
          value={arcFilter}
          onChange={(e) => setArcFilter(Number(e.target.value))}
        >
          <option value={0}>全部故事线</option>
          {arcs.map((arc) => (
            <option key={arc.id} value={arc.id}>
              {arc.name}
            </option>
          ))}
        </select>
        <label className={styles.checkBox}>
          <input
            type="checkbox"
            checked={pendingOnly}
            onChange={(e) => setPendingOnly(e.target.checked)}
          />
          仅看待定区（未锚定 key=0）
        </label>
        <span className={styles.resultHint}>
          共 {effectiveEvents.length} 个事件
          {pendingEvents.length > 0 && ` · 待定区 ${pendingEvents.length} 个`}
        </span>
      </div>

      {loadError !== null && <p className={styles.errorNote}>读取失败：{loadError}</p>}
      {eventError !== null && <p className={styles.errorNote}>删除失败:{eventError}</p>}

      {/* 空态（v1.0.16 分流：筛选无结果 ≠ 真的没有事件） */}
      {effectiveEvents.length === 0 && loadError === null && (
        <div className={styles.empty}>
          <Network size={40} className={styles.emptyIcon} aria-hidden />
          {allEvents.length > 0 ? (
            <>
              <div className={styles.emptyTitle}>没有符合筛选条件的事件</div>
              <span>当前纪元 / 故事线 / 待定区组合下没有结果（共 {allEvents.length} 个事件）。</span>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => {
                  setEraFilter(0)
                  setArcFilter(0)
                  setPendingOnly(false)
                }}
              >
                清除筛选
              </button>
            </>
          ) : (
            <>
              <div className={styles.emptyTitle}>时间线上还没有事件</div>
              <span>
                {eras.length === 0
                  ? '先在「纪元管理」建立故事纪元，再新建第一个事件；时间原文解析失败也会先落入待定区。'
                  : '点击右上角「新建事件」，登记故事的第一个节点。'}
              </span>
            </>
          )}
        </div>
      )}

      {/* ===== 列表视图 ===== */}
      {view === 'list' && effectiveEvents.length > 0 && (
        <div className={styles.eventList}>
          {[...anchoredEvents, ...pendingEvents].map((ev) => {
              const arc = ev.arcId !== null ? arcMap.get(ev.arcId) : undefined
              const isPending = ev.storySortKey === 0
              return (
                <div
                  key={ev.id}
                  className={`${styles.eventRow} ${isPending ? styles.eventRowPending : ''}`}
                >
                  <div className={styles.timeCell}>
                    <span className={styles.timeRaw}>
                      {ev.storyTimeRaw !== '' ? ev.storyTimeRaw : '（无时间原文）'}
                    </span>
                    <span
                      className={`${styles.precisionBadge} ${
                        ev.timePrecision === 'Month'
                          ? styles.precisionMonth
                          : ev.timePrecision === 'Fuzzy'
                            ? styles.precisionFuzzy
                            : ev.timePrecision === 'OrderOnly'
                              ? styles.precisionOrder
                              : ''
                      }`}
                    >
                      {PRECISION_LABELS[ev.timePrecision]}
                      {isPending && ' · 待定'}
                    </span>
                  </div>

                  <div className={styles.mainCell}>
                    <span className={styles.eventTitle}>{ev.title}</span>
                    {ev.description !== '' && (
                      <span className={styles.eventDesc}>{ev.description}</span>
                    )}
                    <div className={styles.tagRow}>
                      <span className={styles.eraTag}>
                        {eraNameMap.get(ev.eraId) ?? `纪元 #${ev.eraId}`}
                      </span>
                      {arc !== undefined && (
                        <span className={styles.arcTag}>
                          <span
                            className={styles.arcDot}
                            style={{ background: arc.color }}
                          />
                          {arc.name}
                        </span>
                      )}
                      {ev.narrativeChapterId !== null && (
                        <button
                          type="button"
                          className={styles.chapterChip}
                          title="跳转到挂载章节"
                          onClick={() =>
                            void jumpToChapter(
                              ev.narrativeChapterId!,
                              chapterTitleMap.get(ev.narrativeChapterId!) ?? '章节',
                            )
                          }
                        >
                          {chapterTitleMap.get(ev.narrativeChapterId) ??
                            `章节 #${ev.narrativeChapterId}`}
                        </button>
                      )}
                    </div>
                  </div>

                  <div className={styles.actionCell}>
                    <button
                      type="button"
                      className={styles.iconBtn}
                      onClick={() => setEditor({ mode: 'edit', event: ev })}
                    >
                      <Pencil size={12} aria-hidden />
                      编辑
                    </button>
                    <button
                      type="button"
                      className={`${styles.iconBtn} ${styles.iconBtnDanger}`}
                      disabled={eventBusyId === ev.id}
                      onClick={() => {
                        if (confirmEventId === ev.id) {
                          void deleteEvent(ev.id)
                        } else {
                          setConfirmEventId(ev.id)
                        }
                      }}
                    >
                      {eventBusyId === ev.id ? '删除中…' : confirmEventId === ev.id ? '确认删除' : '删除'}
                    </button>
                  </div>
                </div>
              )
            })}
        </div>
      )}

      {/* ===== 时间轴视图（垂直节点线） ===== */}
      {view === 'axis' && (anchoredEvents.length > 0 || pendingEvents.length > 0) && (
        <div className={styles.axisWrap}>
          <div className={styles.axisLine} aria-hidden />
          {axisGroups.map((group) => (
            <div key={group.eraId}>
              <div className={styles.axisEraHeader}>◈ {group.eraName}</div>
              {group.events.map((ev) => {
                const arc = ev.arcId !== null ? arcMap.get(ev.arcId) : undefined
                return (
                  <div className={styles.axisNode} key={ev.id}>
                    <span
                      className={`${styles.axisDot} ${
                        ev.timePrecision === 'Month'
                          ? styles.axisDotMonth
                          : ev.timePrecision === 'Fuzzy'
                            ? styles.axisDotFuzzy
                            : ev.timePrecision === 'OrderOnly'
                              ? styles.axisDotOrder
                              : ''
                      }`}
                      aria-hidden
                    />
                    <div
                      className={`${styles.axisCard} ${styles.axisCardClickable}`}
                      title="点击编辑/删除该事件"
                      onClick={() => setEditor({ mode: 'edit', event: ev })}
                    >
                      <div className={styles.tagRow}>
                        <span className={styles.axisTime}>
                          {ev.storyTimeRaw !== ''
                            ? ev.storyTimeRaw
                            : PRECISION_LABELS[ev.timePrecision]}
                        </span>
                        {arc !== undefined && (
                          <span className={styles.arcTag}>
                            <span
                              className={styles.arcDot}
                              style={{ background: arc.color }}
                            />
                            {arc.name}
                          </span>
                        )}
                        {ev.narrativeChapterId !== null && (
                          <button
                            type="button"
                            className={styles.chapterChip}
                            onClick={() =>
                              void jumpToChapter(
                                ev.narrativeChapterId!,
                                chapterTitleMap.get(ev.narrativeChapterId!) ?? '章节',
                              )
                            }
                          >
                            {chapterTitleMap.get(ev.narrativeChapterId) ??
                              `章节 #${ev.narrativeChapterId}`}
                          </button>
                        )}
                      </div>
                      <div className={styles.axisTitle}>{ev.title}</div>
                    </div>
                  </div>
                )
              })}
            </div>
          ))}

          {/* 待定区段：key=0 哨兵事件 */}
          {pendingEvents.length > 0 && (
            <div className={styles.axisEraHeader}>◈ 待定区（未锚定）</div>
          )}
          {pendingEvents.map((ev) => (
            <div className={`${styles.axisNode} ${styles.axisPending}`} key={ev.id}>
              <span className={`${styles.axisDot} ${styles.axisDotOrder}`} aria-hidden />
              <div className={styles.axisCard}>
                <div className={styles.tagRow}>
                  <span className={styles.axisTime}>
                    {ev.storyTimeRaw !== '' ? ev.storyTimeRaw : '仅先后'}
                  </span>
                </div>
                <div className={styles.axisTitle}>{ev.title}</div>
              </div>
            </div>
          ))}
        </div>
      )}

      {/* 新建/编辑弹窗（条件渲染，避免页签/弹窗叠影） */}
      {editor !== null && (
        <EventEditorModal
          key={editor.mode === 'edit' ? `edit-${editor.event!.id}` : 'create'}
          mode={editor.mode}
          event={editor.event}
          eras={eras}
          arcs={arcs}
          chapters={chapterOptions}
          allEvents={allEvents}
          onSaved={handleSaved}
          onClose={() => setEditor(null)}
        />
      )}

      {/* 纪元管理弹窗（v1.0.16：新建 + 重命名 + 删除；删除有事件纪元由后端拒绝） */}
      {eraDialogOpen && (
        <div className={styles.overlay} onClick={() => setEraDialogOpen(false)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <h2 className={styles.modalTitle}>纪元管理</h2>
            <p className={styles.fieldLabel}>
              纪元 = 故事内的历法分段（如：永昌三年）；事件必须归属某个纪元。点击名称可重命名。
            </p>
            <div className={styles.eraList}>
              {eras.length === 0 && <span className={styles.fieldLabel}>还没有纪元，先在下方创建一个。</span>}
              {eras.map((era) => {
                const count = eraEventCounts.get(era.id) ?? 0
                const busy = eraBusyId === era.id
                return (
                  <div key={era.id} className={styles.eraRow}>
                    {editingEraId === era.id ? (
                      <input
                        className={styles.textInput}
                        style={{ flex: 1 }}
                        value={editingEraName}
                        autoFocus
                        disabled={busy}
                        onChange={(e) => setEditingEraName(e.target.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter' && !e.nativeEvent.isComposing) void renameEra(era.id, editingEraName)
                          if (e.key === 'Escape') setEditingEraId(null)
                        }}
                        onBlur={() => {
                          if (editingEraId === era.id && !busy) void renameEra(era.id, editingEraName)
                        }}
                      />
                    ) : (
                      <button
                        type="button"
                        className={styles.eraNameBtn}
                        title="点击重命名"
                        disabled={busy}
                        onClick={() => {
                          setEditingEraId(era.id)
                          setEditingEraName(era.name)
                          setEraError(null)
                        }}
                      >
                        {era.name}
                      </button>
                    )}
                    <span className={styles.eraCount}>{count} 个事件</span>
                    <button
                      type="button"
                      className={`${styles.ghostBtn} ${styles.eraDangerBtn}`}
                      disabled={busy}
                      title={count > 0 ? '纪元下仍有事件时不可删除' : '删除该纪元'}
                      onClick={() => {
                        if (eraDeleteConfirmId === era.id) {
                          void deleteEra(era.id)
                        } else {
                          setEraDeleteConfirmId(era.id)
                          setEraError(null)
                        }
                      }}
                    >
                      {busy ? '处理中…' : eraDeleteConfirmId === era.id ? '确认删除' : '删除'}
                    </button>
                  </div>
                )
              })}
            </div>
            <p className={styles.fieldLabel}>新建纪元</p>
            <input
              className={styles.textInput}
              value={eraNameInput}
              placeholder="纪元名（如：永昌）"
              onChange={(e) => setEraNameInput(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && !e.nativeEvent.isComposing) void createEra()
              }}
            />
            {eraError !== null && <p className={styles.errorNote}>{eraError}</p>}
            <div style={{ display: 'flex', gap: 'var(--space-sm)', justifyContent: 'flex-end' }}>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setEraDialogOpen(false)}
              >
                关闭
              </button>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={eraCreating || eraNameInput.trim() === ''}
                onClick={() => void createEra()}
              >
                {eraCreating ? '创建中…' : '创建'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
