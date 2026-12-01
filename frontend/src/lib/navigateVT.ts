/**
 * navigateVT — 带 View Transitions 的编程式路由跳转（v0.7.18）。
 *
 * 依据：modern-web-guidance 技能指南 `same-document-transitions`（Same Document Transitions API）。
 *
 * 为什么手动包装：应用使用声明式 <HashRouter>（非 data router），react-router v7 的
 * `viewTransition` prop 在该模式下被静默忽略（`router.window` 仅由 `react-router/dom`
 * 的 RouterProvider 设置）。因此自行调用 `document.startViewTransition`，并在回调内用
 * `ReactDOM.flushSync` 强制同步渲染——否则快照在 React 过渡提交前拍下，动画退化为无变化。
 *
 * WebView2（Chromium-only）恒支持 View Transitions；不支持的环境直接退化为普通跳转。
 * prefers-reduced-motion 的关闭已在 global.css 以伪元素 animation:none 落实（指南 MANDATORY）。
 */
import { flushSync } from 'react-dom'

type NavigateFn = (to: string) => void

export function makeNavigateVT(navigate: NavigateFn) {
  return function navigateVT(to: string) {
    const doc = document as Document & {
      startViewTransition?: (cb: () => void) => unknown
    }
    if (typeof doc.startViewTransition !== 'function') {
      navigate(to)
      return
    }
    doc.startViewTransition(() => {
      flushSync(() => navigate(to))
    })
  }
}
