/**
 * 伏笔台账页签 —— 批次 3B 真数据接入（剧情规划页第二个页签）
 *
 * 数据来源（全部经 Bridge 白名单方法）：
 * - Foreshadow.GetList（status 过滤下推）/ Foreshadow.Create / Foreshadow.Update；
 * - Foreshadow.MarkPlanted / MarkPendingPayoff / MarkPaid / MarkDropped：五态状态机流转
 *   （AD-046：Planned→Planted→PendingPayoff→PaidOff 单向，违规跳级由宿主拒绝并回话术）；
 * - Foreshadow.GetUnpaidReminders：未回收盘点（P-05 被动检查，minGapChapters=10）；
 * - 章节下拉数据由父级（剧情规划页）传入，避免重复拉取章节树。
 *
 * 交互：按当前状态渲染合法动作按钮；回收必须选回收章；废弃必须填原因（C# 空串拒绝）。
 */
import { useCallback, useEffect, useState } from 'react'
import { AlertTriangle, Plus } from 'lucide-react'
import { bridge, BRIDGE_EVENTS } from '@/bridge'
import type { ForeshadowDto, ForeshadowStatus } from '@/bridge'
import type { ChapterOption } from '../timeline/EventEditorModal'
import styles from './PlotPlanningPage.module.css'

/** 五态中文标签（对齐 C# ForeshadowStatus 注释） */
const STATUS_LABELS: Record<ForeshadowStatus, string> = {
  Planned: '未埋设',
  Planted: '已埋设',
  PendingPayoff: '待回收',
  PaidOff: '已回收',
  Abandoned: '已废弃',
}

/** 五态筛选清单（全部 + 五态） */
const STATUS_FILTERS: Array<{ value: ForeshadowStatus | null; label: string }> = [
  { value: null, label: '全部' },
  { value: 'Planned', label: '未埋设' },
  { value: 'Planted', label: '已埋设' },
  { value: 'PendingPayoff', label: '待回收' },
  { value: 'PaidOff', label: '已回收' },
  { value: 'Abandoned', label: '已废弃' },
]

/** 状态点样式类 */
function dotClass(status: ForeshadowStatus): string {
  switch (status) {
    case 'Planned':
      return styles.dotPlanned
    case 'Planted':
      return styles.dotPlanted
    case 'PendingPayoff':
      return styles.dotPendingPayoff
    case 'PaidOff':
      return styles.dotPaidOff
    case 'Abandoned':
      return styles.dotAbandoned
  }
}

interface ForeshadowTabProps {
  chapters: ChapterOption[]
}

