/**
 * 全局应用状态（zustand）
 *
 * 状态管理库选型说明：选用 zustand 而非 @reduxjs/toolkit。
 * 理由：本项目状态以"工作区快照 + 各模块局部状态"为主，无复杂中间件需求；
 * zustand 零样板、体积小、TS 推导好，适合写作工具这种大量局部 UI 状态的场景。
 *
 * 事件分发（批次 2）：宿主 Bridge 事件（autosave.status / chapter.saved /
 * workspace.status 等，见 bridge/events.ts 预留清单）在 initBridgeEvents()
 * 中统一订阅并分发进本 store——状态栏数据由事件驱动刷新，不再轮询。
 */
import { create } from 'zustand'
import { bridge } from '@/bridge'
import type {
  WorkspaceStatus,
  AutosaveStatusPayload,
  WorkspaceStatusPayload,
} from '@/bridge'
import { BRIDGE_EVENTS } from '@/bridge'
import { DEFAULT_GLOBAL_SEARCH_SHORTCUT } from '@/lib/shortcut'

/** 状态栏未加载数据时的占位显示 */
const EMPTY_STATUS: WorkspaceStatus = {
  projectName: null,
  chapterTitle: null,
  wordCount: null,
  autosave: 'none',
  autosaveTime: null,
  cursorLine: null,
  cursorColumn: null,
  progressPercent: null,
}

/** 全局搜索结果点击后的跳转意图（跨页传递给写作台，写作台页装载时消费） */
export interface SearchJumpIntent {
  /** 命中章节 id */
  chapterId: number
  /** 命中起点偏移（0 基 char；null = 无定位，仅开章） */
  offset: number | null
  /** 命中长度（UTF-16 char 数） */
  length: number | null
  /** 结果标题（写作台跳转提示用） */
  title: string
}

interface AppState {
  /** 当前工作区状态（状态栏数据源；由 Bridge 事件驱动维护） */
  status: WorkspaceStatus
  /** 当前项目库绝对路径（批次 5：词条图片经 assets.local/<项目目录>/attachments/… 取图） */
  projectDbPath: string | null
  /** 右侧批注/素材面板是否展开 */
  inspectorOpen: boolean
  /** 左侧导航是否折叠（折叠后只显示图标） */
  sidebarCollapsed: boolean
  /** 待消费的全局搜索跳转意图（null = 无） */
  searchJump: SearchJumpIntent | null
  /** 全局搜索快捷键组合串（规范化形式，如 "Ctrl+Shift+F"；v0.6.3 P2-2 可配置） */
  globalSearchShortcut: string
  /** 设置工作区状态快照（workspace.status 事件或宿主推送时调用） */
  applyWorkspaceStatus: (patch: WorkspaceStatusPayload) => void
  /** 记录当前项目库路径（打开/新建项目成功后调用） */
  setProjectDbPath: (dbPath: string | null) => void
  /** 设置自动保存状态（autosave.status 事件分发） */
  applyAutosaveStatus: (payload: AutosaveStatusPayload) => void
  /** 记录全局搜索跳转意图（搜索页点击结果时调用；写作台消费后清除） */
  setSearchJump: (intent: SearchJumpIntent | null) => void
  /** 更新全局搜索快捷键（App.tsx 启动装载 / 设置页保存后调用） */
  setGlobalSearchShortcut: (shortcut: string) => void
  toggleInspector: () => void
  toggleSidebar: () => void
}

export const useAppStore = create<AppState>((set) => ({
  status: EMPTY_STATUS,
  projectDbPath: null,
  inspectorOpen: true,
  sidebarCollapsed: false,
  searchJump: null,
  globalSearchShortcut: DEFAULT_GLOBAL_SEARCH_SHORTCUT,
  setProjectDbPath: (dbPath) => set({ projectDbPath: dbPath }),
  applyWorkspaceStatus: (patch) =>
    set((s) => ({
      status: {
        ...s.status,
        // 只合并宿主给出的字段（未给出的保持现值），null 字段照常覆盖为占位
        projectName: patch.projectName !== undefined ? patch.projectName : s.status.projectName,
        chapterTitle: patch.chapterTitle !== undefined ? patch.chapterTitle : s.status.chapterTitle,
        wordCount: patch.wordCount !== undefined ? patch.wordCount : s.status.wordCount,
        progressPercent:
          patch.progressPercent !== undefined ? patch.progressPercent : s.status.progressPercent,
      },
      // v0.6.4：原生顶栏切换项目时随 workspace.status 推送库路径，保证图片虚拟主机同源
      projectDbPath: patch.projectDbPath !== undefined ? patch.projectDbPath : s.projectDbPath,
    })),
  applyAutosaveStatus: (payload) =>
    set((s) => ({
      status: {
        ...s.status,
        autosave: payload.state,
        autosaveTime: payload.state === 'saved' ? (payload.savedTime ?? null) : s.status.autosaveTime,
      },
    })),
  setSearchJump: (intent) => set({ searchJump: intent }),
  setGlobalSearchShortcut: (shortcut) => set({ globalSearchShortcut: shortcut }),
  toggleInspector: () => set((s) => ({ inspectorOpen: !s.inspectorOpen })),
  toggleSidebar: () => set((s) => ({ sidebarCollapsed: !s.sidebarCollapsed })),
}))

/* =====================================================================================
 * Bridge 事件订阅接线（应用启动时调用一次；事件名清单见 bridge/events.ts）
 * ===================================================================================== */

/** 事件订阅取消函数集合（保持引用以防未来需要统一退订） */
const unsubscribers: Array<() => void> = []

/**
 * 初始化宿主事件 → zustand 分发（幂等：重复调用不会重复订阅）。
 * 当前批次已接线的核心事件：autosave.status / workspace.status / chapter.saved；
 * 其余领域事件（material.changed 等）由对应模块页按需订阅，不进全局 store。
 */
let eventsWired = false
export function initBridgeEvents(): void {
  if (eventsWired) return
  eventsWired = true

  // 自动保存状态 → 状态栏指示器
  unsubscribers.push(
    bridge.subscribe<AutosaveStatusPayload>(
      BRIDGE_EVENTS.autosaveStatus,
      (payload) => useAppStore.getState().applyAutosaveStatus(payload),
    ),
  )

  // 工作区快照（宿主打开项目/切换章节时推送）→ 状态栏左段与进度条
  unsubscribers.push(
    bridge.subscribe<WorkspaceStatusPayload>(
      BRIDGE_EVENTS.workspaceStatus,
      (payload) => useAppStore.getState().applyWorkspaceStatus(payload),
    ),
  )

  // 章节保存事件：附带刷新字数口径（章节字数由宿主随 workspace.status 推送，此处仅触发状态标记）
  unsubscribers.push(
    bridge.subscribe(BRIDGE_EVENTS.chapterSaved, () => {
      // 保存成功即视为已保存态（宿主若同时推送 autosave.status 会覆盖为更精确状态）
      useAppStore.setState((s) => ({
        status: { ...s.status, autosave: 'saved' },
      }))
    }),
  )
}
