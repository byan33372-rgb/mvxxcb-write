/**
 * 窗口边缘缩放热区（v1.0.13 零环方案）。
 *
 * 背景：无边框窗口的边缘缩放传统上依赖 WPF 侧 7px 命中环，但环在加载/重载/配色切换时
 * 都是可见的框（任何取色都无法在所有状态下隐身）——已彻底移除。
 * 本组件在页面四周铺 8 个不可见热区（6px 边条 + 12px 角块，固定顶层 z-index），
 * pointerdown → 桥 App.WindowResizeBegin{edge,x,y} → window 级 pointermove 持续
 * App.WindowResizeMoveTo → WPF 按 DIP 增量改 Left/Top/Width/Height。
 * 与顶栏拖拽同一管道（已验证：window 级监听不依赖窗口跟手，零延迟快路径 0ms）。
 */
import { useRef } from 'react'
import { bridge } from '@/bridge'
import styles from './ResizeZones.module.css'

// 顶边与上两角由 TopBar 内部条负责（app-region no-drag 挖洞只对拖拽区内部生效），此处只管其余五向
const EDGES = [
  { edge: 'b', cls: 'zoneBottom' },
  { edge: 'l', cls: 'zoneLeft' },
  { edge: 'r', cls: 'zoneRight' },
  { edge: 'bl', cls: 'zoneBl' },
  { edge: 'br', cls: 'zoneBr' },
] as const

type EdgeName = (typeof EDGES)[number]['edge']

export function ResizeZones() {
  const state = useRef({ active: false })

  const beginResize = (edge: EdgeName) => (e: React.PointerEvent<HTMLDivElement>) => {
    if (e.button !== 0) return
    e.preventDefault()
    state.current.active = true
    void bridge.call('App.WindowResizeBegin', { edge, x: e.screenX, y: e.screenY }).catch(() => undefined)
    const onMove = (ev: PointerEvent) => {
      if (!state.current.active) return
      void bridge.call('App.WindowResizeMoveTo', { x: ev.screenX, y: ev.screenY }).catch(() => undefined)
    }
    const onUp = () => {
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', onUp)
      window.removeEventListener('pointercancel', onUp)
      if (!state.current.active) return
      state.current.active = false
      void bridge.call('App.WindowResizeEnd').catch(() => undefined)
    }
    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', onUp)
    window.addEventListener('pointercancel', onUp)
  }

  return (
    <>
      {EDGES.map(({ edge, cls }) => (
        <div key={edge} className={`${styles.zone} ${styles[cls]}`} onPointerDown={beginResize(edge)} aria-hidden />
      ))}
    </>
  )
}