export function ForeshadowTab({ chapters }: ForeshadowTabProps) {
  const [statusFilter, setStatusFilter] = useState<ForeshadowStatus | null>(null)
  const [list, setList] = useState<ForeshadowDto[]>([])
  const [reminders, setReminders] = useState<ForeshadowDto[]>([])
  const [remindersOpen, setRemindersOpen] = useState(true)
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [rowError, setRowError] = useState<Record<number, string>>({})

  /* ---- 弹窗状态：新建 / 编辑 / 回收章选择 / 废弃原因 ---- */
  const [createOpen, setCreateOpen] = useState(false)
  const [editTarget, setEditTarget] = useState<ForeshadowDto | null>(null)
  const [payTarget, setPayTarget] = useState<ForeshadowDto | null>(null)
  const [dropTarget, setDropTarget] = useState<ForeshadowDto | null>(null)

  /** 拉取列表 + 未回收提醒（写操作后统一刷新） */
  const reload = useCallback(async () => {
    setLoading(true)
    try {
      const [listRes, remindersRes] = await Promise.all([
        bridge.call('Foreshadow.GetList', { status: statusFilter }),
        bridge.call('Foreshadow.GetUnpaidReminders', { minGapChapters: 10 }),
      ])
      setList(listRes ?? [])
      setReminders(remindersRes ?? [])
      setLoadError(null)
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : '伏笔读取失败')
    } finally {
      setLoading(false)
    }
  }, [statusFilter])

  useEffect(() => {
    void reload()
  }, [reload])

  /** 宿主 ForeshadowChanged 事件 → 自动刷新 */
  useEffect(() => {
    const unsubscribe = bridge.subscribe(BRIDGE_EVENTS.foreshadowChanged, () => {
      void reload()
    })
    return unsubscribe
  }, [reload])

  /** 单行动作（无参流转：埋设/待回收/回退/救回） */
  const runTransition = useCallback(
    async (
      id: number,
      action: 'MarkPlanted' | 'MarkPendingPayoff',
    ) => {
      setRowError((prev) => ({ ...prev, [id]: '' }))
      try {
        await bridge.call(`Foreshadow.${action}`, { id, auditNote: null })
        await reload()
      } catch (err) {
        setRowError((prev) => ({
          ...prev,
          [id]: err instanceof Error ? err.message : '操作失败',
        }))
      }
    },
    [reload],
  )

  if (loading && list.length === 0) {
    return <div className={styles.foreshadowWrap}>正在从宿主读取伏笔台账…</div>
  }

  return (
    <div className={styles.foreshadowWrap}>
      {/* 状态筛选 + 新建 */}
      <div className={styles.statusFilterRow}>
        {STATUS_FILTERS.map((f) => (
          <button
            key={f.label}
            type="button"
            className={`${styles.statusChip} ${
              statusFilter === f.value ? styles.statusChipOn : ''
            }`}
            onClick={() => setStatusFilter(f.value)}
          >
            {f.value !== null && (
              <span className={`${styles.statusDot} ${dotClass(f.value)}`} aria-hidden />
            )}
            {f.label}
          </button>
        ))}
        <button
          type="button"
          className={styles.primaryBtn}
          style={{ marginLeft: 'auto' }}
          onClick={() => setCreateOpen(true)}
        >
          <Plus size={14} aria-hidden />
          新建伏笔
        </button>
      </div>

      {loadError !== null && (
        <p className={styles.errorNote}>读取失败：{loadError}</p>
      )}

      {/* 未回收提醒区（P-05：埋设后推进 ≥10 章仍未回收的伏笔） */}
      {reminders.length > 0 && remindersOpen && (
        <div className={styles.reminderBox}>
          <div className={styles.reminderTitle}>
            <AlertTriangle size={14} aria-hidden />
            未回收提醒（{reminders.length} 条伏笔埋设后已推进 ≥10 章仍未回收）
            <button
              type="button"
              className={styles.collapseBtn}
              onClick={() => setRemindersOpen(false)}
              aria-label="收起提醒"
            >
              收起
            </button>
          </div>
          <div className={styles.reminderList}>
            {reminders.map((fs) => (
              <div className={styles.reminderItem} key={fs.id}>
                <span className={`${styles.statusDot} ${dotClass(fs.status)}`} aria-hidden />
                <span>{fs.title}</span>
                <span className={styles.reminderMeta}>
                  {STATUS_LABELS[fs.status]} · 埋设于{' '}
                  {fs.plantChapterTitle ?? `章节 #${fs.plantChapterId ?? '?'}`}
                </span>
              </div>
            ))}
          </div>
        </div>
      )}
      {!remindersOpen && (
        <button
          type="button"
          className={styles.miniBtn}
          style={{ marginTop: 'var(--space-sm)' }}
          onClick={() => setRemindersOpen(true)}
        >
          展开未回收提醒（{reminders.length}）
        </button>
      )}

      {/* 伏笔列表 */}
      {list.length === 0 && loadError === null ? (
        <div className={styles.empty} style={{ marginTop: 'var(--space-lg)' }}>
          <div className={styles.emptyTitle}>还没有登记伏笔</div>
          <span>埋下的扣子要记得收：登记后这里会帮你盯住每一处伏笔的回收时机。</span>
        </div>
      ) : (
        <div className={styles.fsList}>
          {list.map((fs) => {
            const editable =
              fs.status === 'Planned' ||
              fs.status === 'Planted' ||
              fs.status === 'PendingPayoff'
            return (
              <div className={styles.fsRow} key={fs.id}>
                <div className={styles.fsMain}>
                  <div className={styles.fsTitleRow}>
                    <span className={`${styles.statusDot} ${dotClass(fs.status)}`} aria-hidden />
                    <span className={styles.fsTitle}>{fs.title}</span>
                    <span className={styles.fsStatusText}>{STATUS_LABELS[fs.status]}</span>
                  </div>
                  {fs.description !== '' && (
                    <span className={styles.fsDesc}>{fs.description}</span>
                  )}
                  <div className={styles.fsMetaRow}>
                    <span className={styles.fsMetaTag}>
                      埋设章：{fs.plantChapterTitle ?? `#${fs.plantChapterId ?? '未填'}`}
                    </span>
                    <span className={styles.fsMetaTag}>
                      预计回收：{fs.expectedPayoffChapterId !== null
                        ? (chapters.find((c) => c.id === fs.expectedPayoffChapterId)?.label ??
                          `章节 #${fs.expectedPayoffChapterId}`)
                        : '未定'}
                    </span>
                    {fs.payoffChapterId !== null && (
                      <span className={styles.fsMetaTag}>
                        实际回收：{fs.payoffChapterTitle ?? `章节 #${fs.payoffChapterId}`}
                      </span>
                    )}
                  </div>
                  {fs.note !== '' && <span className={styles.fsNote}>备注：{fs.note}</span>}
                  {rowError[fs.id] !== undefined && rowError[fs.id] !== '' && (
                    <span className={styles.rowError}>{rowError[fs.id]}</span>
                  )}
                </div>

                <div className={styles.fsActions}>
                  {editable && (
                    <button
                      type="button"
                      className={styles.miniBtn}
                      onClick={() => setEditTarget(fs)}
                    >
                      编辑
                    </button>
                  )}
                  {/* 按当前态渲染合法动作（状态机 AD-046） */}
                  {fs.status === 'Planned' && (
                    <button
                      type="button"
                      className={`${styles.miniBtn} ${styles.miniBtnPrimary}`}
                      onClick={() => void runTransition(fs.id, 'MarkPlanted')}
                    >
                      标记已埋设
                    </button>
                  )}
                  {fs.status === 'Planted' && (
                    <>
                      <button
                        type="button"
                        className={`${styles.miniBtn} ${styles.miniBtnPrimary}`}
                        onClick={() => void runTransition(fs.id, 'MarkPendingPayoff')}
                      >
                        标记待回收
                      </button>
                      <button
                        type="button"
                        className={styles.miniBtn}
                        onClick={() => setPayTarget(fs)}
                      >
                        标记已回收…
                      </button>
                      <button
                        type="button"
                        className={`${styles.miniBtn} ${styles.miniBtnDanger}`}
                        onClick={() => setDropTarget(fs)}
                      >
                        废弃…
                      </button>
                    </>
                  )}
                  {fs.status === 'PendingPayoff' && (
                    <>
                      <button
                        type="button"
                        className={styles.miniBtn}
                        onClick={() => setPayTarget(fs)}
                      >
                        标记已回收…
                      </button>
                      <button
                        type="button"
                        className={styles.miniBtn}
                        onClick={() => void runTransition(fs.id, 'MarkPlanted')}
                      >
                        回退到已埋设
                      </button>
                      <button
                        type="button"
                        className={`${styles.miniBtn} ${styles.miniBtnDanger}`}
                        onClick={() => setDropTarget(fs)}
                      >
                        废弃…
                      </button>
                    </>
                  )}
                  {fs.status === 'PaidOff' && (
                    <button
                      type="button"
                      className={styles.miniBtn}
                      onClick={() => void runTransition(fs.id, 'MarkPendingPayoff')}
                    >
                      回退到待回收
                    </button>
                  )}
                  {fs.status === 'Abandoned' && (
                    <>
                      <button
                        type="button"
                        className={styles.miniBtn}
                        onClick={() => void runTransition(fs.id, 'MarkPlanted')}
                      >
                        救回为已埋设
                      </button>
                      <button
                        type="button"
                        className={styles.miniBtn}
                        onClick={() => void runTransition(fs.id, 'MarkPendingPayoff')}
                      >
                        救回为待回收
                      </button>
                    </>
                  )}
                </div>
              </div>
            )
          })}
        </div>
      )}

      {/* 弹窗组（条件渲染，互斥不叠影） */}
      {createOpen && (
        <ForeshadowCreateModal
          chapters={chapters}
          onSaved={reload}
          onClose={() => setCreateOpen(false)}
        />
      )}
      {editTarget !== null && (
        <ForeshadowEditModal
          target={editTarget}
          chapters={chapters}
          onSaved={reload}
          onClose={() => setEditTarget(null)}
        />
      )}
      {payTarget !== null && (
        <MarkPaidModal
          target={payTarget}
          chapters={chapters}
          onSaved={reload}
          onClose={() => setPayTarget(null)}
        />
      )}
      {dropTarget !== null && (
        <MarkDroppedModal
          target={dropTarget}
          onSaved={reload}
          onClose={() => setDropTarget(null)}
        />
      )}
    </div>
  )
}

