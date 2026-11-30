/**
 * 时间线事件新建/编辑弹窗 —— 批次 3B 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法）：
 * - Timeline.CreateEvent / Timeline.UpdateEvent：创建与整条编辑（编辑载荷 TimelineEventEditDto）；
 * - Timeline.DeleteEvent：删除（批次 3B 补登记，C# Core 契约已有；宿主未登记时得
 *   UnknownMethod 结构化错误，UI 以中文话术容错提示，不误报成功）；
 * - Entry.Search：关联词条选择器的候选来源（空白关键词返回空集，故必须先输入关键词）；
 * - Timeline.GetLinkedEntries / Timeline.LinkEntry / Timeline.UnlinkEntry：
 *   事件↔词条关联读写（批次 3B 补登记，同上容错）。
 *
 * 时间原文契约（AD-013/026）：原样落库、原样显示、永不改写；解析失败自动入待定区（key=0），
 * 相对时间表达须配合锚点事件，否则同样进入待定区——预览提示写在表单内。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import { Plus, Search, X } from 'lucide-react'
import { bridge } from '@/bridge'
import type {
  EntryDto,
  EntryBriefDto,
  StoryArcDto,
  StoryEraDto,
  TimelineEventDto,
  TimelineRole,
} from '@/bridge'
import styles from './TimelinePage.module.css'

/** 判断错误是否为宿主白名单未登记（UnknownMethod）——补登记方法的统一容错口径 */
function isUnknownMethod(err: unknown): boolean {
  return (
    err instanceof Error &&
    (err as Error & { code?: string }).code === 'UnknownMethod'
  )
}

/** 关联角色六值（对齐 C# TimelineRole；显示名 UI 层承担） */
const ROLE_OPTIONS: Array<{ value: TimelineRole; label: string }> = [
  { value: 'Participant', label: '参与人物' },
  { value: 'Location', label: '发生地点' },
  { value: 'Item', label: '关联物品' },
  { value: 'Cause', label: '起因' },
  { value: 'Result', label: '结果' },
  { value: 'Other', label: '其他' },
]

/** 章节下拉选项（含卷名前缀，挂载章/锚点等选择器共用） */
export interface ChapterOption {
  id: number
  /** 展示文本（"卷名 / 章名" 或 "章名"） */
  label: string
}

interface EventEditorModalProps {
  /** create = 新建；edit = 编辑既有事件 */
  mode: 'create' | 'edit'
  /** 编辑模式的目标事件 */
  event: TimelineEventDto | null
  eras: StoryEraDto[]
  arcs: StoryArcDto[]
  /** 章节选项（挂载章下拉） */
  chapters: ChapterOption[]
  /** 全量事件（锚点事件下拉；编辑时排除自身防自锚） */
  allEvents: TimelineEventDto[]
  /** 保存成功（含删除成功）后的回调：父级刷新数据 */
  onSaved: () => void
  onClose: () => void
}

