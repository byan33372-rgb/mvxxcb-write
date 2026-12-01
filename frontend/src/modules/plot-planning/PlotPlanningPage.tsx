/**
 * 剧情规划页 —— 批次 3B 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法，Mock/宿主异常时渲染空态/错误态，禁止假数据）：
 * - PlotBoard.GetArcs / GetCards(null)：故事线与全部剧情卡（按 arc → status → sort_order 排序）；
 * - PlotBoard.CreateCard / UpdateCard：新建与标题/梗概/故事线编辑；
 * - PlotBoard.MoveCard：列间流转（等价拖拽的"移到…"下拉；拖拽可后补）；
 *   拖入 Final 未关联章节由宿主拒绝（P-03），UI 预检并给出中文话术；
 * - PlotBoard.LinkChapter / UnlinkChapter：卡↔章挂载；
 * - PlotBoard.LinkEvent / UnlinkEvent：卡↔时间轴事件关联（批次 3B 补登记，宿主未登记时容错提示）；
 * - ChapterTree.GetTree：关联章标题映射；Timeline.GetEvents：关联事件标题映射。
 *
 * 页签：看板 / 伏笔台账 —— React 条件渲染互斥挂载，无叠影。
 * 伏笔台账完整实现见 ./ForeshadowTab.tsx。
 */
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import {
  Archive,
  BarChart3,
  BookOpenCheck,
  ChevronLeft,
  ChevronRight,
  ListChecks,
  Plus,
  X,
} from 'lucide-react'
import { bridge, BRIDGE_EVENTS } from '@/bridge'
import type {
  PlotCardDto,
  PlotCardStatus,
  StoryArcDto,
  StoryArcKind,
  TimelineEventDto,
} from '@/bridge'
import type { ChapterNodeDto } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import { ForeshadowTab } from './ForeshadowTab'
import type { ChapterOption } from '../timeline/EventEditorModal'
import styles from './PlotPlanningPage.module.css'

/** 看板四列定义（对齐 C# PlotCardStatus 注释：构思/已写/已定稿/弃置） */
const COLUMNS: Array<{ status: PlotCardStatus; label: string }> = [
  { status: 'Idea', label: '构思' },
  { status: 'Drafted', label: '已写' },
  { status: 'Final', label: '已定稿' },
  { status: 'Discarded', label: '弃置' },
]

/** 判断错误是否为宿主白名单未登记（补登记方法统一容错口径） */
function isUnknownMethod(err: unknown): boolean {
  return (
    err instanceof Error &&
    (err as Error & { code?: string }).code === 'UnknownMethod'
  )
}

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