/* =====================================================================================
 * 弹窗：新建伏笔
 * ===================================================================================== */

function ForeshadowCreateModal({
  chapters,
  onSaved,
  onClose,
}: {
  chapters: ChapterOption[]
  onSaved: () => void
  onClose: () => void
}) {
  const [title, setTitle] = useState('')
  const [description, setDescription] = useState('')
  const [plantChapterId, setPlantChapterId] = useState<number | null>(null)
  const [expectedPayoffChapterId, setExpectedPayoffChapterId] = useState<number | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const handleSave = useCallback(async () => {
    if (title.trim() === '') {
      setError('请填写伏笔名称')
      return
    }
    if (plantChapterId === null) {
      setError('请选择埋设章节（宿主要求必填）')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('Foreshadow.Create', {
        title: title.trim(),
        description,
        plantChapterId,
        expectedPayoffChapterId,
        note: null,
      })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '保存失败')
    } finally {
      setSaving(false)
    }
  }, [title, description, plantChapterId, expectedPayoffChapterId, onSaved, onClose])

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>新建伏笔</h2>
        <div className={styles.formGrid}>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>名称</label>
            <input
              className={styles.textInput}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="如：匣中铜镜的裂纹"
              autoFocus
            />
          </div>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>内容设计</label>
            <textarea
              className={styles.textArea}
              value={description}
              onChange={(e) => setDescription(e.target.value)}
              placeholder="埋什么、打算怎么收"
            />
          </div>
          <div className={styles.formField}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>埋设章节</label>
            <select
              className={styles.select}
              value={plantChapterId ?? ''}
              onChange={(e) =>
                setPlantChapterId(e.target.value === '' ? null : Number(e.target.value))
              }
            >
              <option value="">（必选）</option>
              {chapters.map((ch) => (
                <option key={ch.id} value={ch.id}>
                  {ch.label}
                </option>
              ))}
            </select>
          </div>
          <div className={styles.formField}>
            <label className={styles.fieldLabel}>预计回收章节</label>
            <select
              className={styles.select}
              value={expectedPayoffChapterId ?? ''}
              onChange={(e) =>
                setExpectedPayoffChapterId(
                  e.target.value === '' ? null : Number(e.target.value),
                )
              }
            >
              <option value="">（未定）</option>
              {chapters.map((ch) => (
                <option key={ch.id} value={ch.id}>
                  {ch.label}
                </option>
              ))}
            </select>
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

