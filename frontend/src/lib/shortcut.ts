/**
 * 全局搜索快捷键：解析 / 规范化 / 键盘事件匹配（v0.6.3，P2-2 快捷键可配置）
 *
 * 组合串格式与 C# Mojing.Core ShortcutParser 保持同一协议：
 *   "Ctrl+Shift+F" / "Ctrl+Alt+G" / "Alt+F3" …（修饰键顺序无关；保存时统一规范化为 Ctrl→Alt→Shift+主键）
 * 存储位置：数据根 settings.json 全局键 `ui.globalSearchShortcut`
 * （经 Bridge App.GetGlobalSetting / App.SetGlobalSetting 读写，未打开项目同样生效；
 * C# 宿主层 HostWindow 与 React 层 App.tsx 共用同一组合串，两层行为一致）。
 */

/** 默认组合（与 v0.6.2 行为一致：Ctrl+Shift+F） */
export const DEFAULT_GLOBAL_SEARCH_SHORTCUT = 'Ctrl+Shift+F'

/** 存储键（数据根 settings.json 全局键；C# 侧 HostWindow 同名读取） */
export const GLOBAL_SEARCH_SHORTCUT_KEY = 'ui.globalSearchShortcut'

/** 解析后的组合（key 为主键规范名） */
export interface ShortcutCombo {
  ctrl: boolean
  alt: boolean
  shift: boolean
  /** Windows 徽标键（解析保留，常规组合不建议使用） */
  win: boolean
  /** 主键规范名：单个大写字母 / 数字 / F1–F24 / 命名键（Space/Enter/Escape/Tab/…） */
  key: string
}

/** 命名键别名 → 规范名（兼容浏览器 e.key 与用户手输大小写差异） */
const NAMED_KEYS: Record<string, string> = {
  SPACE: 'Space',
  ENTER: 'Enter',
  RETURN: 'Enter',
  ESC: 'Escape',
  ESCAPE: 'Escape',
  TAB: 'Tab',
  BACKSPACE: 'Backspace',
  DELETE: 'Delete',
  DEL: 'Delete',
  INSERT: 'Insert',
  INS: 'Insert',
  HOME: 'Home',
  END: 'End',
  PAGEUP: 'PageUp',
  PAGEDOWN: 'PageDown',
  UP: 'Up',
  ARROWUP: 'Up',
  DOWN: 'Down',
  ARROWDOWN: 'Down',
  LEFT: 'Left',
  ARROWLEFT: 'Left',
  RIGHT: 'Right',
  ARROWRIGHT: 'Right',
}

/** 规范化主键名（单字母/数字/F 键/命名键）；非法返回 null */
function normalizeKey(raw: string): string | null {
  const t = raw.trim()
  if (t.length === 1) {
    const upper = t.toUpperCase()
    if (/[A-Z]/.test(upper) || /[0-9]/.test(upper)) return upper
    if (t === ' ') return 'Space'
    return null
  }
  const upper = t.toUpperCase()
  if (/^F([1-9]|1[0-9]|2[0-4])$/.test(upper)) return upper
  return NAMED_KEYS[upper] ?? null
}

/**
 * 解析组合串（如 "Ctrl+Shift+F"）。
 * 合法性：段序无关——修饰键可任意排列，主键可位于任意位置（其余段必须全是修饰键，
 * 出现两个主键段即非法）；修饰键至少含 Ctrl/Alt/Win 之一（仅 Shift 会与打字冲突，拒绝）；
 * 任何一段既非修饰键也非可识别主键即整串非法。非法/为空返回 null（调用方回退默认组合）。
 */
export function parseShortcut(raw: string | null | undefined): ShortcutCombo | null {
  if (raw === null || raw === undefined) return null
  const tokens = raw
    .split('+')
    .map((t) => t.trim())
    .filter((t) => t !== '')
  if (tokens.length < 2) return null // 至少一个修饰键 + 主键
  const combo: ShortcutCombo = { ctrl: false, alt: false, shift: false, win: false, key: '' }
  let key: string | null = null
  for (const token of tokens) {
    const upper = token.toUpperCase()
    if (upper === 'CTRL' || upper === 'CONTROL') combo.ctrl = true
    else if (upper === 'ALT') combo.alt = true
    else if (upper === 'SHIFT') combo.shift = true
    else if (upper === 'WIN' || upper === 'META' || upper === 'CMD') combo.win = true
    else if (key === null) {
      const normalized = normalizeKey(token)
      if (normalized === null) return null // 既非修饰键也非可识别主键 → 整串非法
      key = normalized
    } else {
      return null // 出现第二个主键段（如 Ctrl+F1+G）→ 歧义，整串非法
    }
  }
  if (key === null) return null // 全部为修饰键、无主键
  combo.key = key
  if (!combo.ctrl && !combo.alt && !combo.win) return null // 仅 Shift：拒绝（打字冲突）
  return combo
}

/** 规范化为 "Ctrl+Alt+G" 形式（非法组合返回 null） */
export function formatShortcut(raw: string | null | undefined): string | null {
  const combo = parseShortcut(raw)
  if (combo === null) return null
  const parts: string[] = []
  if (combo.ctrl) parts.push('Ctrl')
  if (combo.alt) parts.push('Alt')
  if (combo.shift) parts.push('Shift')
  if (combo.win) parts.push('Win')
  parts.push(combo.key)
  return parts.join('+')
}

/** 规范化并兜底：非法值回退默认组合（展示与匹配统一入口） */
export function normalizeShortcutOrDefault(raw: string | null | undefined): string {
  return formatShortcut(raw) ?? DEFAULT_GLOBAL_SEARCH_SHORTCUT
}

/**
 * 键盘事件是否命中组合（React 层 window keydown 用）。
 * 主键按 e.key 规范化匹配（字母不区分大小写；' '→Space；ArrowUp→Up 等），并以 e.code 兜底
 * （WebView2 下部分布局/输入法场景 e.key 与组合主键不一致，键位物理名仍然可靠）。
 */
export function matchesShortcut(e: KeyboardEvent, combo: ShortcutCombo): boolean {
  if (e.ctrlKey !== combo.ctrl) return false
  if (e.altKey !== combo.alt) return false
  if (e.shiftKey !== combo.shift) return false
  if (e.metaKey !== combo.win) return false
  const eventKey = normalizeKey(e.key)
  if (eventKey !== null && eventKey === combo.key) return true
  // e.code 兜底：KeyF→F / Digit5→5 / F5 / Space / Enter / ArrowUp…
  const code = e.code
  const codeLetter = /^Key([A-Z])$/.exec(code)
  if (codeLetter !== null) return codeLetter[1] === combo.key
  const codeDigit = /^Digit([0-9])$/.exec(code)
  if (codeDigit !== null) return codeDigit[1] === combo.key
  const codeNamed: Record<string, string> = {
    Space: 'Space',
    Enter: 'Enter',
    Escape: 'Escape',
    Tab: 'Tab',
    Backspace: 'Backspace',
    Delete: 'Delete',
    Insert: 'Insert',
    Home: 'Home',
    End: 'End',
    PageUp: 'PageUp',
    PageDown: 'PageDown',
    ArrowUp: 'Up',
    ArrowDown: 'Down',
    ArrowLeft: 'Left',
    ArrowRight: 'Right',
  }
  if (code in codeNamed) return codeNamed[code] === combo.key
  return false
}
