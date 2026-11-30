/**
 * 设定库模块共享 UI 小件（列表页与词条详情页共用）
 *
 * - errText：MojingException 话术由宿主原样下发（中文），此处仅对 UnknownMethod 码追加
 *   "接口不在 C# Bridge 白名单"标注（批次 4 已完成 87/87 对齐，此分支仅作白名单回退时的防御）；
 * - useToasts：页内轻提示（自动消失，模块自治不引第三方弹层）；
 * - ModalShell：弹窗壳（遮罩 + ESC 关闭 + 点击遮罩关闭）。
 */
import { useCallback, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { X } from 'lucide-react'
import styles from './WorldbuildingPage.module.css'

/** 统一错误话术（不向用户暴露桥接/白名单等实现细节） */
export function errText(err: unknown): string {
  const e = err as Error & { code?: string }
  if (e instanceof Error) {
    return e.code === 'UnknownMethod' ? '该功能暂不可用，请更新到最新版本后再试。' : e.message
  }
  return '操作失败：未知错误'
}

/** 轻提示条目 */
export interface ToastItem {
  id: number
  kind: 'ok' | 'warn' | 'err'
  text: string
}

/** 页内 Toast 状态钩子（toast(text, kind) 入队，4.2s 自动出队） */
export function useToasts() {
  const [toasts, setToasts] = useState<ToastItem[]>([])
  const seq = useRef(0)
  const toast = useCallback((text: string, kind: ToastItem['kind'] = 'ok') => {
    const id = ++seq.current
    setToasts((prev) => [...prev.slice(-3), { id, kind, text }])
    setTimeout(() => setToasts((prev) => prev.filter((t) => t.id !== id)), 4200)
  }, [])
  return { toasts, toast }
}

/** Toast 渲染容器（fixed 右下） */
export function ToastWrap({ toasts }: { toasts: ToastItem[] }) {
  return (
    <div className={styles.toastWrap}>
      {toasts.map((t) => (
        <div key={t.id} className={`${styles.toast} ${styles['toast_' + t.kind]}`}>
          {t.text}
        </div>
      ))}
    </div>
  )
}

/** 弹窗壳：遮罩点击 / ESC 关闭；标题 + 关闭按钮 + children 内容区 */
export function ModalShell({
  title,
  onClose,
  children,
  width,
}: {
  title: string
  onClose: () => void
  children: ReactNode
  width?: number
}) {
  return (
    <div className={styles.mask} onClick={onClose} role="presentation">
      <div
        className={styles.modal}
        style={width !== undefined ? { width: `min(${width}px, calc(100vw - 32px))` } : undefined}
        role="dialog"
        aria-modal="true"
        aria-label={title}
        onClick={(e) => e.stopPropagation()}
        onKeyDown={(e) => {
          if (e.key === 'Escape') onClose()
        }}
      >
        <div className={styles.modalHead}>
          <h3>{title}</h3>
          <button type="button" className={styles.iconBtn} onClick={onClose} title="关闭">
            <X size={15} aria-hidden />
          </button>
        </div>
        {children}
      </div>
    </div>
  )
}