/* =====================================================================================
 * 弹窗：编辑伏笔基础信息（仅 Planned/Planted/PendingPayoff 可改写，终态由宿主拒绝）
 * ===================================================================================== */

function ForeshadowEditModal({
  target,
  chapters,
  onSaved,
  onClose,
}: {
  target: ForeshadowDto
  chapters: ChapterOption[]
  onSaved: () => void
  onClose: () => void
}) {
  const [title, setTitle] = useState(target.title)
  const [description, setDescription] = useState(target.description)
  const [expectedPayoffChapterId, setExpectedPayoffChapterId] = useState<number | null>(
    target.expectedPayoffChapterId,
  )
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const handleSave = useCallback(async () => {
    if (title.trim() === '') {
      setError('请填写伏笔名称')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('Foreshadow.Update', {
        foreshadowId: target.id,
        title: title.trim(),
        description,
        expectedPayoffChapterId,
      })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '保存失败')
    } finally {
      setSaving(false)
    }
  }, [target, title, description, expectedPayoffChapterId, onSaved, onClose])

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>编辑伏笔</h2>
        <p className={styles.mutedNote}>
          仅允许修改名称/内容设计/预计回收章；埋设章与状态审计历史不可改。
        </p>
        <div className={styles.formGrid}>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>名称</label>
            <input
              className={styles.textInput}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              autoFocus
            />
          </div>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={styles.fieldLabel}>内容设计</label>
            <textarea
              className={styles.textArea}
              value={description}
              onChange={(e) => setDescription(e.target.value)}
            />
          </div>
          <div className={styles.formField}>
            <label className={styles.fieldLabel}>预计回收章节</label>
            <select
              className={styles.select}
              value={expectedPayoffChapterId ?? ''}
              onChange={(e) =>
                setExpectedPayoffChapterId(
                  e.target.value === '' ? null : Number(e.target.value),
                )
              }
            >
              <option value="">（未定）</option>
              {chapters.map((ch) => (
                <option key={ch.id} value={ch.id}>
                  {ch.label}
                </option>
              ))}
            </select>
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

