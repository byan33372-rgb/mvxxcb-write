/**
 * 工作台（项目工作台）页 —— 批次 2 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法，无 Mock 假数据，空数据渲染空态）：
 * - 最近项目列表：Project.GetRecent → 卡片（名称 / 路径 / 最近打开时间 / 可用态）
 * - 打开项目：Project.Open → 成功后同步全局项目名并跳写作台路由（/writing-desk）
 * - 新建项目：Project.Create（弹窗表单 + 宿主重名错误话术展示）
 * - 删除项目：Project.Delete（危险操作：必须输入项目名确认，对齐 C# 危险操作矩阵）
 * - 文件缺失条目：卡片标"文件缺失"，可移除登记（Project.RemoveRecent）或删除项目
 *
 * 【批次 4 修复】C# 尚未推送 workspace.status 事件，打开/新建项目后顶栏与状态栏仍显示"未加载项目"。
 * 现由本页在 Project.Open 成功后把项目名直接写入全局 store（只写 projectName 一个字段，
 * 其余状态仍由宿主事件驱动）；待 C# 侧 workspace.status 推送上线后此补偿可移除。
 *
 * 【批次 5：仪表盘卡片迁移】项目已打开时并行调用 WritingStats.GetProgress / GetChapterStats /
 * GetDaily(近 30 天)，渲染四张真实统计卡（总字数 / 总章节 / 连续写作 / 目标进度），
 * 数值口径与统计页一致（AD-041 净口径）；任何一项失败仅隐藏卡片区，不影响项目列表。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { BookOpen, BookPlus, Download, Flame, FolderOpen, Target, Trash2, Type, X } from 'lucide-react'
import { bridge } from '@/bridge'
import type {
  ChapterStatsDto,
  DailyStatDto,
  RecentProjectDto,
  WritingProgressDto,
} from '@/bridge'
import { useAppStore } from '@/store/appStore'
import styles from './WorkbenchPage.module.css'

/** 工作台仪表盘聚合数据（项目打开后加载；未打开项目保持 null） */
interface DashboardData {
  progress: WritingProgressDto
  chapterStats: ChapterStatsDto
  daily: DailyStatDto[]
  streakDays: number
}

/** 本地日 → ISO yyyy-MM-dd（与 C# DateOnly 传输格式一致） */
function toIsoDate(d: Date): string {
  const m = `${d.getMonth() + 1}`.padStart(2, '0')
  const day = `${d.getDate()}`.padStart(2, '0')
  return `${d.getFullYear()}-${m}-${day}`
}

/** 数字千分位 */
function fmtNum(n: number): string {
  return n.toLocaleString('zh-CN')
}

/**
 * v1.0.15：数字滚动（ui-moments 画廊式微交互的克制版）——目标值变化时 500ms ease-out 计数到位；
 * prefers-reduced-motion: reduce 直接落终值。
 */
function useCountUp(target: number, durationMs = 500): number {
  const [value, setValue] = useState(target)
  const fromRef = useRef(0)
  useEffect(() => {
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      fromRef.current = target
      setValue(target)
      return
    }
    const from = fromRef.current
    const start = performance.now()
    let raf = 0
    const tick = (now: number) => {
      const t = Math.min(1, (now - start) / durationMs)
      const eased = 1 - Math.pow(1 - t, 3)
      setValue(Math.round(from + (target - from) * eased))
      if (t < 1) raf = requestAnimationFrame(tick)
      else fromRef.current = target
    }
    raf = requestAnimationFrame(tick)
    return () => cancelAnimationFrame(raf)
  }, [target, durationMs])
  return value
}

/** 时间显示格式化（本地时区，无有效值回退"—"） */
function formatTime(iso: string | null): string {
  if (!iso) return '—'
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  return d.toLocaleString('zh-CN', { hour12: false })
}