export function PlotPlanningPage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const setSearchJump = useAppStore((s) => s.setSearchJump)

  const [tab, setTab] = useState<'board' | 'foreshadow'>('board')

  /* ---- 看板数据 ---- */
  const [arcs, setArcs] = useState<StoryArcDto[]>([])
  const [cards, setCards] = useState<PlotCardDto[]>([])
  const [chapterOptions, setChapterOptions] = useState<ChapterOption[]>([])
  const [events, setEvents] = useState<TimelineEventDto[]>([])
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [boardError, setBoardError] = useState<string | null>(null)
  const [discardedCollapsed, setDiscardedCollapsed] = useState(true)

  /* ---- 弹窗 ---- */
  const [createOpen, setCreateOpen] = useState(false)
  const [editTarget, setEditTarget] = useState<PlotCardDto | null>(null)

  /* ---- 新建故事线弹窗（v0.7.2 补齐：此前 React 版无故事线创建入口，新项目无法创建剧情卡） ---- */
  const [arcDialogOpen, setArcDialogOpen] = useState(false)
  const [arcNameInput, setArcNameInput] = useState('')
  const [arcKindInput, setArcKindInput] = useState<StoryArcKind>('Main')
  const [arcCreating, setArcCreating] = useState(false)
  const [arcError, setArcError] = useState<string | null>(null)

  const chapterTitleMap = useMemo(() => {
    const map = new Map<number, string>()
    for (const opt of chapterOptions) map.set(opt.id, opt.label)
    return map
  }, [chapterOptions])

  const eventTitleMap = useMemo(() => {
    const map = new Map<number, string>()
    for (const ev of events) map.set(ev.id, ev.title)
    return map
  }, [events])

  const arcMap = useMemo(() => {
    const map = new Map<number, StoryArcDto>()
    for (const arc of arcs) map.set(arc.id, arc)
    return map
  }, [arcs])

  /** 看板与映射数据刷新 */
  const reloadBoard = useCallback(async () => {
    try {
      const [arcsRes, cardsRes, tree, eventsRes] = await Promise.all([
        bridge.call('PlotBoard.GetArcs'),
        bridge.call('PlotBoard.GetCards', { arcId: null }),
        bridge.call('ChapterTree.GetTree'),
        bridge.call('Timeline.GetEvents', {}),
      ])
      setArcs(arcsRes ?? [])
      setCards(cardsRes ?? [])
      setChapterOptions(buildChapterOptions(tree ?? []))
      setEvents(eventsRes ?? [])
      setLoadError(null)
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : '剧情板读取失败')
    }
  }, [])

  /** 新建故事线（v0.7.2）：PlotBoard.CreateArc → 刷新看板；成功后即可创建剧情卡 */
  const createArc = useCallback(async () => {
    const name = arcNameInput.trim()
    if (name === '') {
      setArcError('故事线名称不能为空。')
      return
    }
    setArcCreating(true)
    setArcError(null)
    try {
      await bridge.call('PlotBoard.CreateArc', { name, kind: arcKindInput })
      await reloadBoard()
      setArcDialogOpen(false)
      setArcNameInput('')
    } catch (err) {
      setArcError(err instanceof Error ? err.message : '创建失败，请重试。')
    } finally {
      setArcCreating(false)
    }
  }, [arcNameInput, arcKindInput, reloadBoard])

  useEffect(() => {
    let cancelled = false
    async function initialLoad() {
      setLoading(true)
      await reloadBoard()
      if (!cancelled) setLoading(false)
    }
    void initialLoad()
    return () => {
      cancelled = true
    }
  }, [reloadBoard])

  /** 宿主 CardStatusChanged 事件 → 刷新看板（流转广播，AD-066） */
  useEffect(() => {
    const unsubscribe = bridge.subscribe(BRIDGE_EVENTS.plotCardStatus, () => {
      void reloadBoard()
    })
    return unsubscribe
  }, [reloadBoard])

  /** "移到…"列间流转（等价拖拽入口）：Final 预检 P-03；成功后靠 CardStatusChanged 事件刷新 */
  const moveTo = useCallback(
    async (card: PlotCardDto, newStatus: PlotCardStatus) => {
      if (newStatus === card.status) return
      setBoardError(null)
      if (newStatus === 'Final' && card.chapterIds.length === 0) {
        setBoardError(`「${card.title}」未关联任何章节，不能定稿（P-03：先关联至少 1 章）`)
        return
      }
      const targetCount = cards.filter((c) => c.status === newStatus).length
      try {
        await bridge.call('PlotBoard.MoveCard', {
          cardId: card.id,
          newStatus,
          newSortOrder: targetCount,
        })
        await reloadBoard()
      } catch (err) {
        setBoardError(err instanceof Error ? err.message : '流转失败')
      }
    },
    [cards, reloadBoard],
  )

  /** 章节跳转（与时间线页同协议） */
  const jumpToChapter = useCallback(
    async (chapterId: number, title: string) => {
      try {
        // 批次 6：定位参数改平铺字段（宿主 C# NavigateParams 解析 chapterId/offset/length 并跳章定位）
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
        <h1 className={styles.title}>剧情规划</h1>
        <p className={styles.description}>正在从宿主读取故事蓝图…</p>
      </div>
    )
  }

  return (
    <div className={styles.page}>
      <div className={styles.topRow}>
        <div>
          <h1 className={styles.title}>剧情规划</h1>
          <p className={styles.description}>
            故事蓝图掌控全局：以看板组织剧情节点，从构思到定稿推进，伏笔单独建账盯回收。
          </p>
        </div>
        {tab === 'board' && (
          <div style={{ display: 'flex', gap: 'var(--space-sm)', flexShrink: 0, whiteSpace: 'nowrap' }}>
            <button
              type="button"
              className={styles.ghostBtn}
              onClick={() => {
                setArcNameInput('')
                setArcError(null)
                setArcDialogOpen(true)
              }}
            >
              <Plus size={14} aria-hidden />
              新建故事线
            </button>
            <button
              type="button"
              className={styles.primaryBtn}
              onClick={() => setCreateOpen(true)}
            >
              <Plus size={14} aria-hidden />
              新建剧情卡
            </button>
          </div>
        )}
      </div>

      {/* 页签：条件渲染互斥，无叠影 */}
      <div className={styles.tabRow}>
        <button
          type="button"
          className={`${styles.tabBtn} ${tab === 'board' ? styles.tabBtnOn : ''}`}
          onClick={() => setTab('board')}
        >
          <BarChart3 size={14} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
          剧情看板
        </button>
        <button
          type="button"
          className={`${styles.tabBtn} ${tab === 'foreshadow' ? styles.tabBtnOn : ''}`}
          onClick={() => setTab('foreshadow')}
        >
          <ListChecks size={14} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
          伏笔台账
        </button>
      </div>

      {loadError !== null && <p className={styles.errorNote}>读取失败：{loadError}</p>}
      {boardError !== null && <p className={styles.errorNote}>{boardError}</p>}

      {/* ===== 看板页签 ===== */}
      {tab === 'board' && (
        <>
          {arcs.length === 0 && cards.length === 0 ? (
            <div className={styles.empty}>
              <BookOpenCheck size={40} className={styles.emptyIcon} aria-hidden />
              <div className={styles.emptyTitle}>还没有剧情卡</div>
              <span>
                新建剧情卡前需要先有故事线（泳道）；当前项目尚无故事线，请点击右上角「新建故事线」创建。
              </span>
            </div>
          ) : (
            <div className={styles.board}>
              {COLUMNS.map((col) => {
                const colCards = cards.filter((c) => c.status === col.status)
                const collapsed = col.status === 'Discarded' && discardedCollapsed
                if (collapsed) {
                  /* 弃置折叠态（v0.6.3 P3-1）：窄条改为"图标 + 计数"横排居中，
                     替代原 writing-mode 竖排文字（拥挤难读）；悬停提示完整列名 */
                  return (
                    <button
                      type="button"
                      key={col.status}
                      className={`${styles.column} ${styles.columnCollapsed}`}
                      onClick={() => setDiscardedCollapsed(false)}
                      title={`展开弃置列（${colCards.length} 张卡片）`}
                      aria-label={`展开弃置列（${colCards.length} 张卡片）`}
                    >
                      <Archive size={16} aria-hidden />
                      <span className={styles.columnCollapsedCount}>{colCards.length}</span>
                      <ChevronRight size={12} aria-hidden />
                    </button>
                  )
                }
                return (
                  <div className={styles.column} key={col.status}>
                    <div className={styles.columnHeader}>
                      <span className={styles.columnName}>{col.label}</span>
                      <span className={styles.columnCount}>({colCards.length})</span>
                      {col.status === 'Discarded' && (
                        <button
                          type="button"
                          className={styles.collapseBtn}
                          aria-label="折叠弃置列"
                          onClick={() => setDiscardedCollapsed(true)}
                        >
                          <ChevronLeft size={14} aria-hidden />
                        </button>
                      )}
                    </div>
                    <div className={styles.cards}>
                      {colCards.length === 0 && (
                        <div className={styles.emptyColumn}>暂无卡片</div>
                      )}
                      {colCards.map((card) => {
                        const arc = arcMap.get(card.arcId)
                        return (
                          <div
                            key={card.id}
                            className={styles.card}
                            role="button"
                            tabIndex={0}
                            onClick={() => setEditTarget(card)}
                            onKeyDown={(e) => {
                              if (e.key === 'Enter') setEditTarget(card)
                            }}
                          >
                            {/* 故事线色条（左缘 4px，取 StoryArc.color；未分组回退墨灰） */}
                            <span
                              className={styles.cardStripe}
                              style={{ background: arc?.color ?? 'var(--color-ink-secondary)' }}
                              aria-hidden
                            />
                            <span className={styles.cardTitle}>{card.title}</span>
                            {card.content !== '' && (
                              <span className={styles.cardContent}>{card.content}</span>
                            )}
                            <div className={styles.cardChips} onClick={(e) => e.stopPropagation()}>
                              {card.chapterIds.map((chapterId) => (
                                <button
                                  type="button"
                                  key={chapterId}
                                  className={styles.chapterChip}
                                  title="跳转到章节"
                                  onClick={() =>
                                    void jumpToChapter(
                                      chapterId,
                                      chapterTitleMap.get(chapterId) ?? '章节',
                                    )
                                  }
                                >
                                  {chapterTitleMap.get(chapterId) ?? `章节 #${chapterId}`}
                                </button>
                              ))}
                              {card.eventIds.map((eventId) => (
                                <span
                                  key={`ev-${eventId}`}
                                  className={styles.linkedChip}
                                  title="关联时间轴事件"
                                >
                                  {eventTitleMap.get(eventId) ?? `事件 #${eventId}`}
                                </span>
                              ))}
                            </div>
                            {/* 列间流转："移到…"下拉（拖拽可后补的点击等价入口） */}
                            <div onClick={(e) => e.stopPropagation()}>
                              <select
                                className={styles.moveSelect}
                                value=""
                                aria-label={`将 ${card.title} 移到其他列`}
                                onChange={(e) => {
                                  const raw = e.target.value
                                  if (raw !== '') void moveTo(card, raw as PlotCardStatus)
                                  e.target.value = ''
                                }}
                              >
                                <option value="">移到…</option>
                                {COLUMNS.filter((c) => c.status !== card.status).map((c) => (
                                  <option key={c.status} value={c.status}>
                                    {c.label}
                                  </option>
                                ))}
                              </select>
                            </div>
                          </div>
                        )
                      })}
                    </div>
                  </div>
                )
              })}
            </div>
          )}
        </>
      )}

      {/* ===== 伏笔台账页签 ===== */}
      {tab === 'foreshadow' && <ForeshadowTab chapters={chapterOptions} />}

      {/* 弹窗（条件渲染互斥） */}
      {createOpen && (
        <CardCreateModal
          arcs={arcs}
          onSaved={reloadBoard}
          onClose={() => setCreateOpen(false)}
        />
      )}
      {editTarget !== null && (
        <CardEditModal
          card={editTarget}
          arcs={arcs}
          chapterOptions={chapterOptions}
          events={events}
          onSaved={reloadBoard}
          onClose={() => setEditTarget(null)}
        />
      )}

      {/* 新建故事线弹窗（v0.7.2 补齐 v0.6.4 迁移缺口：React 版此前无故事线创建入口） */}
      {arcDialogOpen && (
        <div
          className={styles.overlay}
          onMouseDown={(e) => e.target === e.currentTarget && setArcDialogOpen(false)}
        >
          <div className={styles.modal} role="dialog" aria-modal="true">
            <h2 className={styles.modalTitle}>新建故事线</h2>
            <p className={styles.fieldLabel}>
              故事线 = 看板泳道（如：主线 / 感情线）；剧情卡必须归属某条故事线。
            </p>
            <label className={styles.fieldLabel}>
              故事线名<span className={styles.fieldLabelReq}>*</span>
              <input
                className={styles.textInput}
                value={arcNameInput}
                placeholder="如：主线·铜印之谜"
                autoFocus
                onChange={(e) => setArcNameInput(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && !e.nativeEvent.isComposing) void createArc()
                }}
              />
            </label>
            <label className={styles.fieldLabel}>
              种类
              <select
                className={styles.textInput}
                value={arcKindInput}
                onChange={(e) => setArcKindInput(e.target.value as StoryArcKind)}
              >
                <option value="Main">主线剧情</option>
                <option value="Sub">支线剧情</option>
                <option value="Growth">人物成长线</option>
                <option value="Romance">感情线</option>
                <option value="Conflict">势力冲突线</option>
                <option value="Custom">自定义</option>
              </select>
            </label>
            {arcError !== null && <p className={styles.errorNote}>{arcError}</p>}
            <div className={styles.modalFooter}>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setArcDialogOpen(false)}
              >
                取消
              </button>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={arcCreating || arcNameInput.trim() === ''}
                onClick={() => void createArc()}
              >
                {arcCreating ? '创建中…' : '创建'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}

/* =====================================================================================
 * 弹窗：新建剧情卡（默认 Idea 态；宿主按 arcId 校验故事线存在）
 * ===================================================================================== */

function CardCreateModal({
  arcs,
  onSaved,
  onClose,
}: {
  arcs: StoryArcDto[]
  onSaved: () => void
  onClose: () => void
}) {
  const [title, setTitle] = useState('')
  const [content, setContent] = useState('')
  const [arcId, setArcId] = useState<number | null>(arcs[0]?.id ?? null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const handleSave = useCallback(async () => {
    if (title.trim() === '') {
      setError('请填写卡片标题')
      return
    }
    if (arcId === null) {
      setError('请选择所属故事线')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('PlotBoard.CreateCard', {
        arcId,
        title: title.trim(),
        content,
        sortOrder: null,
      })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '保存失败')
    } finally {
      setSaving(false)
    }
  }, [title, content, arcId, onSaved, onClose])

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>新建剧情卡</h2>
        <div className={styles.formGrid}>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>标题</label>
            <input
              className={styles.textInput}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="如：揭开镜匣的真相"
              autoFocus
            />
          </div>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>梗概</label>
            <textarea
              className={styles.textArea}
              value={content}
              onChange={(e) => setContent(e.target.value)}
              placeholder="两三句话概括这一拍要发生什么"
            />
          </div>
          <div className={styles.formField}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>所属故事线</label>
            {arcs.length === 0 ? (
              <span className={styles.mutedNote}>暂无故事线，请点击右上角「新建故事线」创建。</span>
            ) : (
              <select
                className={styles.select}
                value={arcId ?? ''}
                onChange={(e) => setArcId(Number(e.target.value))}
              >
                {arcs.map((arc) => (
                  <option key={arc.id} value={arc.id}>
                    {arc.name}
                  </option>
                ))}
              </select>
            )}
          </div>
        </div>
        {error !== null && <p className={styles.modalError}>{error}</p>}
        <div className={styles.modalFooter}>
          <button type="button" className={styles.ghostBtn} onClick={onClose}>
            取消
          </button>
          <button
            type="button"
            className={styles.primaryBtn}
            disabled={saving || arcs.length === 0}
            onClick={() => void handleSave()}
          >
            {saving ? '保存中…' : '保存'}
          </button>
        </div>
      </div>
    </div>
  )
}

/* =====================================================================================
 * 弹窗：卡片编辑（标题/梗概/故事线 + 关联章节 + 关联事件）
 * ===================================================================================== */

function CardEditModal({
  card,
  arcs,
  chapterOptions,
  events,
  onSaved,
  onClose,
}: {
  card: PlotCardDto
  arcs: StoryArcDto[]
  chapterOptions: ChapterOption[]
  events: TimelineEventDto[]
  onSaved: () => void
  onClose: () => void
}) {
  const [title, setTitle] = useState(card.title)
  const [content, setContent] = useState(card.content)
  const [arcId, setArcId] = useState<number>(card.arcId)
  const [addChapterId, setAddChapterId] = useState<number | null>(null)
  const [addEventId, setAddEventId] = useState<number | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [eventLinkUnavailable, setEventLinkUnavailable] = useState(false)

  /** 保存基本信息（PlotBoard.UpdateCard：status 不经此方法变更） */
  const handleSave = useCallback(async () => {
    if (title.trim() === '') {
      setError('请填写卡片标题')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('PlotBoard.UpdateCard', {
        cardId: card.id,
        edit: { arcId, title: title.trim(), content, sortOrder: null },
      })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '保存失败')
    } finally {
      setSaving(false)
    }
  }, [card, arcId, title, content, onSaved, onClose])

  /** 挂载章节（LinkChapter 幂等） */
  const linkChapter = useCallback(async () => {
    if (addChapterId === null) return
    setError(null)
    try {
      await bridge.call('PlotBoard.LinkChapter', { cardId: card.id, chapterId: addChapterId })
      setAddChapterId(null)
      onSaved()
    } catch (err) {
      setError(err instanceof Error ? err.message : '挂载章节失败')
    }
  }, [card, addChapterId, onSaved])

  /** 解除章节挂载（UnlinkChapter 幂等） */
  const unlinkChapter = useCallback(
    async (chapterId: number) => {
      setError(null)
      try {
        await bridge.call('PlotBoard.UnlinkChapter', { cardId: card.id, chapterId })
        onSaved()
      } catch (err) {
        setError(err instanceof Error ? err.message : '解除挂载失败')
      }
    },
    [card, onSaved],
  )

  /** 关联时间轴事件（LinkEvent 幂等；宿主未登记时降级提示） */
  const linkEvent = useCallback(async () => {
    if (addEventId === null) return
    setError(null)
    try {
      await bridge.call('PlotBoard.LinkEvent', { cardId: card.id, eventId: addEventId })
      setAddEventId(null)
      onSaved()
    } catch (err) {
      if (isUnknownMethod(err)) setEventLinkUnavailable(true)
      else setError(err instanceof Error ? err.message : '关联事件失败')
    }
  }, [card, addEventId, onSaved])

  /** 解除事件关联（UnlinkEvent 幂等） */
  const unlinkEvent = useCallback(
    async (eventId: number) => {
      setError(null)
      try {
        await bridge.call('PlotBoard.UnlinkEvent', { cardId: card.id, eventId })
        onSaved()
      } catch (err) {
        if (isUnknownMethod(err)) setEventLinkUnavailable(true)
        else setError(err instanceof Error ? err.message : '解除关联失败')
      }
    },
    [card, onSaved],
  )

  const linkedChapters = card.chapterIds.map((id) => ({
    id,
    label: chapterOptions.find((c) => c.id === id)?.label ?? `章节 #${id}`,
  }))
  const linkableChapters = chapterOptions.filter((c) => !card.chapterIds.includes(c.id))
  const linkedEvents = card.eventIds.map((id) => ({
    id,
    label: events.find((e) => e.id === id)?.title ?? `事件 #${id}`,
  }))
  const linkableEvents = events.filter((e) => !card.eventIds.includes(e.id))

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>编辑剧情卡</h2>
        <p className={styles.mutedNote}>
          当前状态：{COLUMNS.find((c) => c.status === card.status)?.label}
          （列间流转请用看板卡片上的「移到…」）
        </p>
        <div className={styles.formGrid}>
          <div className={styles.formField}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>标题</label>
            <input
              className={styles.textInput}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              autoFocus
            />
          </div>
          <div className={styles.formField}>
            <label className={styles.fieldLabel}>所属故事线</label>
            <select
              className={styles.select}
              value={arcId}
              onChange={(e) => setArcId(Number(e.target.value))}
            >
              {arcs.map((arc) => (
                <option key={arc.id} value={arc.id}>
                  {arc.name}
                </option>
              ))}
            </select>
          </div>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>梗概</label>
            <textarea
              className={styles.textArea}
              value={content}
              onChange={(e) => setContent(e.target.value)}
            />
          </div>

          {/* 关联章节 */}
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>关联章节</label>
            <div className={styles.linkedChips}>
              {linkedChapters.map((ch) => (
                <span className={styles.linkedChip} key={ch.id}>
                  {ch.label}
                  <button
                    type="button"
                    className={styles.chipRemove}
                    aria-label={`解除 ${ch.label}`}
                    onClick={() => void unlinkChapter(ch.id)}
                  >
                    <X size={12} aria-hidden />
                  </button>
                </span>
              ))}
              {linkedChapters.length === 0 && (
                <span className={styles.mutedNote}>尚未挂载章节（拖入「已定稿」列前必须挂载）。</span>
              )}
            </div>
            {linkableChapters.length > 0 && (
              <div className={styles.addRow}>
                <select
                  className={styles.select}
                  style={{ flex: 1 }}
                  value={addChapterId ?? ''}
                  onChange={(e) =>
                    setAddChapterId(e.target.value === '' ? null : Number(e.target.value))
                  }
                >
                  <option value="">选择要挂载的章节…</option>
                  {linkableChapters.map((ch) => (
                    <option key={ch.id} value={ch.id}>
                      {ch.label}
                    </option>
                  ))}
                </select>
                <button
                  type="button"
                  className={styles.ghostBtn}
                  disabled={addChapterId === null}
                  onClick={() => void linkChapter()}
                >
                  挂载
                </button>
              </div>
            )}
          </div>

          {/* 关联时间轴事件 */}
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>关联时间轴事件</label>
            <div className={styles.linkedChips}>
              {linkedEvents.map((ev) => (
                <span className={styles.linkedChip} key={ev.id}>
                  {ev.label}
                  <button
                    type="button"
                    className={styles.chipRemove}
                    aria-label={`解除 ${ev.label}`}
                    onClick={() => void unlinkEvent(ev.id)}
                  >
                    <X size={12} aria-hidden />
                  </button>
                </span>
              ))}
              {linkedEvents.length === 0 && (
                <span className={styles.mutedNote}>尚未关联时间轴事件。</span>
              )}
            </div>
            {events.length > 0 && (
              <div className={styles.addRow}>
                <select
                  className={styles.select}
                  style={{ flex: 1 }}
                  value={addEventId ?? ''}
                  onChange={(e) =>
                    setAddEventId(e.target.value === '' ? null : Number(e.target.value))
                  }
                >
                  <option value="">选择要关联的事件…</option>
                  {linkableEvents.map((ev) => (
                    <option key={ev.id} value={ev.id}>
                      {ev.title}
                    </option>
                  ))}
                </select>
                <button
                  type="button"
                  className={styles.ghostBtn}
                  disabled={addEventId === null}
                  onClick={() => void linkEvent()}
                >
                  关联
                </button>
              </div>
            )}
            {eventLinkUnavailable && (
              <span className={styles.mutedNote}>
                卡片↔事件关联方法暂未在宿主桥接白名单登记（PlotBoard.LinkEvent），操作已降级为提示。
              </span>
            )}
          </div>
        </div>
        {error !== null && <p className={styles.modalError}>{error}</p>}
        <div className={styles.modalFooter}>
          <button type="button" className={styles.ghostBtn} onClick={onClose}>
            取消
          </button>
          <button
            type="button"
            className={styles.primaryBtn}
            disabled={saving}
            onClick={() => void handleSave()}
          >
            {saving ? '保存中…' : '保存'}
          </button>
        </div>
      </div>
    </div>
  )
}
