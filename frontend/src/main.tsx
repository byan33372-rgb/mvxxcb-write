import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
// 样式引入顺序：设计令牌 → 全局样式（保证覆盖关系）
import '@/styles/tokens.css'
import '@/styles/global.css'
import App from './App.tsx'
import { initBridgeEvents } from '@/store/appStore'
import { applySavedTheme } from '@/modules/settings/theme'

// 应用启动接线：
// 1) Bridge 宿主事件 → zustand 全局分发（autosave.status / workspace.status 等，见 bridge/events.ts）
initBridgeEvents()
// 2) 主题启动引导：渲染前应用上次保存的主题类（避免浅色闪屏），来源优先级见 settings/theme.ts
applySavedTheme()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)

/**
 * 致命错误兜底（批次 5）：React 渲染期异常会留下整页空白，用户无从判断。
 * 捕获未处理异常/拒绝，在页面顶部固定展示错误文本（同时写 console），
 * 让问题在实机截图/日志中可见，而不是"白屏无解释"。
 */
function showFatal(message: string): void {
  const id = 'mojing-fatal-overlay'
  let el = document.getElementById(id)
  if (!el) {
    el = document.createElement('div')
    el.id = id
    el.style.cssText =
      'position:fixed;left:0;right:0;top:0;z-index:99999;padding:12px 16px;' +
      'background:var(--color-warning, #B77C60);color:#fff;font:13px/1.6 "Microsoft YaHei",sans-serif;white-space:pre-wrap;'
    document.body.appendChild(el)
  }
  el.textContent = `界面发生错误：${message}\n请截图反馈；数据未受影响。`
}
window.addEventListener('error', (e) => showFatal(e.message))
window.addEventListener('unhandledrejection', (e) =>
  showFatal(e.reason instanceof Error ? e.reason.message : String(e.reason)),
)
