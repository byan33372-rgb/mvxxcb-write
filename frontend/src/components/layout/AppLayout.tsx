/**
 * 应用布局壳：顶栏 / 左侧导航 / 中央路由出口 / 底部状态栏
 * 整体网格：上下两行（顶栏+状态栏），中间左右两列（导航+工作区）。
 * 滚动只发生在中央工作区内部（见 global.css 的 overflow: hidden）。
 *
 * 【批次 5：状态栏数据聚合】
 *   C# 尚未推送 workspace.status 事件，状态栏原先只有项目名（本地补偿），字数/进度恒为“—”。
 *   现由 useWorkspaceAggregate 在路由切换与项目变更时调用白名单方法 WritingStats.GetProgress，
 *   把全书字数与目标进度写入全局 store——不新增 Bridge 方法、不伪造事件；
 *   章节名/光标仍属写作台（WPF 原生层）自身状态，React 页不冒充。
 */
import { useEffect } from 'react'
import { Outlet, useLocation } from 'react-router-dom'
import { bridge } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import { Sidebar } from './Sidebar'
import { StatusBar } from './StatusBar'
import { TopBar } from './TopBar'
import styles from './AppLayout.module.css'

/** 状态栏聚合：项目已打开时拉取全书字数与写作进度（失败保持空态，不打扰页面） */
function useWorkspaceAggregate() {
  const location = useLocation()
  const projectName = useAppStore((s) => s.status.projectName)
  const applyWorkspaceStatus = useAppStore((s) => s.applyWorkspaceStatus)

  useEffect(() => {
    if (projectName === null) return
    let alive = true
    void (async () => {
      try {
        const progress = await bridge.call('WritingStats.GetProgress')
        if (!alive) return
        applyWorkspaceStatus({
          wordCount: progress.currentWords,
          progressPercent: progress.progressPercent,
        })
      } catch {
        // 未打开项目 / Mock 环境：保持占位，不弹错误
      }
    })()
    return () => {
      alive = false
    }
  }, [location.pathname, projectName, applyWorkspaceStatus])
}

export function AppLayout() {
  useWorkspaceAggregate()
  /* 路由过渡动画（v0.6.3）：以一级路径段为 key——切页时重放轻量淡入；
   * 参数变化（如 /worldbuilding/:id 换词条）不改 key，避免重挂载打断选中态。 */
  const location = useLocation()
  const routeKey = location.pathname.split('/')[1] || 'workbench'
  return (
    <div className={styles.shell}>
      <TopBar />
      <div className={styles.body}>
        <Sidebar />
        {/* 中央工作区：react-router 路由出口，各模块页在此渲染 */}
        <main className={styles.workspace}>
          <div key={routeKey} className="route-fade" style={{ height: '100%' }}>
            <Outlet />
          </div>
        </main>
      </div>
      <StatusBar />
    </div>
  )
}
