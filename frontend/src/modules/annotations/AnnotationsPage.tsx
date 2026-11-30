/**
 * 批注管理页 —— 批次 3B 真数据接入（一级导航「批注」）
 *
 * 数据来源（全部经 Bridge 白名单方法，Mock/宿主异常时渲染空态/错误态，禁止假数据）：
 * - ChapterTree.GetTree：章节树下拉（卷 optgroup + 章；含"全部章节"聚合选项）；
 * - ChapterDocument.GetAnnotations：按章拉取批注（按 start_offset 升序，全列 AD-048/056）；
 * - ChapterDocument.SaveAnnotations：全量同步某章批注（按 Id upsert、缺席行删除）——
 *   解决/重开=改 status 后整章回存（锚点修复协议，绝不能只传单条）。
 *
 * 跳转协议（与全局搜索页一致）：App.Navigate（宿主路由，UnknownMethod 静默容错）+
 * 写入 zustand 跳转意图（chapterId + startOffset + 锚长）+ 本地路由跳写作台。
 */
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { CheckCircle2, ClipboardList, CornerDownRight, RotateCcw } from 'lucide-react'
import { bridge } from '@/bridge'
import type { AnnotationDto, ChapterNodeDto } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import styles from './AnnotationsPage.module.css'

/** 批注类型中文标签（对齐 C# AnnotationKind 注释） */
const KIND_LABELS: Record<AnnotationDto['kind'], string> = {
  Comment: '备注',
  Highlight: '划线',
  Question: '疑问',
  MaterialRef: '素材引用',
}

/** 批注类型色点类名 */
function dotClass(kind: AnnotationDto['kind']): string {
  switch (kind) {
    case 'Comment':
      return styles.dotComment
    case 'Question':
      return styles.dotQuestion
    case 'Highlight':
      return styles.dotHighlight
    case 'MaterialRef':
      return styles.dotMaterialRef
  }
}

/** 章节下拉选项（含卷名前缀） */
interface ChapterItem {
  id: number
  label: string
}

