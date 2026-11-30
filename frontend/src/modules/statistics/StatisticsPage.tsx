/**
 * 统计与进度页 —— 批次 2 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法，无 Mock 假数据，无数据渲染空态）：
 * - WritingStats.GetProgress     → 目标进度环（进度百分比 / 每日应写目标 / 今日达成）
 * - WritingStats.GetChapterStats → 总章节数 / 已完成章数（状态分布）/ 各卷章节分布条图
 * - WritingStats.GetDaily(30 天) → 连续写作天数 / 今日与本周新增 / 30 日净变化折线 / 14 日新增柱图
 *
 * 图表全部为自绘 SVG（polyline 折线 + rect 柱图 + circle 描边环），不引第三方图表库。
 */
import { useEffect, useMemo, useState } from 'react'
import { BookOpen, Flame, Target, Type } from 'lucide-react'
import { bridge } from '@/bridge'
import type {
  ChapterStatsDto,
  DailyStatDto,
  WritingProgressDto,
} from '@/bridge'
import styles from './StatisticsPage.module.css'

/* ===== 本地日期工具（与 C# DateOnly 的 ISO yyyy-MM-dd 传输格式一致） ===== */

/** 本地日 → ISO yyyy-MM-dd */
function toIsoDate(d: Date): string {
  const m = `${d.getMonth() + 1}`.padStart(2, '0')
  const day = `${d.getDate()}`.padStart(2, '0')
  return `${d.getFullYear()}-${m}-${day}`
}

/** 今天（本地日） */
function todayIso(): string {
  return toIsoDate(new Date())
}

/** 今天往前偏移 n 天的 ISO 日期 */
function isoDaysAgo(n: number): string {
  const d = new Date()
  d.setDate(d.getDate() - n)
  return toIsoDate(d)
}

/** 短月日展示（MM-DD） */
function shortDate(iso: string): string {
  return iso.slice(5)
}

/** 数字千分位 */
function fmtNum(n: number): string {
  return n.toLocaleString('zh-CN')
}

/** 字数缩写（1.2 万） */
function fmtWords(n: number): string {
  if (Math.abs(n) >= 10000) {
    const v = n / 10000
    return `${v.toFixed(1)} 万`
  }
  return fmtNum(n)
}

