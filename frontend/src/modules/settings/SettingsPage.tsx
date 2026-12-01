/**
 * 软件设置页 —— 批次 2 真数据接入
 *
 * 数据来源：Preference.Get / Preference.Set（C# IPreferenceService 项目库内 KV，
 * 键名约定 <域>.<键>，见 bridge/methods.ts PREFERENCE_KEYS）。
 * - 编辑器四项：正文字体族 / 字号 / 行高 / 自动保存间隔（数值经字符串序列化存储，与库内 TEXT 一致）；
 * - 主题切换：ui.theme 键（light/dark），切 html 根节点 .theme-dark 类 + tokens.css 双套令牌，
 *   持久化双写（localStorage 兜底 + Preference.Set），见 ./theme.ts；
 * - 偏好读写失败（未打开项目 / Mock 模式）如实降级为本地态，UI 不报错。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import { Keyboard, Moon, RotateCcw, Sun } from 'lucide-react'
import { bridge, PREFERENCE_KEYS } from '@/bridge'
import { setTheme, loadThemeFromPreference, applyTheme } from './theme'
import type { ThemeName } from './theme'
import { useAppStore } from '@/store/appStore'
import {
  DEFAULT_GLOBAL_SEARCH_SHORTCUT,
  GLOBAL_SEARCH_SHORTCUT_KEY,
  formatShortcut,
} from '@/lib/shortcut'
import styles from './SettingsPage.module.css'

/** 正文字体族预设（值 = CSS font-family；与稿纸排版一致走宋体链） */
const FONT_FAMILY_PRESETS = [
  { label: '宋体（稿纸）', value: '"Source Han Serif SC", "Noto Serif SC", "思源宋体", serif' },
  { label: '黑体（界面）', value: '"Microsoft YaHei UI", "Microsoft YaHei", sans-serif' },
  { label: '楷体', value: '"KaiTi", "STKaiti", serif' },
] as const

/** 编辑器四项的本地状态类型 */
interface EditorPrefs {
  fontFamily: string
  fontSize: string
  lineHeight: string
  autosaveIntervalMs: string
}

/** 默认值（与 tokens.css 稿纸排版口径一致） */
const DEFAULT_PREFS: EditorPrefs = {
  fontFamily: FONT_FAMILY_PRESETS[0].value,
  fontSize: '18',
  lineHeight: '1.9',
  autosaveIntervalMs: '30000',
}

/** 字号合法区间（px） */
const FONT_SIZE_MIN = 14
const FONT_SIZE_MAX = 28
/** 行高合法区间 */
const LINE_HEIGHT_MIN = 1.5
const LINE_HEIGHT_MAX = 2.4
/** 自动保存间隔合法区间（毫秒） */
const AUTOSAVE_MIN = 5000
const AUTOSAVE_MAX = 300000

