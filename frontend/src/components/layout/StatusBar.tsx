/**
 * 底部状态栏（对照参考图 1/3）
 * 左：当前项目 | 当前章节 | 字数；中：自动保存状态 | 光标位置；右：写作进度条。
 * 数据来自 zustand store（由 Bridge 的 workspace.status 填充）。
 */
import { CheckCircle2, CircleDashed, LoaderCircle, XCircle } from 'lucide-react'
import { useAppStore } from '@/store/appStore'
import { bridge } from '@/bridge'
import styles from './StatusBar.module.css'

/** 未加载数据时的占位符 */
function orDash(value: string | number | null): string {
  return value === null || value === '' ? '—' : String(value)
}

/** 自动保存状态 → 图标与文案 */
function AutosaveIndicator({
  state,
  time,
}: {
  state: 'saved' | 'saving' | 'error' | 'none'
  time: string | null
}) {
  switch (state) {
    case 'saved':
      return (
        <span className={styles.autosave}>
          <CheckCircle2 size={14} color="var(--color-success)" aria-hidden />
          已自动保存 {time ?? ''}
        </span>
      )
    case 'saving':
      return (
        <span className={styles.autosave}>
          <LoaderCircle size={14} color="var(--color-accent)" aria-hidden />
          保存中…
        </span>
      )
    case 'error':
      return (
        <span className={styles.autosave}>
          <XCircle size={14} color="var(--color-error)" aria-hidden />
          保存失败
        </span>
      )
    default:
      return (
        <span className={styles.autosave}>
          <CircleDashed size={14} aria-hidden />
          未加载
        </span>
      )
  }
}

export function StatusBar() {
  const status = useAppStore((s) => s.status)
  return (
    <footer className={styles.statusbar}>
      <div className={styles.left}>
        <span>当前项目：{orDash(status.projectName)}</span>
        <span className={styles.sep} aria-hidden>|</span>
        <span>当前章节：{orDash(status.chapterTitle)}</span>
        <span className={styles.sep} aria-hidden>|</span>
        <span>字数：{orDash(status.wordCount)}</span>
      </div>

      <div className={styles.middle}>
        <AutosaveIndicator
          state={status.autosave}
          time={status.autosaveTime}
        />
        <span className={styles.sep} aria-hidden>|</span>
        <span>
          光标 {orDash(status.cursorLine)} : {orDash(status.cursorColumn)}
        </span>
        {/* Mock 模式提示：Bridge 未接入时如实告知 */}
        {!bridge.isHostAvailable && (
          <span className={styles.mockBadge}>Mock 模式</span>
        )}
      </div>

      <div className={styles.right}>
        <span>写作进度 {orDash(status.progressPercent)}%</span>
        {/* 进度条：null 时轨道置灰表示未加载 */}
        <div
          className={`${styles.progressTrack} ${
            status.progressPercent === null ? styles.progressEmpty : ''
          }`}
        >
          <div
            className={styles.progressFill}
            style={{ width: `${status.progressPercent ?? 0}%` }}
          />
        </div>
      </div>
    </footer>
  )
}