/* =====================================================================================
 * 弹窗：标记已回收（payoff_chapter_id 必填，与状态同事务落库）
 * ===================================================================================== */

function MarkPaidModal({
  target,
  chapters,
  onSaved,
  onClose,
}: {
  target: ForeshadowDto
  chapters: ChapterOption[]
  onSaved: () => void
  onClose: () => void
}) {
  const [payoffChapterId, setPayoffChapterId] = useState<number | null>(
    target.expectedPayoffChapterId,
  )
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const handleSave = useCallback(async () => {
    if (payoffChapterId === null) {
      setError('请选择实际回收章节')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('Foreshadow.MarkPaid', { id: target.id, payoffChapterId })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '操作失败')
    } finally {
      setSaving(false)
    }
  }, [target, payoffChapterId, onSaved, onClose])

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>标记已回收：{target.title}</h2>
        <div className={styles.formGrid}>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>实际回收章节</label>
            <select
              className={styles.select}
              value={payoffChapterId ?? ''}
              onChange={(e) =>
                setPayoffChapterId(e.target.value === '' ? null : Number(e.target.value))
              }
              autoFocus
            >
              <option value="">（必选）</option>
              {chapters.map((ch) => (
                <option key={ch.id} value={ch.id}>
                  {ch.label}
                </option>
              ))}
            </select>
            <span className={styles.mutedNote}>默认预选预计回收章；确认后状态流转为「已回收」。</span>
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
            {saving ? '流转中…' : '确认回收'}
          </button>
        </div>
      </div>
    </div>
  )
}

/* =====================================================================================
 * 弹窗：废弃（note 必填说明原因，空串被宿主拒绝）
 * ===================================================================================== */

function MarkDroppedModal({
  target,
  onSaved,
  onClose,
}: {
  target: ForeshadowDto
  onSaved: () => void
  onClose: () => void
}) {
  const [note, setNote] = useState('')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const handleSave = useCallback(async () => {
    if (note.trim() === '') {
      setError('请填写废弃原因（宿主要求必填）')
      return
    }
    setSaving(true)
    setError(null)
    try {
      await bridge.call('Foreshadow.MarkDropped', { id: target.id, note: note.trim() })
      onSaved()
      onClose()
    } catch (err) {
      setError(err instanceof Error ? err.message : '操作失败')
    } finally {
      setSaving(false)
    }
  }, [target, note, onSaved, onClose])

  return (
    <div className={styles.overlay} onMouseDown={(e) => e.target === e.currentTarget && onClose()}>
      <div className={styles.modal} role="dialog" aria-modal="true">
        <h2 className={styles.modalTitle}>废弃伏笔：{target.title}</h2>
        <div className={styles.formGrid}>
          <div className={`${styles.formField} ${styles.formFieldFull}`}>
            <label className={`${styles.fieldLabel} ${styles.fieldLabelReq}`}>废弃原因</label>
            <textarea
              className={styles.textArea}
              value={note}
              onChange={(e) => setNote(e.target.value)}
              placeholder="原因将追加写入备注（不覆盖既有审计）"
              autoFocus
            />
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
            {saving ? '流转中…' : '确认废弃'}
          </button>
        </div>
      </div>
    </div>
  )
}