export function SettingsPage() {
  /* ---- 编辑器四项（编辑中的本地态；变更即写 Preference） ---- */
  const [prefs, setPrefs] = useState<EditorPrefs>(DEFAULT_PREFS)
  /* ---- 主题 ---- */
  const [theme, setThemeState] = useState<ThemeName>('light')
  /* ---- 偏好可用性提示（未打开项目时宿主返回业务错误） ---- */
  const [prefHint, setPrefHint] = useState<string | null>(null)
  /* ---- 已保存闪烁提示 ---- */
  const [savedFlash, setSavedFlash] = useState(false)
  const flashTimer = useRef<ReturnType<typeof setTimeout> | null>(null)

  /* ---- 全局搜索快捷键（v0.6.3 P2-2：数据根 settings.json 全局键，未打开项目同样可写） ---- */
  const setGlobalShortcutInStore = useAppStore((s) => s.setGlobalSearchShortcut)
  const [shortcutValue, setShortcutValue] = useState<string>(DEFAULT_GLOBAL_SEARCH_SHORTCUT)
  const [pendingShortcut, setPendingShortcut] = useState<string | null>(null)
  const [recording, setRecording] = useState(false)
  const [shortcutHint, setShortcutHint] = useState<string | null>(null)

  /** 初始装载：优先宿主偏好（ui.theme + 编辑器四项），键不存在回退本地默认值 */
  useEffect(() => {
    let cancelled = false
    async function load() {
      try {
        const keys = [
          PREFERENCE_KEYS.editorFontFamily,
          PREFERENCE_KEYS.editorFontSize,
          PREFERENCE_KEYS.editorLineHeight,
          PREFERENCE_KEYS.editorAutosaveIntervalMs,
          PREFERENCE_KEYS.uiTheme,
        ]
        const values = await Promise.all(
          keys.map((key) => bridge.call('Preference.Get', { key })),
        )
        if (cancelled) return
        setPrefs((prev) => ({
          fontFamily: values[0] ?? prev.fontFamily,
          fontSize: values[1] ?? prev.fontSize,
          lineHeight: values[2] ?? prev.lineHeight,
          autosaveIntervalMs: values[3] ?? prev.autosaveIntervalMs,
        }))
        // 主题：宿主偏好 → localStorage → 默认浅色（loadThemeFromPreference 失败返回 null）
        const hostTheme = await loadThemeFromPreference()
        if (cancelled) return
        const effective: ThemeName =
          hostTheme ??
          (localStorage.getItem('mojing.theme') === 'dark' ? 'dark' : 'light')
        setThemeState(effective)
        applyTheme(effective)
        setPrefHint(null)
      } catch (err) {
        if (!cancelled) {
          // 偏好读取失败（未打开项目 / Mock）：如实提示，UI 保留本地态可继续编辑
          setPrefHint(
            `偏好暂存不可用（${err instanceof Error ? err.message : '未知原因'}），设置将在本次会话内生效。`,
          )
        }
      }
    }
    void load()
    return () => {
      cancelled = true
    }
  }, [])

  /** 写入单项偏好并闪烁"已保存"提示 */
  const savePref = useCallback(async (key: string, value: string) => {
    try {
      await bridge.call('Preference.Set', { key, value })
      setPrefHint(null)
    } catch (err) {
      setPrefHint(
        `偏好写入失败（${err instanceof Error ? err.message : '未知原因'}），设置将在本次会话内生效。`,
      )
    }
    if (flashTimer.current !== null) clearTimeout(flashTimer.current)
    setSavedFlash(true)
    flashTimer.current = setTimeout(() => setSavedFlash(false), 1500)
  }, [])

  /** 编辑器四项变更（带合法性钳制） */
  const updateEditorPref = useCallback(
    (field: keyof EditorPrefs, raw: string) => {
      let value = raw
      if (field === 'fontSize') {
        const n = Number(raw)
        if (!Number.isNaN(n)) value = `${Math.min(Math.max(Math.round(n), FONT_SIZE_MIN), FONT_SIZE_MAX)}`
      } else if (field === 'lineHeight') {
        const n = Number(raw)
        if (!Number.isNaN(n)) {
          value = `${Math.min(Math.max(n, LINE_HEIGHT_MIN), LINE_HEIGHT_MAX)}`
        }
      } else if (field === 'autosaveIntervalMs') {
        const n = Number(raw)
        if (!Number.isNaN(n)) {
          value = `${Math.min(Math.max(Math.round(n), AUTOSAVE_MIN), AUTOSAVE_MAX)}`
        }
      }
      setPrefs((prev) => ({ ...prev, [field]: value }))
    },
    [],
  )

  /** 编辑器四项失焦提交（blur 时才写宿主，避免逐键请求） */
  const commitEditorPref = useCallback(
    (key: string, field: keyof EditorPrefs) => {
      void savePref(key, prefs[field])
    },
    [prefs, savePref],
  )

  /** 主题切换（立即应用 + 双写持久化，见 ./theme.ts） */
  const handleThemeChange = useCallback((next: ThemeName) => {
    setThemeState(next)
    void setTheme(next)
  }, [])

  /** 装载当前快捷键（全局设置键；宿主不可用静默保留默认值） */
  useEffect(() => {
    let alive = true
    void (async () => {
      try {
        const value = await bridge.call('App.GetGlobalSetting', {
          key: GLOBAL_SEARCH_SHORTCUT_KEY,
        })
        if (alive && typeof value === 'string' && value !== '') {
          const normalized = formatShortcut(value)
          if (normalized !== null) setShortcutValue(normalized)
        }
      } catch {
        /* Mock/非宿主：保持默认 */
      }
    })()
    return () => {
      alive = false
    }
  }, [])

  /** 录制态捕获：capture 相位拦截全部按键（阻止 App.tsx 的旧组合导航与页面输入），Esc 取消 */
  useEffect(() => {
    if (!recording) return
    const onKey = (e: KeyboardEvent) => {
      e.preventDefault()
      e.stopPropagation()
      if (e.key === 'Escape') {
        setRecording(false)
        return
      }
      // 纯修饰键按下：等待主键
      if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) return
      const parts: string[] = []
      if (e.ctrlKey) parts.push('Ctrl')
      if (e.altKey) parts.push('Alt')
      if (e.shiftKey) parts.push('Shift')
      if (e.metaKey) parts.push('Win')
      // 缺修饰键的组合由 formatShortcut 校验拒绝（仅 Shift 与打字冲突）
      const normalized = formatShortcut(`${parts.join('+')}+${e.key}`)
      if (normalized === null) {
        setShortcutHint('该组合无法识别或缺少 Ctrl/Alt 修饰键，请换一组（例如 Ctrl+Alt+G）。')
        return
      }
      setPendingShortcut(normalized)
      setShortcutHint(null)
      setRecording(false)
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [recording])

  /** 保存快捷键：写全局设置 → 更新全局 store（React 层即时生效；宿主层经 GlobalSettingChanged 事件同步） */
  const commitShortcut = useCallback(
    async (value: string) => {
      try {
        await bridge.call('App.SetGlobalSetting', { key: GLOBAL_SEARCH_SHORTCUT_KEY, value })
        setShortcutHint(
          value === DEFAULT_GLOBAL_SEARCH_SHORTCUT
            ? '已恢复默认组合。'
            : '已保存。若新组合无响应，可能被其他程序的全局热键占用，请更换组合再试。',
        )
      } catch (err) {
        // Mock / 宿主不可用：本地仍然生效（store 即 React 层绑定），如实提示
        setShortcutHint(
          `保存失败（${err instanceof Error ? err.message : '未知原因'}），组合将在本次会话内生效。`,
        )
      }
      setGlobalShortcutInStore(value)
      setShortcutValue(value)
      setPendingShortcut(null)
      if (flashTimer.current !== null) clearTimeout(flashTimer.current)
      setSavedFlash(true)
      flashTimer.current = setTimeout(() => setSavedFlash(false), 1500)
    },
    [setGlobalShortcutInStore],
  )

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>软件设置</h1>
      <p className={styles.description}>
        个性化创作环境：编辑器行为、外观主题（设置存储于当前项目的偏好表）。
      </p>

      {prefHint !== null && <p className={styles.prefHint}>{prefHint}</p>}

      {/* ===== 编辑器设置 ===== */}
      <section className={styles.section}>
        <h2 className={styles.sectionTitle}>编辑器设置</h2>
        <div className={styles.row}>
          <span className={styles.rowLabel}>正文字体</span>
          <div className={styles.fontBtns}>
            {FONT_FAMILY_PRESETS.map((f) => (
              <button
                key={f.value}
                type="button"
                className={`${styles.fontBtn} ${
                  prefs.fontFamily === f.value ? styles.fontBtnOn : ''
                }`}
                onClick={() => {
                  setPrefs((prev) => ({ ...prev, fontFamily: f.value }))
                  void savePref(PREFERENCE_KEYS.editorFontFamily, f.value)
                }}
              >
                {f.label}
              </button>
            ))}
          </div>
        </div>
        <div className={styles.row}>
          <span className={styles.rowLabel}>字号（px）</span>
          <input
            className={styles.input}
            type="number"
            min={FONT_SIZE_MIN}
            max={FONT_SIZE_MAX}
            value={prefs.fontSize}
            onChange={(e) => updateEditorPref('fontSize', e.target.value)}
            onBlur={() => commitEditorPref(PREFERENCE_KEYS.editorFontSize, 'fontSize')}
          />
          <span className={styles.rowHint}>{`${FONT_SIZE_MIN}–${FONT_SIZE_MAX}px`}</span>
        </div>
        <div className={styles.row}>
          <span className={styles.rowLabel}>行高</span>
          <input
            className={styles.input}
            type="number"
            step={0.1}
            min={LINE_HEIGHT_MIN}
            max={LINE_HEIGHT_MAX}
            value={prefs.lineHeight}
            onChange={(e) => updateEditorPref('lineHeight', e.target.value)}
            onBlur={() => commitEditorPref(PREFERENCE_KEYS.editorLineHeight, 'lineHeight')}
          />
          <span className={styles.rowHint}>{`${LINE_HEIGHT_MIN}–${LINE_HEIGHT_MAX}`}</span>
        </div>
        <div className={styles.row}>
          <span className={styles.rowLabel}>自动保存间隔（毫秒）</span>
          <input
            className={styles.input}
            type="number"
            step={1000}
            min={AUTOSAVE_MIN}
            max={AUTOSAVE_MAX}
            value={prefs.autosaveIntervalMs}
            onChange={(e) => updateEditorPref('autosaveIntervalMs', e.target.value)}
            onBlur={() =>
              commitEditorPref(PREFERENCE_KEYS.editorAutosaveIntervalMs, 'autosaveIntervalMs')
            }
          />
          <span className={styles.rowHint}>
            {`${AUTOSAVE_MIN / 1000}–${AUTOSAVE_MAX / 1000} 秒`}
          </span>
        </div>
        {savedFlash && <p className={styles.savedHint}>已保存</p>}
      </section>

      {/* ===== 快捷键设置（v0.6.3 P2-2） ===== */}
      <section className={styles.section}>
        <h2 className={styles.sectionTitle}>快捷键设置</h2>
        <div className={styles.row}>
          <span className={styles.rowLabel}>全局搜索快捷键</span>
          <div className={styles.shortcutBtns}>
            <button
              type="button"
              className={`${styles.shortcutBtn} ${recording ? styles.shortcutBtnRecording : ''}`}
              onClick={() => {
                setPendingShortcut(null)
                setShortcutHint(null)
                setRecording(true)
              }}
              title="点击后按下新组合（Esc 取消）"
            >
              <Keyboard size={14} aria-hidden />
              {recording ? '请按下新组合（Esc 取消）…' : shortcutValue}
            </button>
            {pendingShortcut !== null && (
              <>
                <span className={styles.shortcutPending}>{pendingShortcut}</span>
                <button
                  type="button"
                  className={styles.shortcutConfirm}
                  onClick={() => void commitShortcut(pendingShortcut)}
                >
                  保存
                </button>
                <button
                  type="button"
                  className={styles.shortcutCancel}
                  onClick={() => setPendingShortcut(null)}
                >
                  取消
                </button>
              </>
            )}
            {!recording && pendingShortcut === null && shortcutValue !== DEFAULT_GLOBAL_SEARCH_SHORTCUT && (
              <button
                type="button"
                className={styles.shortcutCancel}
                onClick={() => void commitShortcut(DEFAULT_GLOBAL_SEARCH_SHORTCUT)}
                title="恢复默认 Ctrl+Shift+F"
              >
                <RotateCcw size={12} aria-hidden />
                恢复默认
              </button>
            )}
          </div>
          <span className={`${styles.rowHint} ${styles.shortcutHintOk}`}>
            默认 Ctrl+Shift+F；修改立即对前端与宿主两层生效。
          </span>
        </div>
        {/* 冲突提示（验收要求可见）：全局热键占用无法程序化探测，给出可见指引 */}
        {shortcutHint !== null && <p className={styles.shortcutHint}>{shortcutHint}</p>}
      </section>

      {/* ===== 外观设置 ===== */}
      <section className={styles.section}>
        <h2 className={styles.sectionTitle}>外观设置</h2>
        <div className={styles.row}>
          <span className={styles.rowLabel}>主题</span>
          <div className={styles.themeBtns}>
            <button
              type="button"
              className={`${styles.themeBtn} ${theme === 'light' ? styles.themeBtnOn : ''}`}
              onClick={() => handleThemeChange('light')}
            >
              <Sun size={14} aria-hidden />
              浅色（暖纸）
            </button>
            <button
              type="button"
              className={`${styles.themeBtn} ${theme === 'dark' ? styles.themeBtnOn : ''}`}
              onClick={() => handleThemeChange('dark')}
            >
              <Moon size={14} aria-hidden />
              深色（夜幕）
            </button>
          </div>
          <span className={styles.rowHint}>切换立即生效；同时写入项目偏好与本地缓存。</span>
        </div>
      </section>
    </div>
  )
}