export function WorkbenchPage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const applyWorkspaceStatus = useAppStore((s) => s.applyWorkspaceStatus)
  const projectName = useAppStore((s) => s.status.projectName)
  const setProjectDbPath = useAppStore((s) => s.setProjectDbPath)

  /* ---- 仪表盘卡片（批次 5；项目未打开时为 null，不渲染假数据） ---- */
  const [dashboard, setDashboard] = useState<DashboardData | null>(null)

  useEffect(() => {
    if (projectName === null) {
      setDashboard(null)
      return
    }
    let alive = true
    void (async () => {
      try {
        const today = new Date()
        const from = new Date()
        from.setDate(from.getDate() - 29)
        const range = { from: toIsoDate(from), to: toIsoDate(today) }
        const [progress, chapterStats, daily] = await Promise.all([
          bridge.call('WritingStats.GetProgress'),
          bridge.call('WritingStats.GetChapterStats'),
          bridge.call('WritingStats.GetDaily', { range }),
        ])
        if (!alive) return
        setDashboard({
          progress,
          chapterStats,
          daily: daily?.days ?? [],
          streakDays: daily?.writingStreakDays ?? 0,
        })
      } catch {
        if (alive) setDashboard(null) // 统计不可用：卡片区隐藏，项目列表照常
      }
    })()
    return () => {
      alive = false
    }
  }, [projectName])

  /* ---- 最近项目列表 ---- */
  /* ---- v1.0.14 导出状态 ---- */
  const [exportTarget, setExportTarget] = useState<RecentProjectDto | null>(null)
  const [exportFormat, setExportFormat] = useState<'txt-split' | 'txt-single' | 'markdown'>('txt-split')
  const [exportOutDir, setExportOutDir] = useState<string | null>(null)
  const [exportBusy, setExportBusy] = useState(false)
  const [exportOk, setExportOk] = useState<string | null>(null)
  const [exportError, setExportError] = useState<string | null>(null)

  const [projects, setProjects] = useState<RecentProjectDto[] | null>(null)
  const [listError, setListError] = useState<string | null>(null)

  /* ---- 新建项目弹窗状态 ---- */
  const [createOpen, setCreateOpen] = useState(false)
  const [createName, setCreateName] = useState('')
  const [createParentDir, setCreateParentDir] = useState('')
  const [createError, setCreateError] = useState<string | null>(null)
  const [creating, setCreating] = useState(false)

  /* ---- 删除确认弹窗状态（输入项目名确认） ---- */
  const [deleteTarget, setDeleteTarget] = useState<RecentProjectDto | null>(null)
  const [deleteConfirmText, setDeleteConfirmText] = useState('')
  const [deleteError, setDeleteError] = useState<string | null>(null)
  const [deleting, setDeleting] = useState(false)

  /* ---- 打开项目进行中标记（防双击重放） ---- */
  const [openingPath, setOpeningPath] = useState<string | null>(null)

  /* ---- 打开/移除操作的行内错误提示（v0.6.3：替代原生 window.alert，风格统一） ---- */
  const [actionError, setActionError] = useState<string | null>(null)

  /** 拉取最近项目列表（宿主不可用时 bridge 返回空数组 → 渲染空态） */
  const loadRecent = useCallback(async () => {
    try {
      const list = await bridge.call('Project.GetRecent')
      setProjects(list ?? [])
      setListError(null)
    } catch (err) {
      setListError(err instanceof Error ? err.message : '读取最近项目失败')
    }
  }, [])

  useEffect(() => {
    void loadRecent()
  }, [loadRecent])

  /** 打开项目：成功后同步全局项目名并跳写作台路由 */
  const handleOpen = useCallback(
    async (item: RecentProjectDto) => {
      if (openingPath !== null) return
      setOpeningPath(item.dbPath)
      setActionError(null)
      try {
        await bridge.call('Project.Open', { dbPath: item.dbPath })
        // 批次 4：宿主尚未推送 workspace.status，先本地补偿顶栏/状态栏项目名
        applyWorkspaceStatus({ projectName: item.name })
        setProjectDbPath(item.dbPath) // 批次 5：词条图片虚拟主机按项目目录取图
        navigateVT('/writing-desk')
      } catch (err) {
        setActionError(`打开项目失败：${err instanceof Error ? err.message : '未知错误'}`)
      } finally {
        setOpeningPath(null)
      }
    },
    [applyWorkspaceStatus, navigate, openingPath, setProjectDbPath],
  )

  /** 新建项目：提交表单 → 展示宿主重名/非法字符错误话术 → 成功后刷新列表并直接打开 */
  const handleCreate = useCallback(async () => {
    const name = createName.trim()
    if (!name || creating) return
    setCreating(true)
    setCreateError(null)
    try {
      const info = await bridge.call('Project.Create', {
        name,
        parentDir: createParentDir.trim() === '' ? null : createParentDir.trim(),
      })
      // 成功：立即打开新项目（宿主登记最近列表 + 初始化工作区），再跳写作台
      await bridge.call('Project.Open', { dbPath: info.dbPath })
      applyWorkspaceStatus({ projectName: info.name }) // 批次 4：本地补偿项目名（同 handleOpen）
      setProjectDbPath(info.dbPath) // 批次 5：图片虚拟主机取图路径
      setCreateOpen(false)
      setCreateName('')
      await loadRecent()
      navigateVT('/writing-desk')
    } catch (err) {
      // 宿主业务异常（重名/非法字符等）话术直接展示在表单下方
      setCreateError(err instanceof Error ? err.message : '创建失败')
    } finally {
      setCreating(false)
    }
  }, [applyWorkspaceStatus, createName, createParentDir, creating, loadRecent, navigate, setProjectDbPath])

  /** 新建项目：浏览选择保存位置（任意磁盘） */
  const browseCreateDir = useCallback(async () => {
    try {
      const dir = await bridge.call('App.PickFolder', {
        title: '选择项目保存位置',
        initialDir: createParentDir.trim() === '' ? null : createParentDir.trim(),
      })
      if (dir !== null) setCreateParentDir(dir)
    } catch (err) {
      setCreateError(err instanceof Error ? err.message : '选择文件夹失败')
    }
  }, [createParentDir])

  /** 从磁盘打开已有项目库（任意位置） */
  const handleOpenFromDisk = useCallback(async () => {
    setActionError(null)
    try {
      const dbPath = await bridge.call('App.PickOpenFile', {
        title: '打开项目库',
        filter: '茶间项目库 (*.chajian;*.mojing)|*.chajian;*.mojing|所有文件 (*.*)|*.*',
      })
      if (dbPath === null) return
      const info = await bridge.call('Project.Open', { dbPath })
      applyWorkspaceStatus({ projectName: info.name })
      setProjectDbPath(info.dbPath)
      navigateVT('/writing-desk')
    } catch (err) {
      setActionError(`打开项目失败：${err instanceof Error ? err.message : '未知错误'}`)
    }
  }, [applyWorkspaceStatus, navigate, setProjectDbPath])

  /** 移除"文件缺失"登记条目（幂等，不动文件） */
  const handleRemoveRecent = useCallback(
    async (item: RecentProjectDto) => {
      setActionError(null)
      try {
        await bridge.call('Project.RemoveRecent', { dbPath: item.dbPath })
        await loadRecent()
      } catch (err) {
        setActionError(`移除条目失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    },
    [loadRecent],
  )

  /** v1.0.14 导出：选择输出位置（空=默认 文档/茶间导出） */
  const handlePickExportDir = useCallback(async () => {
    try {
      const dir = await bridge.call('App.PickFolder', {
        title: '选择导出位置',
        initialDir: exportOutDir,
      })
      if (dir) setExportOutDir(dir)
    } catch {
      /* 取消或失败：保持默认 */
    }
  }, [exportOutDir])

  /** v1.0.14 导出：项目库 → 可读文本（自动分卷分章 / 单文件 / Markdown） */
  const handleExport = useCallback(async () => {
    if (!exportTarget) return
    setExportBusy(true)
    setExportOk(null)
    setExportError(null)
    try {
      const r = await bridge.call('Export.ProjectBundle', {
        dbPath: exportTarget.dbPath,
        outDir: exportOutDir,
        format: exportFormat,
      })
      setExportOk(`导出完成：${r.volumeCount} 卷 ${r.chapterCount} 章 → ${r.outputPath}`)
    } catch (err) {
      setExportError(err instanceof Error ? err.message : '导出失败')
    } finally {
      setExportBusy(false)
    }
  }, [exportTarget, exportOutDir, exportFormat])

  /** 删除项目：确认弹窗中输入项目名 → Project.Delete（宿主执行路径校验后删除库文件与目录） */
  const projectDbPath = useAppStore((s) => s.projectDbPath)
  const handleDelete = useCallback(async () => {
    const target = deleteTarget
    if (!target || deleting) return
    setDeleting(true)
    setDeleteError(null)
    try {
      await bridge.call('Project.Delete', { dbPath: target.dbPath })
      // v0.7.2 修复：删除当前打开的项目时同步清空工作区状态（此前顶栏项目名滞留已删项目）
      if (
        projectDbPath !== null &&
        projectDbPath.toLowerCase() === target.dbPath.toLowerCase()
      ) {
        setProjectDbPath(null)
        applyWorkspaceStatus({
          projectName: null,
          projectDbPath: null,
          chapterTitle: null,
          wordCount: null,
          progressPercent: null,
        })
      }
      setDeleteTarget(null)
      setDeleteConfirmText('')
      await loadRecent()
    } catch (err) {
      setDeleteError(err instanceof Error ? err.message : '删除失败')
    } finally {
      setDeleting(false)
    }
  }, [deleteTarget, deleting, loadRecent, projectDbPath, applyWorkspaceStatus, setProjectDbPath])

  const listLoading = projects === null
  const showEmpty = projects !== null && projects.length === 0

  /* ---- 仪表盘派生值（与统计页同口径：状态分布 Completed 计数、今日/连续写作） ---- */
  const totalChapters = dashboard?.chapterStats.chapters.length ?? 0
  /* v1.0.15：仪表盘数字滚动（reduced-motion 直接落终值） */
  const animWords = useCountUp(dashboard?.progress.currentWords ?? 0)
  const animChapters = useCountUp(totalChapters)
  const animStreak = useCountUp(dashboard?.streakDays ?? 0)
  const completedChapters =
    dashboard?.chapterStats.statusCounts
      .filter((s) => s.status === 'Completed')
      .reduce((acc, s) => acc + s.count, 0) ?? 0
  const todayIso = toIsoDate(new Date())
  const todayNet =
    dashboard?.daily.find((d) => d.statDate === todayIso)?.wordsNet ?? 0

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>工作台</h1>
      <p className={styles.description}>
        项目管理与快速进入：浏览所有小说项目并快速恢复上次创作进度。
      </p>

      {/* 仪表盘卡片：仅在项目已打开且统计可用时渲染（批次 5） */}
      {projectName !== null && dashboard !== null && (
        <div className={styles.statsGrid}>
          <div className={styles.statCard}>
            <Type size={18} className={styles.statIcon} aria-hidden />
            <div className={styles.statBody}>
              <span className={styles.statLabel}>总字数</span>
              <span className={styles.statValue}>{fmtNum(animWords)}</span>
              <span className={styles.statSub}>
                {dashboard.progress.targetWords > 0
                  ? `目标 ${fmtNum(dashboard.progress.targetWords)} 字`
                  : '目标未设置'}
              </span>
            </div>
          </div>
          <div className={styles.statCard}>
            <BookOpen size={18} className={styles.statIcon} aria-hidden />
            <div className={styles.statBody}>
              <span className={styles.statLabel}>总章节</span>
              <span className={styles.statValue}>{fmtNum(animChapters)}</span>
              <span className={styles.statSub}>已完成 {fmtNum(completedChapters)} 章</span>
            </div>
          </div>
          <div className={styles.statCard}>
            <Flame size={18} className={styles.statIcon} aria-hidden />
            <div className={styles.statBody}>
              <span className={styles.statLabel}>连续写作</span>
              <span className={styles.statValue}>{fmtNum(animStreak)} 天</span>
              <span className={styles.statSub}>今日新增 {fmtNum(todayNet)} 字</span>
            </div>
          </div>
          <div className={styles.statCard}>
            <Target size={18} className={styles.statIcon} aria-hidden />
            <div className={styles.statBody}>
              <span className={styles.statLabel}>目标进度</span>
              <span className={styles.statValue}>{dashboard.progress.progressPercent}%</span>
              <span className={styles.statSub}>
                {dashboard.progress.targetWords > 0
                  ? `剩余 ${fmtNum(dashboard.progress.remainingWords)} 字`
                  : '目标未设置'}
              </span>
            </div>
          </div>
        </div>
      )}

      <div className={styles.toolbar}>
        <span className={styles.cardMeta}>
          {listLoading
            ? '正在读取最近项目…'
            : `${projects!.length} 个最近项目`}
        </span>
        <button type="button" className={styles.ghostBtn} onClick={() => void handleOpenFromDisk()}>
          <FolderOpen size={16} aria-hidden />
          从磁盘打开…
        </button>
        <button
          type="button"
          className={styles.primaryBtn}
          onClick={() => {
            setCreateError(null)
            setCreateName('')
            setCreateParentDir('')
            setCreateOpen(true)
          }}
        >
          <BookPlus size={16} aria-hidden />
          新建项目
        </button>
      </div>

      {listError !== null && (
        <p className={styles.errorText}>最近项目读取失败：{listError}</p>
      )}
      {actionError !== null && (
        <p className={`${styles.errorText} ${styles.actionError}`}>{actionError}</p>
      )}

      {/* 空态：无任何项目时渲染引导（沿用空态风格，禁止假数据） */}
      {showEmpty && (
        <div className={styles.empty}>
          <BookPlus size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>开始你的创作之旅</div>
          <span>还没有任何项目，点击右上角"新建项目"建立第一个小说工程。</span>
        </div>
      )}

      {/* 项目卡片网格：名称 / 路径 / 最近打开 / 可用态 */}
      {!listLoading && projects!.length > 0 && (
        <div className={styles.grid}>
          {projects!.map((item) => (
            <div
              key={item.dbPath}
              className={`${styles.card} ${!item.exists ? styles.cardMissing : styles.cardClickable}`}
              onClick={
                item.exists && openingPath === null
                  ? () => void handleOpen(item)
                  : undefined
              }
              title={item.exists ? '单击卡片打开项目' : undefined}
            >
              <span className={styles.cardName}>{item.name}</span>
              <span className={styles.cardPath} title={item.dbPath}>
                {item.dbPath}
              </span>
              <span className={styles.cardMeta}>
                最近打开：{formatTime(item.lastOpenedUtc)}
              </span>
              {!item.exists && <span className={styles.missingBadge}>文件缺失</span>}
              <div className={styles.cardActions}>
                <button
                  type="button"
                  className={styles.ghostBtn}
                  disabled={!item.exists || openingPath !== null}
                  onClick={(e) => {
                    e.stopPropagation() // 阻断卡片级 onClick（P2-4：按钮点击不重复触发整卡打开）
                    void handleOpen(item)
                  }}
                >
                  <FolderOpen size={14} aria-hidden />
                  {openingPath === item.dbPath ? '打开中…' : '打开项目'}
                </button>
                <button
                  type="button"
                  className={styles.ghostBtn}
                  disabled={!item.exists}
                  onClick={(e) => {
                    e.stopPropagation()
                    setExportTarget(item)
                    setExportFormat('txt-split')
                    setExportOutDir(null)
                    setExportOk(null)
                    setExportError(null)
                  }}
                >
                  <Download size={14} aria-hidden />
                  导出
                </button>
                {!item.exists && (
                  <button
                    type="button"
                    className={styles.ghostBtn}
                    onClick={(e) => {
                      e.stopPropagation()
                      void handleRemoveRecent(item)
                    }}
                  >
                    移除条目
                  </button>
                )}
                <button
                  type="button"
                  className={`${styles.ghostBtn} ${styles.dangerBtn}`}
                  onClick={(e) => {
                    e.stopPropagation()
                    setDeleteError(null)
                    setDeleteConfirmText('')
                    setDeleteTarget(item)
                  }}
                >
                  <Trash2 size={14} aria-hidden />
                  删除
                </button>
              </div>
            </div>
          ))}
        </div>
      )}

      {/* 新建项目弹窗 */}
      {createOpen && (
        <div className={styles.overlay}>
          <div className={styles.modal}>
            <h2 className={styles.modalTitle}>新建项目</h2>
            <p className={styles.modalText}>
              项目库将创建在你选择的位置（可自选磁盘）；不选择时使用默认数据目录。
            </p>
            <div className={styles.field}>
              <label className={styles.fieldLabel} htmlFor="wb-create-name">
                项目名（用作目录/文件名，非法字符将被拒绝）
              </label>
              <input
                id="wb-create-name"
                className={styles.input}
                value={createName}
                autoFocus
                onChange={(e) => setCreateName(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && !e.nativeEvent.isComposing) void handleCreate()
                }}
                placeholder="例如：长夜余火"
              />
              {/* 宿主返回的重名/非法字符等错误话术 */}
              {createError !== null && <span className={styles.errorText}>{createError}</span>}
            </div>
            <div className={styles.field}>
              <label className={styles.fieldLabel}>保存位置（可自选磁盘；留空 = 默认位置）</label>
              <div className={styles.locationRow}>
                <input
                  className={styles.input}
                  value={createParentDir}
                  readOnly
                  placeholder="默认：软件数据目录\\projects"
                />
                <button type="button" className={styles.ghostBtn} onClick={() => void browseCreateDir()}>
                  <FolderOpen size={14} aria-hidden />
                  浏览…
                </button>
                {createParentDir.trim() !== '' && (
                  <button type="button" className={styles.ghostBtn} onClick={() => setCreateParentDir('')}>
                    恢复默认
                  </button>
                )}
              </div>
              <span className={styles.modalText}>
                将创建：{createParentDir.trim() === '' ? '默认位置' : createParentDir.trim()}\
                {createName.trim() === '' ? '项目名' : createName.trim()}\
              </span>
            </div>
            {creating && <p className={styles.loadingHint}>正在创建项目…</p>}
            <div className={styles.modalActions}>
              <button
                type="button"
                className={styles.ghostBtn}
                disabled={creating}
                onClick={() => setCreateOpen(false)}
              >
                <X size={14} aria-hidden />
                取消
              </button>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={creating || createName.trim() === ''}
                onClick={() => void handleCreate()}
              >
                创建
              </button>
            </div>
          </div>
        </div>
      )}

      {/* v1.0.14 导出弹窗：格式选择 + 输出位置（默认 文档/茶间导出） */}
      {exportTarget !== null && (
        <div className={styles.overlay}>
          <div className={styles.modal}>
            <h2 className={styles.modalTitle}>导出项目：{exportTarget.name}</h2>
            <p className={styles.modalText}>
              导出为可读文本（UTF-8，TXT 分卷分章 = 每卷一个文件夹、每章一个文件，另附全文合并文件）。
            </p>
            <div className={styles.field}>
              <span className={styles.fieldLabel}>导出格式</span>
              <div className={styles.radioRow}>
                <label className={styles.radioOption}>
                  <input
                    type="radio"
                    name="wb-export-format"
                    checked={exportFormat === 'txt-split'}
                    onChange={() => setExportFormat('txt-split')}
                  />
                  TXT · 分卷分章
                </label>
                <label className={styles.radioOption}>
                  <input
                    type="radio"
                    name="wb-export-format"
                    checked={exportFormat === 'txt-single'}
                    onChange={() => setExportFormat('txt-single')}
                  />
                  TXT · 单文件
                </label>
                <label className={styles.radioOption}>
                  <input
                    type="radio"
                    name="wb-export-format"
                    checked={exportFormat === 'markdown'}
                    onChange={() => setExportFormat('markdown')}
                  />
                  Markdown · 单文件
                </label>
              </div>
            </div>
            <div className={styles.field}>
              <span className={styles.fieldLabel}>输出位置</span>
              <div className={styles.dirRow}>
                <span className={styles.dirText}>
                  {exportOutDir ?? '默认：文档/茶间导出（可另行选择文件夹）'}
                </span>
                <button type="button" className={styles.ghostBtn} onClick={() => void handlePickExportDir()}>
                  选择文件夹
                </button>
              </div>
            </div>
            {exportOk !== null && <span className={styles.okText}>{exportOk}</span>}
            {exportError !== null && <span className={styles.errorText}>{exportError}</span>}
            <div className={styles.modalActions}>
              <button
                type="button"
                className={styles.ghostBtn}
                disabled={exportBusy}
                onClick={() => setExportTarget(null)}
              >
                关闭
              </button>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={exportBusy}
                onClick={() => void handleExport()}
              >
                {exportBusy ? '导出中…' : '开始导出'}
              </button>
            </div>
          </div>
        </div>
      )}

      {/* 删除项目确认弹窗：必须输入项目名（对齐 Architecture/06 危险操作矩阵） */}
      {deleteTarget !== null && (
        <div className={styles.overlay}>
          <div className={styles.modal}>
            <h2 className={styles.modalTitle}>删除项目</h2>
            <p className={styles.modalText}>
              将永久删除该项目的库文件与 attachments/、backups/ 目录，不可恢复。
            </p>
            <p className={styles.modalText}>项目路径：{deleteTarget.dbPath}</p>
            <div className={styles.field}>
              <label className={styles.fieldLabel} htmlFor="wb-delete-confirm">
                请输入项目名「{deleteTarget.name}」以确认删除
              </label>
              <input
                id="wb-delete-confirm"
                className={styles.input}
                value={deleteConfirmText}
                autoFocus
                onChange={(e) => setDeleteConfirmText(e.target.value)}
                placeholder={deleteTarget.name}
              />
              {deleteError !== null && <span className={styles.errorText}>{deleteError}</span>}
            </div>
            <div className={styles.modalActions}>
              <button
                type="button"
                className={styles.ghostBtn}
                disabled={deleting}
                onClick={() => setDeleteTarget(null)}
              >
                取消
              </button>
              <button
                type="button"
                className={`${styles.primaryBtn} ${styles.dangerBtn}`}
                disabled={deleting || deleteConfirmText !== deleteTarget.name}
                style={deleteConfirmText === deleteTarget.name ? { background: 'var(--color-error)' } : undefined}
                onClick={() => void handleDelete()}
              >
                {deleting ? '删除中…' : '永久删除'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