/** ISO UTC → 本地 "yyyy-MM-dd HH:mm" 展示 */
function formatLocal(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  const pad = (n: number) => `${n}`.padStart(2, '0')
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`
}

/** 批注锚长（EndOffset 含端 → 长度 = end − start + 1；退化保护至少 1） */
function anchorLength(a: AnnotationDto): number {
  return Math.max(1, a.endOffset - a.startOffset + 1)
}

export function AnnotationsPage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const setSearchJump = useAppStore((s) => s.setSearchJump)

  const [chapters, setChapters] = useState<ChapterItem[]>([])
  const [selectedChapter, setSelectedChapter] = useState<number>(0) // 0 = 全部章节
  const [statusFilter, setStatusFilter] = useState<'all' | 'Open' | 'Resolved'>('all')

  /** 各章批注缓存（key = chapterId；解决/重开整章回存后回填） */
  const [byChapter, setByChapter] = useState<Map<number, AnnotationDto[]>>(new Map())
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  /** 正在整章回存的章节集合（按钮禁用防重复提交） */
  const [savingChapters, setSavingChapters] = useState<Set<number>>(new Set())

  /** 章节树加载（挂载时一次；默认选中第一章） */
  useEffect(() => {
    let cancelled = false
    async function load() {
      setLoading(true)
      try {
        const tree = await bridge.call('ChapterTree.GetTree')
        if (cancelled) return
        const volumeTitles = new Map<number, string>()
        for (const node of tree ?? []) {
          if (node.kind === 'Volume') volumeTitles.set(node.id, node.title)
        }
        const items: ChapterItem[] = (tree ?? [])
          .filter((node: ChapterNodeDto) => node.kind === 'Chapter')
          .map((node: ChapterNodeDto) => {
            const vol =
              node.parentVolumeId !== null ? volumeTitles.get(node.parentVolumeId) : undefined
            return {
              id: node.id,
              label: vol !== undefined ? `${vol} / ${node.title}` : node.title,
            }
          })
        setChapters(items)
        setSelectedChapter(items.length > 0 ? items[0]!.id : 0)
        setLoadError(null)
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : '章节树读取失败')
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

  /** 拉取一章批注（缓存命中则跳过；force=true 强制重拉） */
  const loadChapterAnnotations = useCallback(
    async (chapterId: number, force = false): Promise<AnnotationDto[]> => {
      if (!force) {
        const cached = byChapter.get(chapterId)
        if (cached !== undefined) return cached
      }
      const list = (await bridge.call('ChapterDocument.GetAnnotations', { chapterId })) ?? []
      setByChapter((prev) => {
        const next = new Map(prev)
        next.set(chapterId, list)
        return next
      })
      return list
    },
    [byChapter],
  )

  /** 选中章节（或全部章节）变化 → 拉取批注 */
  useEffect(() => {
    if (chapters.length === 0) return
    let cancelled = false
    async function load() {
      setLoading(true)
      try {
        if (selectedChapter !== 0) {
          await loadChapterAnnotations(selectedChapter, true)
        } else {
          // 全部章节：并行拉取（本地 SQLite 单章读取，章节数量级安全）
          await Promise.all(chapters.map((ch) => loadChapterAnnotations(ch.id, true)))
        }
        if (!cancelled) setLoadError(null)
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : '批注读取失败')
        }
      } finally {
        if (!cancelled) setLoading(false)
      }
    }
    void load()
    return () => {
      cancelled = true
    }
    // loadChapterAnnotations 依赖 byChapter 会造成循环，这里只按章节选择触发
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selectedChapter, chapters])

  /** 展示列表：章节过滤 + 状态过滤 + 章序/偏移排序 */
  const visibleAnnotations = useMemo(() => {
    const source: Array<{ annotation: AnnotationDto; chapterLabel: string }> = []
    const chapterLabelMap = new Map(chapters.map((c) => [c.id, c.label] as const))
    if (selectedChapter !== 0) {
      for (const a of byChapter.get(selectedChapter) ?? []) {
        source.push({
          annotation: a,
          chapterLabel: chapterLabelMap.get(selectedChapter) ?? `章节 #${selectedChapter}`,
        })
      }
    } else {
      // 全部章节：按章节下拉顺序聚合
      for (const ch of chapters) {
        for (const a of byChapter.get(ch.id) ?? []) {
          source.push({ annotation: a, chapterLabel: ch.label })
        }
      }
    }
    const filtered =
      statusFilter === 'all'
        ? source
        : source.filter((s) => s.annotation.status === statusFilter)
    return filtered
  }, [byChapter, chapters, selectedChapter, statusFilter])

  /** 批注跳转：App.Navigate + 意图入 store + 本地路由（与全局搜索页同协议） */
  const jumpToAnnotation = useCallback(
    async (a: AnnotationDto, chapterLabel: string) => {
      try {
        // 批次 6：定位参数改平铺字段（宿主 C# NavigateParams 解析 chapterId/offset/length 并跳章定位）
        await bridge.call('App.Navigate', {
          page: '/writing-desk',
          chapterId: a.chapterId,
          offset: a.startOffset,
          length: anchorLength(a),
        })
      } catch {
        // 宿主路由未登记时静默，本地路由兜底
      }
      setSearchJump({
        chapterId: a.chapterId,
        offset: a.startOffset,
        length: anchorLength(a),
        title: `${chapterLabel} · 批注「${a.selectedText.slice(0, 12)}…」`,
      })
      navigateVT('/writing-desk')
    },
    [navigate, setSearchJump],
  )

  /** 标记解决 / 重新打开：改 status 后整章回存（SaveAnnotations 全量同步协议） */
  const toggleStatus = useCallback(
    async (a: AnnotationDto) => {
      setLoadError(null)
      setSavingChapters((prev) => new Set(prev).add(a.chapterId))
      try {
        const chapterList = byChapter.get(a.chapterId) ?? []
        const updated = chapterList.map((x) =>
          x.id === a.id
            ? { ...x, status: x.status === 'Open' ? ('Resolved' as const) : ('Open' as const) }
            : x,
        )
        const synced =
          (await bridge.call('ChapterDocument.SaveAnnotations', {
            chapterId: a.chapterId,
            annotations: updated,
          })) ?? updated
        setByChapter((prev) => {
          const next = new Map(prev)
          next.set(a.chapterId, synced)
          return next
        })
      } catch (err) {
        setLoadError(err instanceof Error ? err.message : '批注状态更新失败')
      } finally {
        setSavingChapters((prev) => {
          const next = new Set(prev)
          next.delete(a.chapterId)
          return next
        })
      }
    },
    [byChapter],
  )

  const openCount = useMemo(() => {
    let n = 0
    for (const list of byChapter.values()) {
      for (const a of list) if (a.status === 'Open') n += 1
    }
    return n
  }, [byChapter])

  if (loading && chapters.length === 0) {
    return (
      <div className={styles.page}>
        <h1 className={styles.title}>批注</h1>
        <p className={styles.description}>正在从宿主读取章节树…</p>
      </div>
    )
  }

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>批注</h1>
      <p className={styles.description}>
        跨章节批注集中处理：按章查看、按状态筛选，点击直达原文位置，标记解决后不再打扰。
      </p>

      {/* 筛选行：章节树下拉 + 状态胶囊 */}
      <div className={styles.filterRow}>
        <span className={styles.filterLabel}>章节</span>
        <select
          className={styles.select}
          value={selectedChapter}
          onChange={(e) => setSelectedChapter(Number(e.target.value))}
        >
          <option value={0}>全部章节</option>
          {chapters.map((ch) => (
            <option key={ch.id} value={ch.id}>
              {ch.label}
            </option>
          ))}
        </select>

        {(['all', 'Open', 'Resolved'] as const).map((s) => (
          <button
            key={s}
            type="button"
            className={`${styles.statusChip} ${statusFilter === s ? styles.statusChipOn : ''}`}
            onClick={() => setStatusFilter(s)}
          >
            {s === 'all' ? '全部' : s === 'Open' ? '未解决' : '已解决'}
          </button>
        ))}

        <span className={styles.resultHint}>
          {visibleAnnotations.length} 条批注 · 全项目未解决 {openCount} 条
        </span>
      </div>

      {loadError !== null && <p className={styles.errorNote}>读取失败：{loadError}</p>}

      {/* 空态 */}
      {chapters.length === 0 && loadError === null ? (
        <div className={styles.empty}>
          <ClipboardList size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>项目里还没有章节</div>
          <span>先在写作台创建章节并写下批注，这里会集中汇总。</span>
        </div>
      ) : visibleAnnotations.length === 0 && loadError === null && !loading ? (
        <div className={styles.empty}>
          <CheckCircle2 size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>没有符合条件的批注</div>
          <span>在写作台选中正文即可添加批注；已解决的批注切到「已解决」查看。</span>
        </div>
      ) : (
        <div className={styles.annotationList}>
          {visibleAnnotations.map(({ annotation: a, chapterLabel }) => {
            const saving = savingChapters.has(a.chapterId)
            return (
              <div className={styles.annotationCard} key={`${a.chapterId}-${a.id}`}>
                <span className={`${styles.kindDot} ${dotClass(a.kind)}`} aria-hidden />
                <div className={styles.cardMain}>
                  <div className={styles.cardHeader}>
                    <span className={styles.kindTag}>{KIND_LABELS[a.kind]}</span>
                    <span className={styles.chapterTag}>{chapterLabel}</span>
                    <span
                      className={`${styles.statusBadge} ${
                        a.status === 'Open' ? styles.statusOpen : styles.statusResolved
                      }`}
                    >
                      {a.status === 'Open' ? '未解决' : '已解决'}
                    </span>
                    {a.degraded && (
                      <span className={styles.degradedBadge}>锚点失配</span>
                    )}
                  </div>
                  <span className={styles.selectedText}>
                    {a.selectedText !== '' ? a.selectedText : '（选中文本快照为空）'}
                  </span>
                  <span className={styles.noteText}>{a.noteText}</span>
                  <span className={styles.cardMeta}>创建于 {formatLocal(a.createdAtUtc)}</span>
                </div>
                <div className={styles.cardActions}>
                  <button
                    type="button"
                    className={`${styles.actionBtn} ${styles.actionBtnPrimary}`}
                    title="跳转到章节原文位置"
                    onClick={() => void jumpToAnnotation(a, chapterLabel)}
                  >
                    <CornerDownRight size={12} aria-hidden />
                    跳转原文
                  </button>
                  <button
                    type="button"
                    className={styles.actionBtn}
                    disabled={saving}
                    onClick={() => void toggleStatus(a)}
                  >
                    {a.status === 'Open' ? (
                      <>
                        <CheckCircle2 size={12} aria-hidden />
                        标记解决
                      </>
                    ) : (
                      <>
                        <RotateCcw size={12} aria-hidden />
                        重新打开
                      </>
                    )}
                  </button>
                </div>
              </div>
            )
          })}
        </div>
      )}
    </div>
  )
}
