/**
 * 主题管理（软件设置页 · 外观设置）
 *
 * 主题机制：CSS 类切换（html 根节点加/去 `.theme-dark`）+ tokens.css 双套令牌（批次 2 已定义深色）。
 * 持久化来源（v0.6.4 双通路修复后的优先级）：
 * 1) 数据根 settings.json 全局键 ui.theme（App.SetGlobalSetting）——**与原生层 ThemeManager 同源**，
 *    写作台 WPF chrome 据此热切换；未打开项目时同样可读写；
 * 2) 项目偏好表 Preference.Set('ui.theme')——历史版本兼容双写（旧读取路径仍可命中）；
 * 3) localStorage：始终写入——保证无宿主（Mock 模式）下主题切换依然生效。
 * 读取优先级（loadThemeFromPreference）：全局键 > 项目偏好 > localStorage（调用方兜底）。
 */
import { bridge } from '@/bridge'
import { PREFERENCE_KEYS } from '@/bridge'

/** 支持的主题集合 */
export type ThemeName = 'light' | 'dark'

/** 深色主题挂载的 CSS 类名（与 tokens.css 中 :root.theme-dark 对应） */
const DARK_CLASS = 'theme-dark'

/** localStorage 键（跨会话记住上次选择；宿主不可用时兜底） */
const STORAGE_KEY = 'mojing.theme'

/** 数据根 settings.json 全局键（原生层 ThemeManager 消费同一键） */
const GLOBAL_THEME_KEY = 'ui.theme'

/** 应用主题到文档根节点（切类不重载，组件因只引用 CSS Variables 而自动换肤） */
export function applyTheme(theme: ThemeName): void {
  document.documentElement.classList.toggle(DARK_CLASS, theme === 'dark')
}

/** 从 localStorage 读取上次主题（无记录回退浅色） */
function readLocalTheme(): ThemeName {
  return localStorage.getItem(STORAGE_KEY) === 'dark' ? 'dark' : 'light'
}

/**
 * 渲染前主题引导（main.tsx 启动即调用，避免浅色闪屏）：
 * 只读 localStorage——宿主 Preference 异步读取后由 SettingsPage 加载逻辑再校正。
 */
export function applySavedTheme(): void {
  applyTheme(readLocalTheme())
}

/**
 * 切换主题（SettingsPage 调用）：立即应用 + 三处持久化。
 * 全局键（settings.json）为主通路：原生层 ThemeManager 订阅 App.SetGlobalSetting 广播热切换；
 * 项目偏好与 localStorage 保留兼容（未打开项目 / Mock 模式 / 旧版本升级路径）。
 */
export async function setTheme(theme: ThemeName): Promise<void> {
  applyTheme(theme)
  localStorage.setItem(STORAGE_KEY, theme)
  try {
    await bridge.call('App.SetGlobalSetting', {
      key: GLOBAL_THEME_KEY,
      value: theme,
    })
  } catch {
    // 静默：全局键写入失败不影响当前会话（React CSS 已生效）
  }
  try {
    await bridge.call('Preference.Set', {
      key: PREFERENCE_KEYS.uiTheme,
      value: theme,
    })
  } catch {
    // 静默：偏好写入失败不影响当前会话主题（localStorage 已生效）
  }
}

/** 从宿主读取主题（全局键优先 → 项目偏好兼容；键不存在 / 宿主不可用 / 非法值 → null，调用方回退本地值） */
export async function loadThemeFromPreference(): Promise<ThemeName | null> {
  try {
    const globalValue = await bridge.call('App.GetGlobalSetting', {
      key: GLOBAL_THEME_KEY,
    })
    if (globalValue === 'light' || globalValue === 'dark') return globalValue
  } catch {
    // 全局键不可用：继续回退项目偏好
  }
  try {
    const value = await bridge.call('Preference.Get', {
      key: PREFERENCE_KEYS.uiTheme,
    })
    if (value === 'light' || value === 'dark') return value
    return null
  } catch {
    return null
  }
}