export function StatisticsPage() {
  const [progress, setProgress] = useState<WritingProgressDto | null>(null)
  const [chapterStats, setChapterStats] = useState<ChapterStatsDto | null>(null)
  const [dailyDays, setDailyDays] = useState<DailyStatDto[]>([])
  const [streakDays, setStreakDays] = useState(0)
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    async function load() {
      setLoading(true)
      try {
        // 三项聚合并行取数：进度 / 章节统计 / 近 30 天每日统计
        const range = { from: isoDaysAgo(29), to: todayIso() }
        const [p, cs, daily] = await Promise.all([
          bridge.call('WritingStats.GetProgress'),
          bridge.call('WritingStats.GetChapterStats'),
          bridge.call('WritingStats.GetDaily', { range }),
        ])
        if (cancelled) return
        setProgress(p)
        setChapterStats(cs)
        setDailyDays(daily?.days ?? [])
        setStreakDays(daily?.writingStreakDays ?? 0)
        setLoadError(null)
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : '统计读取失败')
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

  /* ---- 派生统计 ---- */
  const derived = useMemo(() => {
    const today = todayIso()
    // 今日新增 = 今日行 wordsNet（无行即 0）
    const todayRow = dailyDays.find((d) => d.statDate === today)
    const todayNet = todayRow?.wordsNet ?? 0
    // 本周新增 = 最近 7 天（含今日）行 wordsNet 合计
    const weekFrom = isoDaysAgo(6)
    const weekNet = dailyDays
      .filter((d) => d.statDate >= weekFrom)
      .reduce((acc, d) => acc + d.wordsNet, 0)
    // 总章节 / 已完成（状态分布口径）
    const totalChapters = chapterStats?.chapters.length ?? 0
    const completedChapters =
      chapterStats?.statusCounts
        .filter((s) => s.status === 'Completed')
        .reduce((acc, s) => acc + s.count, 0) ?? 0
    // 无数据判定：全书无字数、无章节、30 天无统计行 → 空态
    const isEmpty =
      (chapterStats?.totalWords ?? 0) === 0 &&
      totalChapters === 0 &&
      dailyDays.length === 0
    return { todayNet, weekNet, totalChapters, completedChapters, isEmpty }
  }, [chapterStats, dailyDays])

  if (loading) {
    return (
      <div className={styles.page}>
        <h1 className={styles.title}>统计与进度</h1>
        <p className={styles.description}>正在从宿主读取创作统计…</p>
      </div>
    )
  }

  if (loadError !== null) {
    return (
      <div className={styles.page}>
        <h1 className={styles.title}>统计与进度</h1>
        <p className={styles.errorNote}>统计读取失败：{loadError}</p>
      </div>
    )
  }

  if (derived.isEmpty) {
    return (
      <div className={styles.page}>
        <h1 className={styles.title}>统计与进度</h1>
        <p className={styles.description}>
          创作数据一目了然：字数、写作时长、章节进度等统计图表。
        </p>
        <div className={styles.empty}>
          <Type size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>暂无统计数据</div>
          <span>当前项目还没有写作记录——在写作台写下第一章后，这里会呈现你的创作曲线。</span>
        </div>
      </div>
    )
  }

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>统计与进度</h1>
      <p className={styles.description}>
        创作数据一目了然：字数、写作时长、章节进度等统计图表。
      </p>

      {/* ===== 四统计卡 ===== */}
      <div className={styles.cards}>
        <div className={styles.card}>
          <span className={styles.cardHead}>
            <span className={styles.cardIcon}>
              <Type size={14} aria-hidden />
            </span>
            总字数
          </span>
          <span className={styles.cardValue}>{fmtWords(progress?.currentWords ?? 0)}</span>
          <span className={styles.cardHint}>目标 {progress && progress.targetWords > 0 ? fmtWords(progress.targetWords) : '未设置'}</span>
        </div>
        <div className={styles.card}>
          <span className={styles.cardHead}>
            <span className={styles.cardIcon}>
              <BookOpen size={14} aria-hidden />
            </span>
            总章节
          </span>
          <span className={styles.cardValue}>{fmtNum(derived.totalChapters)}</span>
          <span className={styles.cardHint}>
            平均章长 {fmtWords(Math.round(chapterStats?.averageChapterLength ?? 0))} 字
          </span>
        </div>
        <div className={styles.card}>
          <span className={styles.cardHead}>
            <span className={styles.cardIcon}>
              <BookOpen size={14} aria-hidden />
            </span>
            已完成
          </span>
          <span className={styles.cardValue}>{fmtNum(derived.completedChapters)} 章</span>
          <span className={styles.cardHint}>
            完成章均长 {fmtWords(Math.round(chapterStats?.averageCompletedLength ?? 0))} 字
          </span>
        </div>
        <div className={styles.card}>
          <span className={styles.cardHead}>
            <span className={styles.cardIcon}>
              <Flame size={14} aria-hidden />
            </span>
            连续写作
          </span>
          <span className={styles.cardValue}>{fmtNum(streakDays)} 天</span>
          <span className={styles.cardHint}>
            今日新增 {fmtWords(derived.todayNet)} 字
          </span>
        </div>
      </div>

      {/* ===== 图表区 ===== */}
      <div className={styles.charts}>
        {/* 30 日净变化折线（自绘 SVG polyline） */}
        <div className={styles.chartPanel}>
          <h2 className={styles.chartTitle}>
            近 30 日净变化（本周新增 {fmtWords(derived.weekNet)} 字）
          </h2>
          <NetChangeLineChart days={dailyDays} />
        </div>

        {/* 14 日新增柱图 */}
        <div className={styles.chartPanel}>
          <h2 className={styles.chartTitle}>近 14 日每日新增</h2>
          <DailyBars days={dailyDays.slice(-14)} />
        </div>

        {/* 章节分布条图（各卷字数分布） */}
        <div className={styles.chartPanel}>
          <h2 className={styles.chartTitle}>章节分布（各卷字数）</h2>
          <VolumeBars
            volumes={chapterStats?.volumes ?? []}
            total={Math.max(chapterStats?.totalWords ?? 0, 1)}
          />
        </div>

        {/* 目标环（WritingStats.GetProgress 进度百分比） */}
        <div className={styles.chartPanel}>
          <h2 className={styles.chartTitle}>
            <Target size={15} aria-hidden style={{ verticalAlign: -2, marginRight: 4 }} />
            写作目标进度
          </h2>
          <div className={styles.goalBody}>
            <GoalRing progress={progress} />
            <div className={styles.ringLegend}>
            <span>今日目标：{progress?.todayTargetMet ? '已达成' : '未达成'}</span>
            {progress?.suggestedDailyWords != null && (
              <span>按计划完成日倒推，每日应写 {fmtWords(progress.suggestedDailyWords)} 字</span>
            )}
            {progress?.planDueDate != null && (
              <span>
                计划完成：{progress.planDueDate}
                {progress.daysRemaining != null &&
                  (progress.daysRemaining >= 0
                    ? `（剩 ${progress.daysRemaining} 天）`
                    : `（已逾期 ${-progress.daysRemaining} 天）`)}
              </span>
            )}
            </div>
          </div>
        </div>
      </div>
    </div>
  )
}

