/**
 * 关系图页 —— 批次 3B 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法；真实关系数据，禁止假节点）：
 * - Entry.Search：左栏词条搜索（空白关键词返回空集，必须先输入），选择中心词条；
 * - Entry.GetRelations：中心词条 1 度闭包（from+to 双向合并，DTO 原样呈现 from→to 方向）；
 * - Entry.GetDetail：节点点击浮卡的类型/摘要（容错：取不到时仅展示图内名称）。
 *
 * 图实现：自绘 SVG + 简化力导向（斥力 + 弹簧 + 重心引力 + 阻尼），requestAnimationFrame
 * 分帧跑 300 轮（每帧 10 轮）；中心节点钉在原点。缩放（滚轮，围绕光标）/平移（背景拖拽）/
 * 节点拖拽 / 节点点击浮出词条卡（跳设定库详情）。
 * 跳转协议（与全局搜索页一致）：App.Navigate（UnknownMethod 静默容错）+ 本地路由。
 */
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { ExternalLink, RefreshCw, Search, X } from 'lucide-react'
import { bridge } from '@/bridge'
import type { EntryDetailDto, EntryDto, EntryRelationDto } from '@/bridge'
import styles from './RelationGraphPage.module.css'

/** 关系类型中文标签（对齐 C# EntryRelationType 注释；Custom 用 relText，未知词表原样展示） */
const REL_TYPE_LABELS: Record<string, string> = {
  ParentChild: '亲子',
  MasterStudent: '师徒',
  Hostile: '敌对',
  BelongsTo: '隶属',
  LocatedAt: '位于',
  Owns: '持有',
  Friend: '朋友',
  Lover: '恋人',
  Related: '关联',
}

/** 图节点（含力导向运行态坐标） */
interface GraphNode {
  id: number
  name: string
  isCenter: boolean
  x: number
  y: number
  vx: number
  vy: number
}

/** 图边（1 度闭包内，全部至少一端连中心） */
interface GraphEdge {
  fromId: number
  toId: number
  label: string
  bidirectional: boolean
}

/* ===== 力导向参数（简化实现：够看即可，不追物理精确） ===== */
const REPULSION = 4200 // 斥力系数（k / d²）
const SPRING_REST = 160 // 弹簧自然长
const SPRING_K = 0.028 // 弹簧刚度
const GRAVITY = 0.02 // 向心引力系数
const DAMPING = 0.85 // 速度衰减
const MAX_V = 14 // 单轮最大位移
const TOTAL_ITERS = 300 // 总迭代轮数（任务要求 300 轮）
const ITERS_PER_FRAME = 10 // 每帧轮数（约 30 帧跑完）

/** 单轮力导向迭代：斥力 + 弹簧 + 重力 + 阻尼积分；中心节点钉原点 */
function simulateStep(nodes: GraphNode[], edges: GraphEdge[]): void {
  const n = nodes.length
  // 斥力（两两库仑）
  for (let i = 0; i < n; i++) {
    for (let j = i + 1; j < n; j++) {
      const a = nodes[i]!
      const b = nodes[j]!
      let dx = a.x - b.x
      let dy = a.y - b.y
      let d2 = dx * dx + dy * dy
      if (d2 < 1) {
        // 完全重叠时随机扰动开链
        dx = Math.random() - 0.5
        dy = Math.random() - 0.5
        d2 = 1
      }
      const d = Math.sqrt(d2)
      const f = REPULSION / d2
      a.vx += (dx / d) * f
      a.vy += (dy / d) * f
      b.vx -= (dx / d) * f
      b.vy -= (dy / d) * f
    }
  }
  // 弹簧（沿边收缩/伸展）
  for (const e of edges) {
    const a = nodes.find((x) => x.id === e.fromId)
    const b = nodes.find((x) => x.id === e.toId)
    if (a === undefined || b === undefined) continue
    const dx = b.x - a.x
    const dy = b.y - a.y
    const d = Math.sqrt(dx * dx + dy * dy) || 1
    const f = (d - SPRING_REST) * SPRING_K
    a.vx += (dx / d) * f
    a.vy += (dy / d) * f
    b.vx -= (dx / d) * f
    b.vy -= (dy / d) * f
  }
  // 重力 + 积分（中心钉原点）
  for (const node of nodes) {
    if (node.isCenter) {
      node.x = 0
      node.y = 0
      node.vx = 0
      node.vy = 0
      continue
    }
    node.vx -= node.x * GRAVITY
    node.vy -= node.y * GRAVITY
    node.vx *= DAMPING
    node.vy *= DAMPING
    const v = Math.sqrt(node.vx * node.vx + node.vy * node.vy)
    if (v > MAX_V) {
      node.vx *= MAX_V / v
      node.vy *= MAX_V / v
    }
    node.x += node.vx
    node.y += node.vy
  }
}

