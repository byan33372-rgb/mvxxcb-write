/**
 * 顶栏（对照参考图 1/3）
 * 左：羽毛笔 Logo + 项目切换下拉 ｜ 中：全局搜索框（点击跳全局搜索）
 * 右：数据管理/设置
 *
 * 【v0.6.4】项目切换器接通 Bridge（此前是空按钮，仅展示项目名不可点）：
 * 点击展开最近项目列表（Project.GetRecent），选择后 Project.Open 切换并落到工作台；
 * 当前项目打勾、缺失文件禁用、支持点击外部/Esc 关闭；错误内联展示。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import {
  Minus,
  X,
  Square,  Check,
  ChevronDown,
  Database,
  FolderOpen,
  Loader2,
  Search,
  Settings,

} from 'lucide-react'
import { Link, useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { bridge } from '@/bridge'
import type { RecentProjectDto } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import { formatShortcut } from '@/lib/shortcut'
import styles from './TopBar.module.css'

export function TopBar() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const winCtl = (action: 'minimize' | 'maximize-toggle' | 'close') => {
    void bridge.call(action === 'minimize' ? 'App.WindowMinimize' : action === 'maximize-toggle' ? 'App.WindowMaximizeToggle' : 'App.WindowClose').catch(() => undefined)
  }
  // v1.0.12 rev2：顶栏拖拽双层机制。
  //  主层（CSS app-region: drag，TopBar.module.css）→ WebView2 转发 HTCAPTION 原生移动循环，
  //  不依赖 React 状态（logo 点实测原生 1:1 跟随）。
  //  备层（本 JS 流）：承接 no-drag 区（搜索框）的拖拽。
  //  【关键教训 rev1 实证】move/up 挂 header 时，begin 发出后窗口尚未移动，光标一旦移出顶栏
  //  （落到页面内容）pointermove 便不再到达 header，拖拽流即死（扫描：0 条 MoveTo）。
  //  rev2 改挂 window 级监听：与光标停留位置无关；begin 后立即补发首条 MoveTo 让窗口马上跟手。
  //  位移阈值 4px 才起拖（保点击），起拖后吞掉后续 click（拖搜索框不再误跳全局搜索页）。
  const dragState = useRef({ active: false, began: false, startX: 0, startY: 0, suppressClick: false })
  const onHeaderPointerDown = (e: React.PointerEvent<HTMLHeadingElement>) => {
    if (e.button !== 0) return
    const el = e.target as HTMLElement
    if (el.closest('button, input, a, kbd, [data-nodrag]')) return
    const st = dragState.current
    st.active = true
    st.began = false
    st.startX = e.screenX
    st.startY = e.screenY
    st.suppressClick = false
    void bridge.call('App.DebugLog', { text: `pd tag=${el.tagName} sx=${e.screenX} sy=${e.screenY}` }).catch(() => undefined)
    let moveCount = 0
    const onMove = (ev: PointerEvent) => {
      if (moveCount < 4) void bridge.call('App.DebugLog', { text: `mv#${moveCount} active=${st.active} began=${st.began} sx=${ev.screenX} sy=${ev.screenY}` }).catch(() => undefined)
      moveCount++
      if (!st.active) return
      const dx = ev.screenX - st.startX
      const dy = ev.screenY - st.startY
      if (!st.began) {
        if (Math.abs(dx) + Math.abs(dy) < 4) return // 阈值内：仍是点击候选
        st.began = true
        st.suppressClick = true
        void bridge.call('App.WindowDragBegin', { x: ev.screenX, y: ev.screenY }).catch(() => undefined)
      }
      void bridge.call('App.WindowDragMoveTo', { x: ev.screenX, y: ev.screenY }).catch(() => undefined)
    }
    const onUp = (ev: Event) => {
      void bridge.call('App.DebugLog', { text: `up type=${ev.type} began=${st.began} moves=${moveCount}` }).catch(() => undefined)
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', onUp)
      window.removeEventListener('pointercancel', onUp)
      if (!st.active) return
      st.active = false
      if (st.began) void bridge.call('App.WindowDragEnd').catch(() => undefined)
    }
    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', onUp)
    window.addEventListener('pointercancel', onUp)
  }
  // v1.0.13：顶边/上角 resize 流（与 ResizeZones 同管道：begin + window 级 move/up）
  const beginResize = (edge: string) => (e: React.PointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return
    e.preventDefault()
    e.stopPropagation()
    void bridge.call('App.WindowResizeBegin', { edge, x: e.screenX, y: e.screenY }).catch(() => undefined)
    const onMove = (ev: PointerEvent) => {
      void bridge.call('App.WindowResizeMoveTo', { x: ev.screenX, y: ev.screenY }).catch(() => undefined)
    }
    const onUp = () => {
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', onUp)
      window.removeEventListener('pointercancel', onUp)
      void bridge.call('App.WindowResizeEnd').catch(() => undefined)
    }
    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', onUp)
    window.addEventListener('pointercancel', onUp)
  }
  const onHeaderClickCapture = (e: React.MouseEvent<HTMLHeadingElement>) => {
    // 起拖后的合成 click 一律吞掉：搜索框「拖得住、点得动」两不误
    if (dragState.current.suppressClick) {
      dragState.current.suppressClick = false
      e.preventDefault()
      e.stopPropagation()
    }
  }
  const onHeaderDoubleClick = (e: React.MouseEvent<HTMLHeadingElement>) => {
    const el = e.target as HTMLElement
    if (el.closest('button, input, a, kbd, [data-nodrag]')) return
    void bridge.call('App.WindowMaximizeToggle').catch(() => undefined)
  }
  const projectName = useAppStore((s) => s.status.projectName)
  const projectDbPath = useAppStore((s) => s.projectDbPath)
  const applyWorkspaceStatus = useAppStore((s) => s.applyWorkspaceStatus)
  const setProjectDbPath = useAppStore((s) => s.setProjectDbPath)
  const shortcutLabel =
    formatShortcut(useAppStore((s) => s.globalSearchShortcut)) ?? 'Ctrl+Shift+F'

  /* ---- 项目切换下拉（v0.6.4：随时切换项目） ---- */
  const [menuOpen, setMenuOpen] = useState(false)
  const [projects, setProjects] = useState<RecentProjectDto[]>([])
  const [loading, setLoading] = useState(false)
  const [switching, setSwitching] = useState<string | null>(null)
  const [menuError, setMenuError] = useState<string | null>(null)
  const menuRootRef = useRef<HTMLDivElement | null>(null)

  /** 点击外部 / Esc 关闭下拉 */
  useEffect(() => {
    if (!menuOpen) return
    const onPointerDown = (e: MouseEvent) => {
      if (menuRootRef.current && !menuRootRef.current.contains(e.target as Node)) {
        setMenuOpen(false)
      }
    }
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setMenuOpen(false)
    }
    window.addEventListener('mousedown', onPointerDown)
    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('mousedown', onPointerDown)
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [menuOpen])

  /** 展开下拉：每次展开拉取最新最近项目（跨项目切换后列表/时间戳即时刷新） */
  const toggleMenu = useCallback(async () => {
    const next = !menuOpen
    setMenuOpen(next)
    if (!next) return
    setLoading(true)
    setMenuError(null)
    try {
      const list = await bridge.call('Project.GetRecent')
      setProjects(list ?? [])
    } catch (err) {
      setMenuError(err instanceof Error ? err.message : '读取最近项目失败')
    } finally {
      setLoading(false)
    }
  }, [menuOpen])

  /** 切换到目标项目：当前项仅收起；其余 Project.Open → 同步全局状态 → 落工作台 */
  const handleSwitch = useCallback(
    async (item: RecentProjectDto) => {
      if (switching !== null) return
      if (projectDbPath !== null && item.dbPath === projectDbPath) {
        setMenuOpen(false)
        return
      }
      if (!item.exists) {
        setMenuError(`「${item.name}」的库文件已缺失，无法打开。`)
        return
      }
      setSwitching(item.dbPath)
      setMenuError(null)
      try {
        await bridge.call('Project.Open', { dbPath: item.dbPath })
        // 清空上一项目的章/字数/进度残留，只保留新项目名（章节状态由写作台 Activate 重新装载）
        applyWorkspaceStatus({
          projectName: item.name,
          chapterTitle: null,
          wordCount: null,
          progressPercent: null,
        })
        setProjectDbPath(item.dbPath)
        setMenuOpen(false)
        navigateVT('/workbench')
      } catch (err) {
        setMenuError(`切换项目失败：${err instanceof Error ? err.message : '未知错误'}`)
      } finally {
        setSwitching(null)
      }
    },
    [applyWorkspaceStatus, navigate, projectDbPath, setProjectDbPath, switching],
  )

  return (
    <header
      className={styles.topbar}
      onPointerDown={onHeaderPointerDown}
      onClickCapture={onHeaderClickCapture}
      onDoubleClick={onHeaderDoubleClick}
    >
      {/* v1.0.13 零环缩放：顶边 6px + 上两角 12px 热区必须在 header 子树内（app-region no-drag 挖洞只对拖拽区内部生效）。
          data-nodrag：header 的拖拽流跳过这些条，避免缩放+拖动双触发。 */}
      <div className={styles.resizeTop} data-nodrag onPointerDown={beginResize('t')} />
      <div className={styles.resizeCornerTl} data-nodrag onPointerDown={beginResize('tl')} />
      <div className={styles.resizeCornerTr} data-nodrag onPointerDown={beginResize('tr')} />
      {/* 左侧：Logo + 项目切换下拉（v0.6.4：Project.GetRecent / Project.Open 接通） */}
      <div className={styles.left}>
        <img src="/butterfly-mark.png" alt="" className={styles.logo} />
        <span className={styles.appName}>茶间</span>
        <div className={styles.projectWrap} ref={menuRootRef}>
          <button
            type="button"
            className={styles.projectSwitch}
            onClick={() => void toggleMenu()}
            aria-haspopup="menu"
            aria-expanded={menuOpen}
            aria-label="切换项目"
          >
            {projectName ?? '未加载项目'}
            <ChevronDown size={14} aria-hidden />
          </button>

          {menuOpen && (
            <div className={styles.projectMenu} role="menu" aria-label="切换项目">
              <div className={styles.menuHeader}>最近项目</div>
              {loading && (
                <div className={styles.menuEmpty}>
                  <Loader2 size={14} className={styles.spin} aria-hidden /> 正在读取…
                </div>
              )}
              {!loading && projects.length === 0 && (
                <div className={styles.menuEmpty}>还没有最近项目</div>
              )}
              {!loading &&
                projects.map((item) => {
                  const isCurrent =
                    (projectDbPath !== null && item.dbPath === projectDbPath) ||
                    (projectDbPath === null && item.name === projectName)
                  const isBusy = switching === item.dbPath
                  return (
                    <button
                      key={item.dbPath}
                      type="button"
                      role="menuitem"
                      className={`${styles.menuItem} ${isCurrent ? styles.menuItemCurrent : ''}`}
                      disabled={isBusy || (!item.exists && !isCurrent)}
                      onClick={() => void handleSwitch(item)}
                      title={item.dbPath}
                    >
                      <FolderOpen size={14} aria-hidden className={styles.menuItemIcon} />
                      <span className={styles.menuItemText}>
                        <span className={styles.menuItemName}>{item.name}</span>
                        <span className={styles.menuItemMeta}>
                          {item.exists ? item.dbPath : '文件缺失（无法打开）'}
                        </span>
                      </span>
                      {isBusy ? (
                        <Loader2 size={14} className={styles.spin} aria-hidden />
                      ) : isCurrent ? (
                        <Check size={14} aria-hidden />
                      ) : null}
                    </button>
                  )
                })}
              {menuError !== null && <div className={styles.menuError}>{menuError}</div>}
              <div className={styles.menuFooter}>
                <button
                  type="button"
                  className={styles.menuFooterBtn}
                  onClick={() => {
                    setMenuOpen(false)
                    navigateVT('/workbench')
                  }}
                >
                  管理工作台（新建 / 删除项目）
                </button>
              </div>
            </div>
          )}
        </div>
      </div>

      {/* 中间：全局搜索入口（点击跳转全局搜索模块，与快捷键同效） */}
      <div
        className={styles.searchBox}
        onClick={() => navigateVT('/global-search')}
        title="打开全局搜索"
      >
        <Search size={16} aria-hidden />
        <span className={styles.searchPlaceholder}>
          搜索项目、章节、人物、设定…
        </span>
        <kbd className={styles.searchKbd}>{shortcutLabel}</kbd>
      </div>

      {/* 右侧：数据管理 / 软件设置 图标入口 */}
      <nav className={styles.right}>
        <Link to="/data-management" className={styles.iconLink}>
          <Database size={18} aria-hidden />
          <span>数据管理</span>
        </Link>
        <Link to="/settings" className={styles.iconLink}>
          <Settings size={18} aria-hidden />
          <span>设置</span>
        </Link>
      </nav>
      <div className={styles.winControls} data-nodrag>
        <button
          type="button"
          className={styles.winBtn}
          onClick={() => winCtl('minimize')}
          title="最小化"
          aria-label="最小化"
        >
          <Minus size={16} aria-hidden />
        </button>
        <button
          type="button"
          className={styles.winBtn}
          onClick={() => winCtl('maximize-toggle')}
          title="最大化 / 还原"
          aria-label="最大化或还原"
        >
          <Square size={13} aria-hidden />
        </button>
        <button
          type="button"
          className={`${styles.winBtn} ${styles.winBtnClose}`}
          onClick={() => winCtl('close')}
          title="关闭"
          aria-label="关闭"
        >
          <X size={16} aria-hidden />
        </button>
      </div>

      {/* 右侧：数据管理 / 软件设置 图标入口 */}
    </header>
  )
}