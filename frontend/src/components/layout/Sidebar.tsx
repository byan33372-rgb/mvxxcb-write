/**
 * 左侧导航（对照参考图 1/3）
 * 墨绿底 (#3D5A47)，上部 9 个一级模块导航，下部 3 个工具入口。
 * 折叠时只显示图标。
 *
 * 【批次 4 修复】补登「关系图」入口：/relation-graph 路由与页面早已就绪（批次 3），
 * 但侧栏漏登记导致用户无入口可达；同时统计页原与剧情规划共用 BarChart3 图标，
 * 改为 TrendingUp 以示区分。
 */
import {
  BarChart3,
  BookOpen,
  ClipboardList,
  FolderKanban,
  LayoutDashboard,
  Network,
  PenLine,
  Search,
  Settings,
  Timer,
  TrendingUp,
  Waypoints,
} from 'lucide-react'
import { NavLink, useLocation, useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { useAppStore } from '@/store/appStore'
import styles from './Sidebar.module.css'

/** 一级导航：9 个创作模块（aliases = 同一页面在宿主路由表中的别名，选中态需一并命中） */
const PRIMARY_NAV = [
  { to: '/', label: '工作台', icon: LayoutDashboard, end: true, aliases: ['/workbench'] },
  { to: '/writing-desk', label: '写作台', icon: PenLine },
  { to: '/annotations', label: '批注', icon: ClipboardList },
  { to: '/materials', label: '素材参考', icon: BookOpen },
  { to: '/worldbuilding', label: '设定库', icon: Network },
  { to: '/relation-graph', label: '关系图', icon: Waypoints },
  { to: '/timeline', label: '时间线', icon: Timer },
  { to: '/plot-planning', label: '剧情规划', icon: BarChart3 },
  { to: '/statistics', label: '统计与进度', icon: TrendingUp },
]

/** 底部工具导航：3 个（数据管理 = 备份/恢复/完整性检查页；与页面标题及顶栏入口同名） */
const BOTTOM_NAV = [
  { to: '/data-management', label: '数据管理', icon: FolderKanban },
  { to: '/global-search', label: '全局搜索', icon: Search },
  { to: '/settings', label: '软件设置', icon: Settings },
]

export function Sidebar() {
  const collapsed = useAppStore((s) => s.sidebarCollapsed)
  const { pathname } = useLocation()
  const navigateVT = makeNavigateVT(useNavigate())
  return (
    <aside
      className={`${styles.sidebar} ${collapsed ? styles.collapsed : ''}`}
    >
      <nav className={styles.primary}>
        {PRIMARY_NAV.map(({ to, label, icon: Icon, ...rest }) => (
          <NavLink
            key={to}
            to={to}
            onClick={(e) => {
              e.preventDefault()
              navigateVT(to)
            }}
            end={'end' in rest ? rest.end : false}
            className={({ isActive }) =>
              isActive ||
              ('aliases' in rest &&
                (rest.aliases as string[] | undefined)?.includes(pathname))
                ? `${styles.navItem} ${styles.active}`
                : styles.navItem
            }
            title={label}
          >
            <Icon size={18} aria-hidden />
            {!collapsed && <span>{label}</span>}
          </NavLink>
        ))}
      </nav>

      {/* 底部工具区：与一级导航之间用细分隔线隔开 */}
      <div className={styles.bottom}>
        {BOTTOM_NAV.map(({ to, label, icon: Icon }) => (
          <NavLink
            key={to}
            to={to}
            onClick={(e) => {
              e.preventDefault()
              navigateVT(to)
            }}
            className={({ isActive }) =>
              isActive
                ? `${styles.navItem} ${styles.active}`
                : styles.navItem
            }
            title={label}
          >
            <Icon size={18} aria-hidden />
            {!collapsed && <span>{label}</span>}
          </NavLink>
        ))}
      </div>
    </aside>
  )
}