export function EventEditorModal(props: EventEditorModalProps) {
  const { mode, event, eras, arcs, chapters, allEvents, onSaved, onClose } = props

  /* ---- 表单字段 ---- */
  const [eraId, setEraId] = useState<number>(event?.eraId ?? (eras[0]?.id ?? 0))
  const [title, setTitle] = useState(event?.title ?? '')
  const [description, setDescription] = useState(event?.description ?? '')
  const [storyTimeRaw, setStoryTimeRaw] = useState(event?.storyTimeRaw ?? '')
  const [anchorEventId, setAnchorEventId] = useState<number | null>(
    null,
  )
  const [arcId, setArcId] = useState<number | null>(event?.arcId ?? null)
  const [narrativeChapterId, setNarrativeChapterId] = useState<number | null>(
    event?.narrativeChapterId ?? null,
  )

  /* ---- 词条关联 ---- */
  const [linkedEntries, setLinkedEntries] = useState<EntryBriefDto[]>([])
  const [entryKeyword, setEntryKeyword] = useState('')
  const [entryCandidates, setEntryCandidates] = useState<EntryDto[]>([])
  const [entrySearching, setEntrySearching] = useState(false)
  /** 待关联队列（新建模式：事件尚未落库，先攒着保存后逐个 LinkEntry） */
  const [pendingLinks, setPendingLinks] = useState<EntryBriefDto[]>([])
  const [entryUnavailable, setEntryUnavailable] = useState(false)
  /** 各词条关联角色（entryId → role） */
  const [entryRoles, setEntryRoles] = useState<Record<number, TimelineRole>>({})

  /* ---- 操作状态 ---- */
  const [saving, setSaving] = useState(false)
  const [actionError, setActionError] = useState<string | null>(null)
  const [confirmingDelete, setConfirmingDelete] = useState(false)

  /** 编辑模式打开时拉取已关联词条（宿主未登记该方法时静默降级为空） */
  useEffect(() => {
    if (mode !== 'edit' || event === null) return
    let cancelled = false
    bridge
      .call('Timeline.GetLinkedEntries', { eventId: event.id })
      .then((list) => {
        if (!cancelled) setLinkedEntries(list ?? [])
      })
      .catch(() => {
        if (!cancelled) setEntryUnavailable(true)
      })
    return () => {
      cancelled = true
    }
  }, [mode, event])

  /** 搜索词条候选（Entry.Search：空白关键词返回空集，不发无效请求） */
  const searchEntries = useCallback(async () => {
    const kw = entryKeyword.trim()
    if (kw === '') return
    setEntrySearching(true)
    try {
      const res = await bridge.call('Entry.Search', { keyword: kw, entryType: null })
      setEntryCandidates(res ?? [])
    } catch (err) {
      setActionError(err instanceof Error ? err.message : '词条搜索失败')
    } finally {
      setEntrySearching(false)
    }
  }, [entryKeyword])

  /** 添加待关联词条（去重；新建入队列，编辑立即落库） */
  const addEntryLink = useCallback(
    async (entry: EntryDto) => {
      const alreadyLinked =
        linkedEntries.some((l) => l.entryId === entry.id) ||
        pendingLinks.some((l) => l.entryId === entry.id)
      if (alreadyLinked) return
      const role = entryRoles[entry.id] ?? 'Participant'
      const brief: EntryBriefDto = { entryId: entry.id, name: entry.name, role }
      if (mode === 'create') {
        setPendingLinks((prev) => [...prev, brief])
        setEntryCandidates([])
        setEntryKeyword('')
        return
      }
      try {
        await bridge.call('Timeline.LinkEntry', {
          eventId: event!.id,
          entryId: entry.id,
          role,
        })
        setLinkedEntries((prev) => [...prev, brief])
        setEntryCandidates([])
        setEntryKeyword('')
        onSaved()
      } catch (err) {
        if (isUnknownMethod(err)) setEntryUnavailable(true)
        else setActionError(err instanceof Error ? err.message : '关联词条失败')
      }
    },
    [mode, event, linkedEntries, pendingLinks, entryRoles, onSaved],
  )

  /** 移除关联词条（编辑模式即时落库；新建模式从队列摘除） */
  const removeEntryLink = useCallback(
    async (brief: EntryBriefDto) => {
      if (mode === 'create') {
        setPendingLinks((prev) => prev.filter((l) => l.entryId !== brief.entryId))
        return
      }
      try {
        await bridge.call('Timeline.UnlinkEntry', {
          eventId: event!.id,
          entryId: brief.entryId,
          role: brief.role,
        })
        setLinkedEntries((prev) => prev.filter((l) => l.entryId !== brief.entryId))
        onSaved()
      } catch (err) {
        if (isUnknownMethod(err)) setEntryUnavailable(true)
        else setActionError(err instanceof Error ? err.message : '解除关联失败')
      }
    },
    [mode, event, onSaved],
  )

  /** 保存（新建 / 编辑）；新建成功后逐个补挂待关联词条 */
  const handleSave = useCallback(async () => {
    if (title.trim() === '') {
      setActionError('请填写事件标题')
      return
    }
    if (eraId === 0) {
      setActionError('请选择所属纪元')
      return
    }
    setSaving(true)
    setActionError(null)
    try {
      const edit = {
        eraId,
        title: title.trim(),
        description,
        storyTimeRaw: storyTimeRaw.trim() === '' ? null : storyTimeRaw.trim(),
        anchorEventId,
        arcId,
        narrativeChapterId,
      }
      let newId = 0
      if (mode === 'create') {
        const created = await bridge.call('Timeline.CreateEvent', edit)
        newId = created?.id ?? 0
      } else {
        await bridge.call('Timeline.UpdateEvent', { eventId: event!.id, edit })
      }
      // 词条关联：新建模式保存后补挂；宿主未登记 LinkEntry 时提示但不算失败
      const links = mode === 'create' ? pendingLinks : []
      let linkFailed = false
      for (const brief of links) {
        try {
          await bridge.call('Timeline.LinkEntry', {
            eventId: newId,
            entryId: brief.entryId,
            role: brief.role,
          })
        } catch (err) {
          if (isUnknownMethod(err)) setEntryUnavailable(true)
          else linkFailed = true
        }
      }
      onSaved()
      if (linkFailed) setActionError('事件已保存，但部分词条关联失败')
      else onClose()
    } catch (err) {
      setActionError(err instanceof Error ? err.message : '保存失败')
    } finally {
      setSaving(false)
    }
  }, [
    mode,
    event,
    eraId,
    title,
    description,
    storyTimeRaw,
    anchorEventId,
    arcId,
    narrativeChapterId,
    pendingLinks,
    onSaved,
    onClose,
  ])

  /** 删除事件（二次确认后调用；宿主未登记 DeleteEvent 时给出话术提示） */
  const handleDelete = useCallback(async () => {
    if (event === null) return
    setSaving(true)
    setActionError(null)
    try {
      await bridge.call('Timeline.DeleteEvent', { eventId: event.id })
      onSaved()
      onClose()
    } catch (err) {
      if (isUnknownMethod(err)) {
        setActionError('宿主尚未登记删除事件的桥接方法（Timeline.DeleteEvent），暂无法删除。')
        setConfirmingDelete(false)
      } else {
        setActionError(err instanceof Error ? err.message : '删除失败')
      }
    } finally {
      setSaving(false)
    }
  }, [event, onSaved, onClose])

  /** 首个输入框自动聚焦 */
  const titleRef = useRef<HTMLInputElement | null>(null)
  useEffect(() => {
    titleRef.current?.focus()
  }, [])

  /* 锚点候选：编辑模式排除自身（不能以自己为锚） */
  const anchorCandidates = allEvents.filter((e) => event === null || e.id !== event.id)
  const linkedAll = [...linkedEntries, ...pendingLinks]

  return (
    <div
      className={styles.overlay}
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose()
      }}
    >
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>
          {mode === 'create' ? '新建事件' : '编辑事件'}
        </h2>

        <div className={styles.formGrid}>
          <div className={styles.formField}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>
              所属纪元
            </label>
            <select
              className={styles.select}
              value={eraId}
              onChange={(e) => setEraId(Number(e.target.value))}
            >
              {eras.length === 0 && <option value={0}>（暂无纪元）</option>}
              {eras.map((era) => (
                <option key={era.id} value={era.id}>
                  {era.name}
                </option>
              ))}
            </select>
          </div>

          <div className={styles.formField}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>
              事件标题
            </label>
            <input
              ref={titleRef}
              className={styles.textInput}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="如：林知夏初入秘境"
            />
          </div>

          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>事件梗概</label>
            <textarea
              className={styles.textArea}
              value={description}
              onChange={(e) => setDescription(e.target.value)}
              placeholder="非正文，一句话概括即可"
            />
          </div>

          <div className={styles.formField}>
            <label className={styles.fieldLabel}>时间原文</label>
            <input
              className={styles.textInput}
              value={storyTimeRaw}
              onChange={(e) => setStoryTimeRaw(e.target.value)}
              placeholder="如：永昌三年春 / 三年后"
            />
            <span className={styles.mutedNote}>
              原文原样保存、永不改写；解析失败或相对时间未选锚点时自动进入待定区。
            </span>
          </div>

          <div className={styles.formField}>
            <label className={styles.fieldLabel}>锚点事件（相对时间基准）</label>
            <select
              className={styles.select}
              value={anchorEventId ?? ''}
              onChange={(e) =>
                setAnchorEventId(e.target.value === '' ? null : Number(e.target.value))
              }
            >
              <option value="">（无锚点）</option>
              {anchorCandidates.map((ev) => (
                <option key={ev.id} value={ev.id}>
                  {ev.title}
                </option>
              ))}
            </select>
          </div>

          <div className={styles.formField}>
            <label className={styles.fieldLabel}>故事线（泳道）</label>
            <select
              className={styles.select}
              value={arcId ?? ''}
              onChange={(e) =>
                setArcId(e.target.value === '' ? null : Number(e.target.value))
              }
            >
              <option value="">（未分组）</option>
              {arcs.map((arc) => (
                <option key={arc.id} value={arc.id}>
                  {arc.name}
                </option>
              ))}
            </select>
          </div>

          <div className={styles.formField}>
            <label className={styles.fieldLabel}>挂载章节（叙事轴）</label>
            <select
              className={styles.select}
              value={narrativeChapterId ?? ''}
              onChange={(e) =>
                setNarrativeChapterId(
                  e.target.value === '' ? null : Number(e.target.value),
                )
              }
            >
              <option value="">（纯规划事件，不挂章）</option>
              {chapters.map((ch) => (
                <option key={ch.id} value={ch.id}>
                  {ch.label}
                </option>
              ))}
            </select>
          </div>

          {/* 关联词条选择器（Entry.Search 搜索 + 关联角色） */}
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>关联词条</label>
            <div className={styles.entryPicker}>
              <div className={styles.entrySearchRow}>
                <input
                  className={styles.textInput}
                  style={{ flex: 1 }}
                  value={entryKeyword}
                  onChange={(e) => setEntryKeyword(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' && !e.nativeEvent.isComposing) void searchEntries()
                  }}
                  placeholder="搜索词条名（人物 / 地点 / 物品…）"
                />
                <button
                  type="button"
                  className={styles.ghostBtn}
                  disabled={entrySearching || entryKeyword.trim() === ''}
                  onClick={() => void searchEntries()}
                >
                  <Search size={14} aria-hidden />
                  搜索
                </button>
              </div>

              {entryCandidates.length > 0 && (
                <div className={styles.entryResults}>
                  {entryCandidates.map((entry) => (
                    <button
                      type="button"
                      key={entry.id}
                      className={styles.entryResultBtn}
                      onClick={() => void addEntryLink(entry)}
                    >
                      <span className={styles.entryResultName}>{entry.name}</span>
                      {entry.summary !== '' && (
                        <span className={styles.entryResultSummary}>
                          {entry.summary}
                        </span>
                      )}
                      <Plus size={12} aria-hidden style={{ marginLeft: 6 }} />
                    </button>
                  ))}
                </div>
              )}
              {entryKeyword.trim() !== '' &&
                !entrySearching &&
                entryCandidates.length === 0 && (
                  <p className={styles.mutedNote}>没有匹配的词条，试试更短的关键词。</p>
                )}

              {linkedAll.length > 0 && (
                <div className={styles.linkedChips}>
                  {linkedAll.map((brief) => (
                    <span className={styles.linkedChip} key={brief.entryId}>
                      {brief.name}
                      <select
                        className={styles.roleSelect}
                        aria-label={`${brief.name} 的关联角色`}
                        value={brief.role}
                        onChange={(e) => {
                          const role = e.target.value as TimelineRole
                          setEntryRoles((prev) => ({ ...prev, [brief.entryId]: role }))
                          // 编辑模式下改角色 = 解除后按新角色重挂（幂等去重由宿主保证）
                          if (mode === 'edit' && event !== null) {
                            void (async () => {
                              try {
                                await bridge.call('Timeline.UnlinkEntry', {
                                  eventId: event.id,
                                  entryId: brief.entryId,
                                  role: brief.role,
                                })
                                await bridge.call('Timeline.LinkEntry', {
                                  eventId: event.id,
                                  entryId: brief.entryId,
                                  role,
                                })
                                setLinkedEntries((prev) =>
                                  prev.map((l) =>
                                    l.entryId === brief.entryId ? { ...l, role } : l,
                                  ),
                                )
                              } catch {
                                setEntryUnavailable(true)
                              }
                            })()
                          }
                        }}
                      >
                        {ROLE_OPTIONS.map((opt) => (
                          <option key={opt.value} value={opt.value}>
                            {opt.label}
                          </option>
                        ))}
                      </select>
                      <button
                        type="button"
                        className={styles.chipRemove}
                        aria-label={`移除 ${brief.name}`}
                        onClick={() => void removeEntryLink(brief)}
                      >
                        <X size={12} aria-hidden />
                      </button>
                    </span>
                  ))}
                </div>
              )}

              {entryUnavailable && (
                <p className={styles.mutedNote}>
                  词条关联方法暂未在宿主桥接白名单登记（Timeline.LinkEntry 等），关联操作已降级为提示。
                </p>
              )}
            </div>
          </div>
        </div>

        {actionError !== null && <p className={styles.modalError}>{actionError}</p>}

        <div className={styles.modalFooter}>
          {/* 编辑模式左侧：删除（二次确认条） */}
          {mode === 'edit' && !confirmingDelete && (
            <button
              type="button"
              className={styles.deleteBtn}
              onClick={() => setConfirmingDelete(true)}
            >
              删除事件
            </button>
          )}
          {mode === 'edit' && confirmingDelete && (
            <div className={styles.confirmStrip}>
              确认删除该事件？关联词条与挂载将一并解除。
              <button
                type="button"
                className={styles.deleteBtn}
                disabled={saving}
                onClick={() => void handleDelete()}
              >
                确认删除
              </button>
              <button
                type="button"
                className={styles.ghostBtn}
                onClick={() => setConfirmingDelete(false)}
              >
                取消
              </button>
            </div>
          )}
          {mode === 'create' && <span />}

          <div className={styles.footerRight}>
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
    </div>
  )
}
