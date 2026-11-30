/**
 * 路由配置
 * 路由器选型说明：使用 HashRouter——WebView2 以本地文件/虚拟主机方式加载
 * dist 时，HashRouter 不依赖服务端路径重写，刷新与深链始终安全。
 *
 * 【批次 5：混合路由闭环】
 *   HostRouteSync 监听前端路由变化 → 调 Bridge "App.Navigate" → 宿主切 Visibility：
 *   /writing-desk 显示 WPF 原生写作台层，其余页面显示 WebView2 React 层。
 *   宿主原生层「返回工作台」按钮经事件 app.navigate 反向驱动本路由，两端互不回声（宿主对同路由幂等）。
 */
import { useEffect } from 'react'
import { HashRouter, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { bridge, BRIDGE_EVENTS } from '@/bridge'
import type { AppNavigatePayload } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import {
  GLOBAL_SEARCH_SHORTCUT_KEY,
  matchesShortcut,
  normalizeShortcutOrDefault,
  parseShortcut,
} from '@/lib/shortcut'
import { AppLayout } from '@/components/layout/AppLayout'
import { ResizeZones } from '@/components/layout/ResizeZones'
import { WorkbenchPage } from '@/modules/workbench/WorkbenchPage'
import { WritingDeskPage } from '@/modules/writing-desk/WritingDeskPage'
import { AnnotationsPage } from '@/modules/annotations/AnnotationsPage'
import { MaterialsPage } from '@/modules/materials/MaterialsPage'
import { WorldbuildingPage } from '@/modules/worldbuilding/WorldbuildingPage'
import { RelationGraphPage } from '@/modules/relation-graph/RelationGraphPage'
import { TimelinePage } from '@/modules/timeline/TimelinePage'
import { PlotPlanningPage } from '@/modules/plot-planning/PlotPlanningPage'
import { StatisticsPage } from '@/modules/statistics/StatisticsPage'
import { GlobalSearchPage } from '@/modules/global-search/GlobalSearchPage'
import { DataManagementPage } from '@/modules/data-management/DataManagementPage'
import { SettingsPage } from '@/modules/settings/SettingsPage'

/**
 * 前端路由 → 宿主层同步器（渲染 null）。
 * 词条详情 /worldbuilding/:id 归一为 /worldbuilding（宿主只认一级路由）并附带 entryId——
 * 宿主内存态记录当前选中词条（v0.6.3 P2-1，未来原生设定库页恢复选中用）；
 * 路由根 / 归一为 /workbench（宿主白名单等价项）。
 * 宿主不可用（浏览器 Mock / dist 单独打开）时静默失败，不影响页面自身路由。
 */
function HostRouteSync() {
  const location = useLocation()
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const globalSearchShortcut = useAppStore((s) => s.globalSearchShortcut)
  const setGlobalSearchShortcut = useAppStore((s) => s.setGlobalSearchShortcut)

  /* 启动装载全局搜索快捷键（v0.6.3 P2-2：数据根 settings.json 全局键；宿主不可用回退默认值） */
  useEffect(() => {
    let alive = true
    void (async () => {
      try {
        const value = await bridge.call('App.GetGlobalSetting', {
          key: GLOBAL_SEARCH_SHORTCUT_KEY,
        })
        if (alive && typeof value === 'string' && value !== '') {
          setGlobalSearchShortcut(normalizeShortcutOrDefault(value))
        }
      } catch {
        /* Mock/非宿主环境：保持默认组合 */
      }
    })()
    return () => {
      alive = false
    }
  }, [setGlobalSearchShortcut])

  /* 前端路由 → 宿主切层 */
  useEffect(() => {
    const pathname = location.pathname
    const page = pathname.startsWith('/worldbuilding/')
      ? '/worldbuilding'
      : pathname === '/'
        ? '/workbench'
        : pathname
    // P2-1：/worldbuilding/:id 深链把词条 id 一并交给宿主（宿主记录选中态；Mock 下静默）
    const entryMatch = /^\/worldbuilding\/(\d+)$/.exec(pathname)
    void bridge
      .call('App.Navigate', {
        page,
        ...(entryMatch !== null ? { entryId: Number(entryMatch[1]) } : {}),
      })
      .catch(() => {
        /* Mock/非宿主环境：忽略（React 路由本身已生效） */
      })
  }, [location.pathname])

  /* 宿主 → 前端路由（批次 5：WPF 原生层「返回工作台」按钮经 app.navigate 事件驱动） */
  useEffect(
    () =>
      bridge.subscribe<AppNavigatePayload>(BRIDGE_EVENTS.appNavigate, (payload) => {
        if (payload?.page) {
          navigateVT(payload.page)
        }
      }),
    [navigate],
  )

  /* 全局快捷键 → 全局搜索（批次 6，v0.6.2；v0.6.3 P2-2 支持自定义组合）：
     组合串与 WPF 宿主层同源（数据根 settings.json 全局键 ui.globalSearchShortcut），
     两层各挂一份绑定：React 层（WebView2 焦点）由此处 window keydown 处理；
     WPF 原生层（写作台焦点）由 HostWindow 输入预处理处理。 */
  useEffect(() => {
    const combo = parseShortcut(globalSearchShortcut)
    if (combo === null) return
    const onKeyDown = (e: KeyboardEvent) => {
      if (matchesShortcut(e, combo)) {
        e.preventDefault()
        navigateVT('/global-search')
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [globalSearchShortcut, navigate])

  return null
}

/**
 * 等比例缩放：窗口最大化/加宽时，全部按钮、字体、内容按视口宽度等比放大（基准 1280，上限 1.5 倍）。
 * 关键补偿：zoom 会把 body 的渲染高度放大 f 倍，而 html/body/#root 均为 height:100%（按视口解析），
 * 若不同步补偿，shell 会垂直溢出 f-1 倍，底部状态栏被顶出窗口外——
 * 故同步设置 body 高度 = calc(100% / f)，渲染后恰好占满视口。
 */
/* UiScale（最大化等比放大，墨境 v0.7.7 引入）在茶间停用：
   用户偏好 ZCode 式自然密度——最大化时控件保持 100% 原生大小，布局自然流动，
   不做整体 zoom 放大。保留于 git 历史（墨境仓库同款实现），需要时可回取。 */


export default function App() {
  return (
    <>
      {/* v1.0.13 零环：不可见的窗口边缘缩放热区（固定顶层，任何页面/弹层之上） */}
      <ResizeZones />
      <HashRouter>
        <HostRouteSync />
      <Routes>
        {/* 布局壳：顶栏 + 左侧导航 + 路由出口 + 状态栏 */}
        <Route element={<AppLayout />}>
          <Route path="/" element={<WorkbenchPage />} />
          {/* 宿主路由别名（批次 5）：App.Navigate 用 /workbench 表示工作台，前端补同页路由防空白 */}
          <Route path="/workbench" element={<WorkbenchPage />} />
          <Route path="/writing-desk" element={<WritingDeskPage />} />
          <Route path="/annotations" element={<AnnotationsPage />} />
          <Route path="/materials" element={<MaterialsPage />} />
          <Route path="/worldbuilding" element={<WorldbuildingPage />} />
          {/* 批次 4：词条详情路径路由正式启用（页面内仍兼容旧版 ?entryId= 查询深链） */}
          <Route path="/worldbuilding/:id" element={<WorldbuildingPage />} />
          <Route path="/relation-graph" element={<RelationGraphPage />} />
          <Route path="/timeline" element={<TimelinePage />} />
          <Route path="/plot-planning" element={<PlotPlanningPage />} />
          <Route path="/statistics" element={<StatisticsPage />} />
          <Route path="/global-search" element={<GlobalSearchPage />} />
          <Route path="/data-management" element={<DataManagementPage />} />
          <Route path="/settings" element={<SettingsPage />} />
        </Route>
      </Routes>
      </HashRouter>
    </>
  )
}