/* =====================================================================================
 * 自绘 SVG 图表子组件
 * ===================================================================================== */

/** 30 日净变化折线：正净增用强调绿、负净增数据点用警告色标注 */
function NetChangeLineChart({ days }: { days: DailyStatDto[] }) {
  const W = 460
  const H = 136
  const PAD = { top: 16, right: 12, bottom: 26, left: 40 }
  if (days.length === 0) {
    return <p className="text-secondary">近 30 天没有写作记录。</p>
  }
  // 30 个固定槽位（含无数据日，折线在无数据处断开更真实——此处直接用返回行按序连线）
  const max = Math.max(...days.map((d) => d.wordsNet), 1)
  const min = Math.min(...days.map((d) => d.wordsNet), 0)
  const span = Math.max(max - min, 1)
  const plotW = W - PAD.left - PAD.right
  const plotH = H - PAD.top - PAD.bottom
  const toX = (i: number) => PAD.left + (i / Math.max(days.length - 1, 1)) * plotW
  const toY = (v: number) => PAD.top + (1 - (v - min) / span) * plotH
  const points = days.map((d, i) => `${toX(i).toFixed(1)},${toY(d.wordsNet).toFixed(1)}`).join(' ')
  // 零线 y（净变化 0 基准）
  const zeroY = toY(0)
  return (
    <svg className={styles.chartSvg} viewBox={`0 0 ${W} ${H}`} role="img" aria-label="近 30 日净变化折线图">
      {/* 横向网格与纵轴刻度 */}
      {[0, 0.5, 1].map((t) => {
        const v = min + span * t
        const y = toY(v)
        return (
          <g key={t}>
            <line x1={PAD.left} x2={W - PAD.right} y1={y} y2={y} stroke="var(--color-divider)" />
            <text className={styles.axisText} x={PAD.left - 6} y={y + 4} textAnchor="end">
              {fmtWords(Math.round(v))}
            </text>
          </g>
        )
      })}
      {/* 零线加重 */}
      <line x1={PAD.left} x2={W - PAD.right} y1={zeroY} y2={zeroY} stroke="var(--color-border)" strokeDasharray="4 3" />
      {/* 折线主体 */}
      <polyline
        points={points}
        fill="none"
        stroke="var(--color-accent)"
        strokeWidth={2}
        strokeLinejoin="round"
        strokeLinecap="round"
      />
      {/* 数据点：负值点用警告色 */}
      {days.map((d, i) => (
        <circle
          key={d.statDate}
          cx={toX(i)}
          cy={toY(d.wordsNet)}
          r={2.5}
          fill={d.wordsNet < 0 ? 'var(--color-warning)' : 'var(--color-accent-hover)'}
        />
      ))}
      {/* 横轴：首/中/尾三个日期刻度 */}
      {[0, Math.floor(days.length / 2), days.length - 1].map((i) => (
        <text key={i} className={styles.axisText} x={toX(i)} y={H - 8} textAnchor="middle">
          {shortDate(days[i].statDate)}
        </text>
      ))}
    </svg>
  )
}