/** 节点圆角矩形尺寸（按名长自适应） */
function nodeSize(name: string): { w: number; h: number } {
  const w = Math.min(160, Math.max(64, name.length * 14 + 26))
  return { w, h: 34 }
}

export function RelationGraphPage() {
  const navigate = useNavigate()

  /* ---- 左栏：搜索与中心词条 ---- */
  const [keyword, setKeyword] = useState('')
  const [candidates, setCandidates] = useState<EntryDto[]>([])
  const [searching, setSearching] = useState(false)
  const [searchedOnce, setSearchedOnce] = useState(false)
  const [center, setCenter] = useState<EntryDto | null>(null)

  /* ---- 图数据 ---- */
  const [relations, setRelations] = useState<EntryRelationDto[]>([])
  const [graphLoading, setGraphLoading] = useState(false)
  const [graphError, setGraphError] = useState<string | null>(null)
  /** 图版本号：中心/关系变化 → 重建节点并重启力导向 */
  const [graphVersion, setGraphVersion] = useState(0)

  /* ---- 力导向运行态（节点存 ref，tick 触发重绘） ---- */
  const nodesRef = useRef<GraphNode[]>([])
  const edgesRef = useRef<GraphEdge[]>([])
  const [, setTick] = useState(0)
  const rafRef = useRef<number | null>(null)

  /* ---- 视图变换：缩放/平移 ---- */
  const [view, setView] = useState({ zoom: 1, x: 0, y: 0 })
  const viewRef = useRef(view)

  const applyView = useCallback((next: { zoom: number; x: number; y: number }) => {
    viewRef.current = next
    setView(next)
  }, [])

  /* ---- 画布尺寸 ---- */
  const canvasWrapRef = useRef<HTMLDivElement | null>(null)
  const [canvasSize, setCanvasSize] = useState({ w: 800, h: 520 })

  /* ---- 节点浮卡 ---- */
  const [popoverNodeId, setPopoverNodeId] = useState<number | null>(null)
  const [detail, setDetail] = useState<EntryDetailDto | null>(null)
  const [detailLoading, setDetailLoading] = useState(false)

  /* ---- 指针交互态 ---- */
  const dragRef = useRef<{
    mode: 'pan' | 'node'
    nodeId: number | null
    lastX: number
    lastY: number
    moved: number
  } | null>(null)
  const [panning, setPanning] = useState(false)

  /** 词条搜索（Entry.Search：空白关键词返回空集，不发无效请求） */
  const doSearch = useCallback(async () => {
    const kw = keyword.trim()
    if (kw === '') return
    setSearching(true)
    try {
      const res = await bridge.call('Entry.Search', { keyword: kw, entryType: null })
      setCandidates(res ?? [])
      setSearchedOnce(true)
    } catch (err) {
      setGraphError(err instanceof Error ? err.message : '词条搜索失败')
    } finally {
      setSearching(false)
    }
  }, [keyword])

  /** 选择中心词条：拉 1 度闭包关系 → 建图 → 重启力导向 */
  const selectCenter = useCallback(async (entry: EntryDto) => {
    setCenter(entry)
    setPopoverNodeId(null)
    setDetail(null)
    setGraphLoading(true)
    setGraphError(null)
    setView({ zoom: 1, x: 0, y: 0 })
    viewRef.current = { zoom: 1, x: 0, y: 0 }
    try {
      const rels = (await bridge.call('Entry.GetRelations', { entryId: entry.id })) ?? []
      // 1 度闭包节点集：中心 + 全部对端词条（真实关系数据，无假节点）
      const nodeMap = new Map<number, string>()
      nodeMap.set(entry.id, entry.name)
      for (const r of rels) {
        if (!nodeMap.has(r.fromEntryId)) nodeMap.set(r.fromEntryId, r.fromName)
        if (!nodeMap.has(r.toEntryId)) nodeMap.set(r.toEntryId, r.toName)
      }
      const nodes: GraphNode[] = [...nodeMap.entries()].map(([id, name], idx) => {
        const isCenter = id === entry.id
        // 邻居按序均匀撒在外圈，力导向会自行收敛
        const angle = (idx / Math.max(1, nodeMap.size - 1)) * Math.PI * 2
        const radius = isCenter ? 0 : 180 + (idx % 3) * 40
        return {
          id,
          name,
          isCenter,
          x: Math.cos(angle) * radius,
          y: Math.sin(angle) * radius,
          vx: 0,
          vy: 0,
        }
      })
      const edges: GraphEdge[] = rels.map((r) => ({
        fromId: r.fromEntryId,
        toId: r.toEntryId,
        label:
          r.relText !== ''
            ? r.relText
            : (REL_TYPE_LABELS[r.relType] ?? r.relType),
        bidirectional: r.bidirectional,
      }))
      nodesRef.current = nodes
      edgesRef.current = edges
      setRelations(rels)
      setGraphVersion((v) => v + 1)
    } catch (err) {
      setGraphError(err instanceof Error ? err.message : '关系读取失败')
      nodesRef.current = []
      edgesRef.current = []
    } finally {
      setGraphLoading(false)
    }
  }, [])

  /** 力导向分帧运行（graphVersion 变化重启；300 轮 / 每帧 10 轮） */
  useEffect(() => {
    if (nodesRef.current.length === 0) return
    let iter = 0
    const step = (): void => {
      for (let k = 0; k < ITERS_PER_FRAME && iter < TOTAL_ITERS; k++) {
        simulateStep(nodesRef.current, edgesRef.current)
        iter++
      }
      setTick((t) => t + 1)
      if (iter < TOTAL_ITERS) {
        rafRef.current = requestAnimationFrame(step)
      }
    }
    rafRef.current = requestAnimationFrame(step)
    return () => {
      if (rafRef.current !== null) cancelAnimationFrame(rafRef.current)
      rafRef.current = null
    }
  }, [graphVersion])

  /** 画布尺寸自适应 */
  useEffect(() => {
    const el = canvasWrapRef.current
    if (el === null) return
    const observer = new ResizeObserver((entries) => {
      const rect = entries[0]?.contentRect
      if (rect !== undefined) {
        setCanvasSize({ w: rect.width, h: rect.height })
      }
    })
    observer.observe(el)
    return () => observer.disconnect()
  }, [])

  /** 滚轮缩放（围绕光标；native 监听以 preventDefault） */
  useEffect(() => {
    const el = canvasWrapRef.current
    if (el === null) return
    const onWheel = (e: WheelEvent): void => {
      e.preventDefault()
      const rect = el.getBoundingClientRect()
      // 相对图原点（容器中心）的光标坐标
      const cx = e.clientX - rect.left - rect.width / 2
      const cy = e.clientY - rect.top - rect.height / 2
      const cur = viewRef.current
      const nextZoom = Math.min(3, Math.max(0.3, cur.zoom * (e.deltaY < 0 ? 1.1 : 0.9)))
      const ratio = nextZoom / cur.zoom
      applyView({
        zoom: nextZoom,
        x: cx - (cx - cur.x) * ratio,
        y: cy - (cy - cur.y) * ratio,
      })
    }
    el.addEventListener('wheel', onWheel, { passive: false })
    return () => el.removeEventListener('wheel', onWheel)
  }, [applyView])

  /** 指针按下：背景=平移，节点=拖节点（≤4px 视为点击） */
  const onPointerDown = useCallback((e: React.PointerEvent<SVGSVGElement>) => {
    const target = e.target as Element
    const nodeGroup = target.closest('[data-node-id]')
    if (nodeGroup !== null) {
      dragRef.current = {
        mode: 'node',
        nodeId: Number(nodeGroup.getAttribute('data-node-id')),
        lastX: e.clientX,
        lastY: e.clientY,
        moved: 0,
      }
    } else {
      dragRef.current = { mode: 'pan', nodeId: null, lastX: e.clientX, lastY: e.clientY, moved: 0 }
      setPanning(true)
    }
    e.currentTarget.setPointerCapture(e.pointerId)
  }, [])

  /** 指针移动：按模式平移画布或拖动节点 */
  const onPointerMove = useCallback((e: React.PointerEvent<SVGSVGElement>) => {
    const drag = dragRef.current
    if (drag === null) return
    const dx = e.clientX - drag.lastX
    const dy = e.clientY - drag.lastY
    drag.lastX = e.clientX
    drag.lastY = e.clientY
    drag.moved += Math.abs(dx) + Math.abs(dy)
    if (drag.mode === 'pan') {
      const cur = viewRef.current
      applyView({ zoom: cur.zoom, x: cur.x + dx, y: cur.y + dy })
    } else if (drag.nodeId !== null) {
      const node = nodesRef.current.find((nd) => nd.id === drag.nodeId)
      if (node !== undefined && !node.isCenter) {
        const cur = viewRef.current
        node.x += dx / cur.zoom
        node.y += dy / cur.zoom
        setTick((t) => t + 1)
      }
    }
  }, [applyView])

  /** 指针抬起：节点轻点 → 浮出词条卡 */
  const onPointerUp = useCallback(
    (e: React.PointerEvent<SVGSVGElement>) => {
      const drag = dragRef.current
      dragRef.current = null
      setPanning(false)
      if (
        drag !== null &&
        drag.mode === 'node' &&
        drag.nodeId !== null &&
        drag.moved < 4
      ) {
        e.preventDefault()
        setPopoverNodeId(drag.nodeId)
        setDetail(null)
        setDetailLoading(true)
        bridge
          .call('Entry.GetDetail', { entryId: drag.nodeId })
          .then((res) => setDetail(res))
          .catch(() => setDetail(null))
          .finally(() => setDetailLoading(false))
      }
    },
    [],
  )

  /** 浮卡「查看词条详情」：App.Navigate（容错，宿主只认一级路由）+ 本地路径路由深链选中词条 */
  const openEntryDetail = useCallback(
    async (entryId: number) => {
      try {
        // 批次 6：宿主 Navigate 契约只承载 page（一级路由）；词条选中由前端路径路由 /worldbuilding/:id
        // 承载（HostRouteSync 对宿主归一为 /worldbuilding），修复此前仅跳列表不选中词条的问题。
        await bridge.call('App.Navigate', { page: '/worldbuilding' })
      } catch {
        // 宿主路由未登记时静默，本地路由兜底
      }
      navigate(`/worldbuilding/${entryId}`)
    },
    [navigate],
  )

  /** 浮卡锚点：图坐标 → 画布屏幕坐标（画布原点在中心） */
  const popoverPos = useMemo(() => {
    if (popoverNodeId === null) return null
    const node = nodesRef.current.find((nd) => nd.id === popoverNodeId)
    if (node === undefined) return null
    const { zoom, x: vx, y: vy } = view
    const px = node.x * zoom + vx + canvasSize.w / 2
    const py = node.y * zoom + vy + canvasSize.h / 2
    return {
      x: Math.min(canvasSize.w - 260, Math.max(8, px + 16)),
      y: Math.min(canvasSize.h - 160, Math.max(8, py + 16)),
    }
  }, [popoverNodeId, view, canvasSize, detail])

  const nodes = nodesRef.current
  const edges = edgesRef.current
  const popoverNode = popoverNodeId !== null ? nodes.find((nd) => nd.id === popoverNodeId) : undefined

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>关系图</h1>
      <p className={styles.description}>
        人物关系一目了然：以任一词条为中心展开 1 度语义关系网，滚轮缩放、拖拽平移。
      </p>

      <div className={styles.layout}>
        {/* ===== 左栏：搜索 + 中心词条 ===== */}
        <div className={styles.sidePanel}>
          <div className={styles.searchRow}>
            <input
              className={styles.searchInput}
              value={keyword}
              onChange={(e) => setKeyword(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && !e.nativeEvent.isComposing) void doSearch()
              }}
              placeholder="搜索词条名"
              aria-label="搜索词条"
            />
            <button
              type="button"
              className={styles.searchBtn}
              disabled={searching || keyword.trim() === ''}
              onClick={() => void doSearch()}
            >
              <Search size={14} aria-hidden />
              搜索
            </button>
          </div>

          {searchedOnce && candidates.length === 0 && !searching && (
            <p className={styles.sideError}>没有匹配的词条，换个关键词试试。</p>
          )}
          {candidates.length > 0 && (
            <div className={styles.candidateList}>
              {candidates.map((entry) => (
                <button
                  type="button"
                  key={entry.id}
                  className={styles.candidateBtn}
                  onClick={() => void selectCenter(entry)}
                >
                  <span className={styles.candidateName}>
                    <span className={styles.candidateType}>{entry.type}</span>
                    {entry.name}
                  </span>
                  {entry.summary !== '' && (
                    <span className={styles.candidateSummary}>{entry.summary}</span>
                  )}
                </button>
              ))}
            </div>
          )}

          {center !== null && (
            <div className={styles.centerCard}>
              <div className={styles.centerLabel}>当前中心词条</div>
              <div className={styles.centerName}>{center.name}</div>
              <div className={styles.centerMeta}>
                {graphLoading
                  ? '正在读取关系…'
                  : `${nodes.length} 个节点 · ${relations.length} 条关系`}
              </div>
              <button
                type="button"
                className={styles.relayoutBtn}
                onClick={() => setGraphVersion((v) => v + 1)}
              >
                <RefreshCw size={12} aria-hidden />
                重新布局
              </button>
            </div>
          )}

          {graphError !== null && <p className={styles.sideError}>读取失败：{graphError}</p>}

          <p className={styles.sideHint}>
            操作提示：滚轮缩放 · 拖空白处平移 · 拖节点调整布局 · 点节点浮出词条卡。
          </p>
        </div>

        {/* ===== 画布 ===== */}
        <div className={styles.canvasWrap} ref={canvasWrapRef}>
          {graphError !== null && <div className={styles.canvasError}>{graphError}</div>}

          {/* 空态引导：未选中心 */}
          {center === null && (
            <div className={styles.canvasEmpty}>
              <Search size={40} className={styles.emptyIcon} aria-hidden />
              <div className={styles.emptyTitle}>从左侧搜索并选择一个词条</div>
              <span>
                以它为中心展开 1 度关系网；关系数据全部来自设定库的语义关系，图上没有假节点。
              </span>
            </div>
          )}

          {/* 空态引导：中心词条没有关系 */}
          {center !== null && !graphLoading && nodes.length === 1 && (
            <div className={styles.canvasEmpty}>
              <div className={styles.emptyTitle}>「{center.name}」还没有语义关系</div>
              <span>先在设定库为它添加关系（亲子/师徒/敌对/自定义…），再回到这里看图。</span>
            </div>
          )}

          {nodes.length > 1 && (
            <svg
              className={`${styles.canvas} ${panning ? styles.canvasPanning : ''}`}
              onPointerDown={onPointerDown}
              onPointerMove={onPointerMove}
              onPointerUp={onPointerUp}
            >
              <defs>
                <marker
                  id="rg-arrow"
                  viewBox="0 0 10 10"
                  refX="9"
                  refY="5"
                  markerWidth="7"
                  markerHeight="7"
                  orient="auto-start-reverse"
                >
                  <path d="M 0 1 L 9 5 L 0 9 z" fill="var(--color-ink-secondary)" />
                </marker>
              </defs>
              <g
                transform={`translate(${canvasSize.w / 2 + view.x} ${canvasSize.h / 2 + view.y}) scale(${view.zoom})`}
              >
                {/* 边层 */}
                {edges.map((e, i) => {
                  const a = nodes.find((nd) => nd.id === e.fromId)
                  const b = nodes.find((nd) => nd.id === e.toId)
                  if (a === undefined || b === undefined) return null
                  const mx = (a.x + b.x) / 2
                  const my = (a.y + b.y) / 2
                  return (
                    <g key={`edge-${i}`}>
                      <line
                        className={styles.edgeLine}
                        x1={a.x}
                        y1={a.y}
                        x2={b.x}
                        y2={b.y}
                        markerEnd={e.bidirectional ? undefined : 'url(#rg-arrow)'}
                      />
                      <text className={styles.edgeLabel} x={mx} y={my}>
                        {e.label}
                      </text>
                    </g>
                  )
                })}
                {/* 节点层 */}
                {nodes.map((nd) => {
                  const size = nodeSize(nd.name)
                  return (
                    <g
                      key={nd.id}
                      data-node-id={nd.id}
                      transform={`translate(${nd.x} ${nd.y})`}
                    >
                      <rect
                        className={`${styles.nodeRect} ${nd.isCenter ? styles.nodeRectCenter : ''}`}
                        x={-size.w / 2}
                        y={-size.h / 2}
                        width={size.w}
                        height={size.h}
                        rx={10}
                        ry={10}
                      />
                      <text className={styles.nodeText} x={0} y={1}>
                        {nd.name}
                      </text>
                    </g>
                  )
                })}
              </g>
            </svg>
          )}

          {/* 节点浮出词条卡 */}
          {popoverNode !== undefined && popoverPos !== null && (
            <div className={styles.nodePopover} style={{ left: popoverPos.x, top: popoverPos.y }}>
              <div className={styles.popoverName}>{popoverNode.name}</div>
              <div className={styles.popoverType}>
                {detailLoading ? '读取词条详情…' : (detail?.type ?? '词条')}
              </div>
              {detail !== null && detail.summary !== '' && (
                <div className={styles.popoverSummary}>{detail.summary}</div>
              )}
              <div className={styles.popoverActions}>
                <button
                  type="button"
                  className={styles.popoverBtn}
                  onClick={() => void openEntryDetail(popoverNode.id)}
                >
                  <ExternalLink size={12} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
                  查看词条详情
                </button>
                <button
                  type="button"
                  className={`${styles.popoverBtn} ${styles.popoverClose}`}
                  onClick={() => setPopoverNodeId(null)}
                >
                  <X size={12} aria-hidden style={{ marginRight: 4, verticalAlign: -2 }} />
                  关闭
                </button>
              </div>
            </div>
          )}

          {/* 缩放提示 */}
          {center !== null && <span className={styles.zoomHint}>缩放 {(view.zoom * 100).toFixed(0)}%</span>}
        </div>
      </div>
    </div>
  )
}