/** 14 日新增柱图：wordsAdded 取值；缺数据日按 0 填充为灰柱（v0.7.4：数据稀疏时不再出现巨宽单柱） */
function DailyBars({ days }: { days: DailyStatDto[] }) {
  const W = 460
  const H = 136
  const PAD = { top: 16, right: 12, bottom: 26, left: 40 }
  if (days.length === 0) {
    return <p className="text-secondary">暂无每日新增数据。</p>
  }
  // 以「今天」为终点补齐近 14 天（GetDaily 只回有数据的行，稀疏时会出现巨宽单柱）
  const byDate = new Map(days.map((d) => [d.statDate, d]))
  const filled: DailyStatDto[] = []
  for (let i = 13; i >= 0; i--) {
    const d = new Date()
    d.setDate(d.getDate() - i)
    const key = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
    filled.push(
      byDate.get(key) ?? {
        statDate: key,
        wordsAdded: 0,
        wordsDeleted: 0,
        wordsNet: 0,
        chaptersTouched: 0,
      },
    )
  }
  const maxAdded = Math.max(...filled.map((d) => d.wordsAdded), 1)
  const plotW = W - PAD.left - PAD.right
  const plotH = H - PAD.top - PAD.bottom
  const slot = plotW / filled.length
  const barW = Math.min(Math.max(slot - 6, 4), 40)
  return (
    <svg className={styles.chartSvg} viewBox={`0 0 ${W} ${H}`} role="img" aria-label="近 14 日每日新增柱状图">
      {[0.5, 1].map((t) => {
        const y = PAD.top + (1 - t) * plotH
        return (
          <g key={t}>
            <line x1={PAD.left} x2={W - PAD.right} y1={y} y2={y} stroke="var(--color-divider)" />
            <text className={styles.axisText} x={PAD.left - 6} y={y + 4} textAnchor="end">
              {fmtWords(Math.round(maxAdded * t))}
            </text>
          </g>
        )
      })}
      {filled.map((d, i) => {
        const h = (d.wordsAdded / maxAdded) * plotH
        const x = PAD.left + i * slot + (slot - barW) / 2
        const y = PAD.top + plotH - h
        return (
          <g key={d.statDate}>
            <rect
              x={x}
              y={y}
              width={barW}
              height={Math.max(h, 1)}
              rx={3}
              fill={d.wordsAdded > 0 ? 'var(--color-accent)' : 'var(--color-border)'}
            />
            {/* 值标注：只在柱足够高时画，避免拥挤 */}
            {d.wordsAdded > 0 && h > 14 && (
              <text className={styles.valueText} x={x + barW / 2} y={y - 4} textAnchor="middle">
                {fmtWords(d.wordsAdded)}
              </text>
            )}
            {/* 隔两根画一个日期刻度 */}
            {i % 2 === 0 && (
              <text className={styles.axisText} x={x + barW / 2} y={H - 8} textAnchor="middle">
                {shortDate(d.statDate)}
              </text>
            )}
          </g>
        )
      })}
    </svg>
  )
}

/** 章节分布横条：各卷（含未分卷组）字数占比 */
function VolumeBars({
  volumes,
  total,
}: {
  volumes: Array<{ volumeId: number | null; title: string; words: number; chapterCount: number }>
  total: number
}) {
  const list = volumes.filter((v) => v.chapterCount > 0 || v.words > 0)
  if (list.length === 0) {
    return <p className="text-secondary">还没有任何卷章。</p>
  }
  return (
    <div>
      {list.map((v) => {
        const pct = Math.max(Math.round((v.words / total) * 100), 0)
        return (
          <div className={styles.barRow} key={v.volumeId ?? 'unfiled'}>
            <span className={styles.barName} title={v.title}>
              {v.title}
            </span>
            <div className={styles.barTrack}>
              <div className={styles.barFill} style={{ width: `${pct}%` }} />
            </div>
            <span className={styles.barValue}>
              {fmtWords(v.words)} 字 / {v.chapterCount} 章
            </span>
          </div>
        )
      })}
    </div>
  )
}

/** 目标环：SVG 描边圆环，进度百分比 0~100；目标未设置时置灰提示 */
function GoalRing({ progress }: { progress: WritingProgressDto | null }) {
  const target = progress?.targetWords ?? 0
  const R = 54
  const C = 2 * Math.PI * R
  const pct = target > 0 ? Math.min(Math.max(progress?.progressPercent ?? 0, 0), 100) : 0
  const dash = (pct / 100) * C
  return (
    <div style={{ display: 'flex', justifyContent: 'center' }}>
      <svg width={104} height={104} viewBox="0 0 140 140" role="img" aria-label="写作目标进度环">
        {/* 背景轨道 */}
        <circle cx={70} cy={70} r={R} fill="none" stroke="var(--color-bg-panel)" strokeWidth={12} />
        {/* 进度弧（-90° 从顶端起画） */}
        {target > 0 && (
          <circle
            cx={70}
            cy={70}
            r={R}
            fill="none"
            stroke="var(--color-accent)"
            strokeWidth={12}
            strokeLinecap="round"
            strokeDasharray={`${dash} ${C - dash}`}
            transform="rotate(-90 70 70)"
          />
        )}
        {/* 中心数字 */}
        <text x={70} y={66} textAnchor="middle" fontSize={22} fontWeight={700} fill="var(--color-ink)">
          {target > 0 ? `${Math.round(pct)}%` : '未设置'}
        </text>
        <text x={70} y={88} textAnchor="middle" fontSize={12} fill="var(--color-ink-secondary)">
          {target > 0
            ? `${fmtWords(progress?.currentWords ?? 0)} / ${fmtWords(target)}`
            : '在写作台设定全书目标字数'}
        </text>
      </svg>
    </div>
  )
}
