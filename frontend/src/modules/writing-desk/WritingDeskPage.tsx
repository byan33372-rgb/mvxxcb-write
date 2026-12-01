/**
 * 写作台（React 单一技术栈，v0.6.4）
 *
 * 由 WPF 原生层完整迁移而来，承载：
 *  - 左侧卷章树（搜索/新建章/新建卷/重命名/上移下移/删除/回收站）
 *  - 中央稿纸编辑器（自动保存/Ctrl+S/字数/光标/查找替换/选区批注/素材与词条插入）
 *  - 右侧批注 / 素材 / 人物三页签
 *  - 版本历史（列表/对比/恢复/命名快照）、沉浸写作（F11）
 *
 * 数据全部经 Bridge 白名单（ChapterTree.* / ChapterDocument.* / Material.Search / Entry.Search 等），
 * 无 Mock 假数据；保存采用与 WPF 同口径的"公共前后缀收缩 + 单条净增量"。
 */
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from 'react'
import type { CSSProperties } from 'react'
import {
  ChevronDown,
  ChevronRight,
  Download,
  FileText,
  Folder,
  Globe,
  History,
  Keyboard,
  Maximize2,
  Minimize2,
  PenLine,
  Plus,
  Replace,
  Save,
  Search,
  Timer,
  Trash2,
  Wand2,
  X,
} from 'lucide-react'
import { bridge } from '@/bridge'
import type {
  BrowserSidebarChangedPayload,
  AnnotationDto,
  ChapterDocumentDto,
  ChapterDto,
  ChapterNodeDto,
  EntryDto,
  MaterialDto,
  VersionDiffDto,
  VersionDto,
} from '@/bridge'
import { BRIDGE_EVENTS, PREFERENCE_KEYS } from '@/bridge'
import { useAppStore } from '@/store/appStore'
import styles from './WritingDeskPage.module.css'

/** 非空白字符字数（AD-007 口径） */
function countWords(text: string): number {
  let n = 0
  for (const ch of text) {
    if (!/\s/.test(ch)) n++
  }
  return n
}

/** 与 WPF 同口径增量：公共前后缀收缩 → 单条 {position, delta}（等长改写返回空数组） */
function computeDeltas(oldText: string, newText: string): Array<{ position: number; delta: number }> {
  if (oldText === newText) return []
  const min = Math.min(oldText.length, newText.length)
  let prefix = 0
  while (prefix < min && oldText[prefix] === newText[prefix]) prefix++
  let suffix = 0
  const limit = min - prefix
  while (
    suffix < limit &&
    oldText[oldText.length - 1 - suffix] === newText[newText.length - 1 - suffix]
  ) {
    suffix++
  }
  return [{ position: prefix, delta: newText.length - oldText.length }]
}

function nowIso(): string {
  return new Date().toISOString()
}

function caretInfo(text: string, pos: number): { line: number; column: number } {
  const before = text.slice(0, pos)
  const line = before.split('\n').length
  const column = pos - before.lastIndexOf('\n')
  return { line, column }
}

type PromptState = {
  title: string
  label: string
  initial?: string
  noteLabel?: string
  initialNote?: string
  onOk: (value: string, note: string) => void
}

type ConfirmState = {
  title: string
  message: string
  confirmText?: string
  danger?: boolean
  onOk: () => void
}

export function WritingDeskPage() {
  const projectName = useAppStore((s) => s.status.projectName)
  const applyWorkspaceStatus = useAppStore((s) => s.applyWorkspaceStatus)
  const searchJump = useAppStore((s) => s.searchJump)
  const setSearchJump = useAppStore((s) => s.setSearchJump)

  /* ---------- 编辑器外观偏好 ---------- */
  // v0.7.9：内嵌浏览器侧栏开合状态——打开时收起批注面板/收窄章节树，写作区常态小窗不错乱
  const [browserSidebarOpen, setBrowserSidebarOpen] = useState(false)
  useEffect(
    () =>
      bridge.subscribe<BrowserSidebarChangedPayload>(
        BRIDGE_EVENTS.browserSidebarChanged,
        (payload) => setBrowserSidebarOpen(payload?.open === true),
      ),
    [],
  )
  const [fontFamily, setFontFamily] = useState(
    '"Source Han Serif SC", "Noto Serif SC", "思源宋体", "SimSun", serif',
  )
  const [fontSize, setFontSize] = useState(18)
  const [lineHeight, setLineHeight] = useState(1.9)
  const [autosaveMs, setAutosaveMs] = useState(30000)
  const [pageWidth] = useState(780)

  /* ---------- 卷章树 ---------- */
  const [nodes, setNodes] = useState<ChapterNodeDto[]>([])
  const [treeSearch, setTreeSearch] = useState('')
  const [expanded, setExpanded] = useState<Set<string>>(new Set(['unfiled']))
  const [selectedChapterId, setSelectedChapterId] = useState<number | null>(null)
  const [menuFor, setMenuFor] = useState<string | null>(null)

  /* ---------- 当前章与正文 ---------- */
  const [chapter, setChapter] = useState<ChapterDocumentDto | null>(null)
  const [body, setBody] = useState('')
  const [dirty, setDirty] = useState(false)
  const [saving, setSaving] = useState(false)
  const [savedAt, setSavedAt] = useState<string | null>(null)
  const [loadingChapter, setLoadingChapter] = useState(false)
  const [caret, setCaret] = useState({ line: 1, column: 1 })
  const [selectionLength, setSelectionLength] = useState(0)

  const editorRef = useRef<HTMLTextAreaElement | null>(null)
  const bodyRef = useRef('')
  const lastSavedRef = useRef('')
  const chapterRef = useRef<ChapterDocumentDto | null>(null)
  const savingRef = useRef(false)

  /* ---------- 批注 / 素材 / 人物 ---------- */
  const [annotations, setAnnotations] = useState<AnnotationDto[]>([])
  const [annFilter, setAnnFilter] = useState<'all' | 'open' | 'resolved'>('all')
  const [rightTab, setRightTab] = useState<'annotations' | 'materials' | 'entries'>('annotations')

  const [matKeyword, setMatKeyword] = useState('')
  const [materials, setMaterials] = useState<MaterialDto[]>([])
  const [entryKeyword, setEntryKeyword] = useState('')
  const [entries, setEntries] = useState<EntryDto[]>([])

  /* ---------- 查找替换 ---------- */
  const [findOpen, setFindOpen] = useState(false)
  const [showReplace, setShowReplace] = useState(false)
  const [findText, setFindText] = useState('')
  const [replaceText, setReplaceText] = useState('')
  const [matchIndex, setMatchIndex] = useState(-1)

  /* ---------- 覆盖层 ---------- */
  const [immersive, setImmersive] = useState(false)
  const [recycleOpen, setRecycleOpen] = useState(false)
  const [recycled, setRecycled] = useState<ChapterDto[]>([])
  const [versionOpen, setVersionOpen] = useState(false)
  const [versions, setVersions] = useState<VersionDto[]>([])
  const [leftVersion, setLeftVersion] = useState<number | null>(null)
  const [rightVersion, setRightVersion] = useState<number | null>(null)
  const [diff, setDiff] = useState<VersionDiffDto | null>(null)
  const [prompt, setPrompt] = useState<PromptState | null>(null)
  const [confirm, setConfirm] = useState<ConfirmState | null>(null)
  /* ---------- 写作辅助（v0.7.6：一键排版/打字机滚动/冲刺计时，学习自作家助手与 NovelPad） ---------- */
  const [typewriter, setTypewriter] = useState(() => localStorage.getItem('deskTypewriter') === '1')
  const [sprintOpen, setSprintOpen] = useState(false)
  const [sprint, setSprint] = useState<{ endAt: number; base: number } | null>(null)
  const [sprintLeft, setSprintLeft] = useState(0)
  const [toast, setToast] = useState<string | null>(null)

  /* ---------- 导出 ---------- */
  const [exportOpen, setExportOpen] = useState(false)
  const [exportPath, setExportPath] = useState('')
  const [exportScope, setExportScope] = useState<'all' | 'volume' | 'chapter'>('all')
  const [exportFormat, setExportFormat] = useState<'txt' | 'md'>('txt')
  const [exportEncoding, setExportEncoding] = useState<'Utf8' | 'Gb18030'>('Utf8')

  const showToast = useCallback((text: string) => {
    setToast(text)
    window.setTimeout(() => setToast(null), 2600)
  }, [])

  /* ================= 偏好装载 ================= */
  useEffect(() => {
    let alive = true
    void (async () => {
      try {
        const [f, s, l, a] = await Promise.all([
          bridge.call('Preference.Get', { key: PREFERENCE_KEYS.editorFontFamily }),
          bridge.call('Preference.Get', { key: PREFERENCE_KEYS.editorFontSize }),
          bridge.call('Preference.Get', { key: PREFERENCE_KEYS.editorLineHeight }),
          bridge.call('Preference.Get', { key: PREFERENCE_KEYS.editorAutosaveIntervalMs }),
        ])
        if (!alive) return
        if (f) setFontFamily(f)
        if (s && Number(s) >= 12) setFontSize(Number(s))
        if (l && Number(l) >= 1) setLineHeight(Number(l))
        if (a && Number(a) >= 0) setAutosaveMs(Number(a))
      } catch {
        // 偏好不可用：使用默认外观
      }
    })()
    return () => {
      alive = false
    }
  }, [])

  /* ================= 树装载 ================= */
  const loadTree = useCallback(async () => {
    try {
      const list = await bridge.call('ChapterTree.GetTree')
      setNodes(list)
    } catch (err) {
      showToast(`装载章节失败：${err instanceof Error ? err.message : '未知错误'}`)
    }
  }, [showToast])

  useEffect(() => {
    if (projectName === null) {
      setNodes([])
      return
    }
    void loadTree()
  }, [projectName, loadTree])

  /* ================= 保存 ================= */
  const saveNow = useCallback(
    async (silent: boolean) => {
      const doc = chapterRef.current
      if (doc === null || savingRef.current) return
      const text = bodyRef.current
      if (text === lastSavedRef.current) {
        setDirty(false)
        return
      }
      savingRef.current = true
      setSaving(true)
      try {
        const wordCount = countWords(text)
        await bridge.call('ChapterDocument.SaveBody', {
          chapterId: doc.chapterId,
          bodyText: text,
          wordCount,
          deltas: computeDeltas(lastSavedRef.current, text),
        })
        lastSavedRef.current = text
        setDirty(false)
        setSavedAt(new Date().toLocaleTimeString('zh-CN', { hour12: false }))
        applyWorkspaceStatus({ chapterTitle: doc.title, wordCount })
        // 服务端可能重映射批注偏移：保存后回读
        const anns = await bridge.call('ChapterDocument.GetAnnotations', {
          chapterId: doc.chapterId,
        })
        setAnnotations(anns)
        void loadTree()
      } catch (err) {
        if (!silent) {
          showToast(`保存失败：${err instanceof Error ? err.message : '未知错误'}`)
        }
      } finally {
        savingRef.current = false
        setSaving(false)
      }
    },
    [applyWorkspaceStatus, loadTree, showToast],
  )

  /* 自动保存：脏文本静默保存（0 = 仅手动） */
  useEffect(() => {
    if (!dirty || autosaveMs <= 0) return
    const timer = window.setTimeout(() => {
      void saveNow(true)
    }, autosaveMs)
    return () => window.clearTimeout(timer)
  }, [dirty, body, autosaveMs, saveNow])

  /* ================= 开章 ================= */
  const openChapter = useCallback(
    async (chapterId: number) => {
      if (savingRef.current) return
      if (chapterRef.current !== null && dirty) {
        await saveNow(true) // 切章前落盘（WPF 同语义）
      }
      setLoadingChapter(true)
      try {
        const doc = await bridge.call('ChapterDocument.Load', { chapterId })
        setChapter(doc)
        chapterRef.current = doc
        setSelectedChapterId(chapterId)
        setBody(doc.bodyText)
        bodyRef.current = doc.bodyText
        lastSavedRef.current = doc.bodyText
        setDirty(false)
        setSavedAt(null)
        setDiff(null)
        const anns = await bridge.call('ChapterDocument.GetAnnotations', { chapterId })
        setAnnotations(anns)
        applyWorkspaceStatus({ chapterTitle: doc.title, wordCount: doc.wordCount })
        // 树选中态展开所属卷
        if (doc.volumeId !== null) {
          setExpanded((prev) => new Set(prev).add(`v${doc.volumeId}`))
        } else {
          setExpanded((prev) => new Set(prev).add('unfiled'))
        }
        requestAnimationFrame(() => {
          const ta = editorRef.current
          if (ta) {
            ta.focus()
            ta.setSelectionRange(0, 0)
            setCaret({ line: 1, column: 1 })
          }
        })
      } catch (err) {
        showToast(`装载章节失败：${err instanceof Error ? err.message : '未知错误'}`)
      } finally {
        setLoadingChapter(false)
      }
    },
    [applyWorkspaceStatus, dirty, saveNow, showToast],
  )

  /* ================= 搜索结果消费（跨页跳转定位） ================= */
  useEffect(() => {
    if (searchJump === null) return
    const target = searchJump
    void (async () => {
      if (chapterRef.current?.chapterId !== target.chapterId) {
        await openChapter(target.chapterId)
      }
      setSearchJump(null)
      if (target.offset !== null) {
        const start = target.offset
        const end = target.offset + Math.max(target.length ?? 0, 0)
        requestAnimationFrame(() => {
          const ta = editorRef.current
          if (ta) {
            ta.focus()
            ta.setSelectionRange(start, end)
            setSelectionLength(end - start)
          }
        })
      }
    })()
    // openChapter 依赖脏检查，此 effect 仅由 searchJump 驱动
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [searchJump])

  /* ================= 正文变更 ================= */
  const updateBody = useCallback((next: string) => {
    bodyRef.current = next
    setBody(next)
    setDirty(true)
  }, [])

  const insertAtCaret = useCallback(
    (text: string) => {
      const ta = editorRef.current
      const start = ta?.selectionStart ?? bodyRef.current.length
      const end = ta?.selectionEnd ?? start
      const next = bodyRef.current.slice(0, start) + text + bodyRef.current.slice(end)
      updateBody(next)
      requestAnimationFrame(() => {
        if (!ta) return
        ta.focus()
        const pos = start + text.length
        ta.setSelectionRange(pos, pos)
        setCaret(caretInfo(next, pos))
      })
    },
    [updateBody],
  )

  /* ================= 一键排版（学习自番茄/作家助手：规范化全文） ================= */
  const askLayout = useCallback(() => {
    if (!body.trim()) {
      showToast('当前章节为空，无需排版')
      return
    }
    setConfirm({
      title: '一键排版',
      message:
        '将规范当前章节全文：去除每段首尾空格、连续空行合并为一个空行。该操作会重置撤销历史（建议先 Ctrl+S 保存），确定执行？',
      confirmText: '一键排版',
      onOk: () => {
        const normalized = body
          .split('\n')
          .map((line) => line.replace(/^[ \t\u3000]+/, '').replace(/[ \t\u3000]+$/, ''))
          .join('\n')
          .replace(/\n{3,}/g, '\n\n')
          .replace(/^\n+/, '')
          .replace(/\n+$/, '')
        updateBody(normalized)
        void saveNow(false)
        showToast('排版完成')
      },
    })
  }, [body, updateBody, saveNow, showToast])

  /* ================= 打字机滚动（学习自 NovelPad/iA Writer） ================= */
  const toggleTypewriter = useCallback(() => {
    setTypewriter((v) => {
      const next = !v
      localStorage.setItem('deskTypewriter', next ? '1' : '0')
      showToast(next ? '打字机滚动已开启：光标所在行保持居中' : '打字机滚动已关闭')
      return next
    })
  }, [showToast])

  useEffect(() => {
    if (!typewriter) return
    const follow = () => {
      const ta = editorRef.current
      if (!ta) return
      const line = ta.value.slice(0, ta.selectionStart).split('\n').length
      const lh = Number.parseFloat(getComputedStyle(ta).lineHeight) || 24
      const target = (line - 1) * lh - (ta.clientHeight - lh) / 2
      ta.scrollTop = Math.max(0, target)
    }
    window.addEventListener('keyup', follow)
    window.addEventListener('input', follow, true)
    return () => {
      window.removeEventListener('keyup', follow)
      window.removeEventListener('input', follow, true)
    }
  }, [typewriter])

  /* ================= 键盘 ================= */
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const ctrl = e.ctrlKey || e.metaKey
      if (ctrl && e.key.toLowerCase() === 's') {
        e.preventDefault()
        void saveNow(false)
        return
      }
      if (ctrl && e.altKey && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        askLayout()
        return
      }
      if (e.key === 'F11') {
        e.preventDefault()
        setImmersive((v) => !v)
        return
      }
      if (ctrl && e.key.toLowerCase() === 'f') {
        e.preventDefault()
        setFindOpen(true)
        setShowReplace(false)
        return
      }
      if (ctrl && e.key.toLowerCase() === 'h') {
        e.preventDefault()
        setFindOpen(true)
        setShowReplace(true)
        return
      }
      if (e.key === 'Escape') {
        if (prompt) setPrompt(null)
        else if (confirm) setConfirm(null)
        else if (exportOpen) setExportOpen(false)
        else if (versionOpen) setVersionOpen(false)
        else if (recycleOpen) setRecycleOpen(false)
        else if (immersive) setImmersive(false)
        else if (findOpen) setFindOpen(false)
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [saveNow, prompt, confirm, exportOpen, versionOpen, recycleOpen, immersive, findOpen, askLayout])

  /* ================= 树分组 ================= */
  const groups = useMemo(() => {
    const volumes = nodes.filter((n) => n.kind === 'Volume')
    const chapters = nodes.filter((n) => n.kind === 'Chapter')
    const unfiled = chapters.filter((c) => c.parentVolumeId === null)
    const keyword = treeSearch.trim().toLowerCase()
    const result: Array<{
      key: string
      title: string
      volumeId: number | null
      chapters: ChapterNodeDto[]
    }> = volumes.map((v) => ({
      key: `v${v.id}`,
      title: v.title,
      volumeId: v.id,
      chapters: chapters.filter((c) => c.parentVolumeId === v.id),
    }))
    result.push({ key: 'unfiled', title: '未分卷', volumeId: null, chapters: unfiled })
    return result
      .map((g) => {
        if (keyword === '') return g
        const volumeHit = g.title.toLowerCase().includes(keyword)
        const matched = g.chapters.filter((c) => c.title.toLowerCase().includes(keyword))
        if (!volumeHit && matched.length === 0) return null
        return { ...g, chapters: volumeHit ? g.chapters : matched }
      })
      .filter((g): g is NonNullable<typeof g> => g !== null)
  }, [nodes, treeSearch])

  /* ================= 新建/重命名/删除/排序 ================= */
  const createChapter = useCallback(
    (volumeId: number | null) => {
      setPrompt({
        title: '新建章',
        label: `章名（加入：${groups.find((g) => g.volumeId === volumeId)?.title ?? '未分卷'}）`,
        onOk: (value) => {
          void (async () => {
            try {
              const id = await bridge.call('ChapterTree.CreateChapter', {
                volumeId,
                title: value.trim(),
              })
              await loadTree()
              await openChapter(id)
              showToast(`已新建章「${value.trim()}」。`)
            } catch (err) {
              showToast(`新建章失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    [groups, loadTree, openChapter, showToast],
  )

  const createVolume = useCallback(() => {
    setPrompt({
      title: '新建卷',
      label: '卷名',
      onOk: (value) => {
        void (async () => {
          try {
            const id = await bridge.call('ChapterTree.CreateVolume', { title: value.trim() })
            setExpanded((prev) => new Set(prev).add(`v${id}`))
            await loadTree()
            showToast(`已新建卷「${value.trim()}」。`)
          } catch (err) {
            showToast(`新建卷失败：${err instanceof Error ? err.message : '未知错误'}`)
          }
        })()
      },
    })
  }, [loadTree, showToast])

  const renameNode = useCallback(
    (node: { kind: 'Volume' | 'Chapter'; id: number; title: string }) => {
      setPrompt({
        title: '重命名',
        label: '新名称',
        initial: node.title,
        onOk: (value) => {
          void (async () => {
            try {
              await bridge.call('ChapterTree.Rename', {
                kind: node.kind,
                id: node.id,
                newTitle: value.trim(),
              })
              await loadTree()
              if (node.kind === 'Chapter' && node.id === chapterRef.current?.chapterId) {
                setChapter((c) => (c ? { ...c, title: value.trim() } : c))
                chapterRef.current = chapterRef.current
                  ? { ...chapterRef.current, title: value.trim() }
                  : null
                applyWorkspaceStatus({ chapterTitle: value.trim() })
              }
            } catch (err) {
              showToast(`重命名失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    [applyWorkspaceStatus, loadTree, showToast],
  )

  const deleteNode = useCallback(
    (node: { kind: 'Volume' | 'Chapter'; id: number; title: string; childCount?: number }) => {
      setConfirm({
        title: node.kind === 'Chapter' ? '删除章节' : '删除卷',
        message:
          node.kind === 'Chapter'
            ? `将「${node.title}」移入回收站？版本与批注会保留，可在回收站恢复。`
            : `将卷「${node.title}」删除？卷下 ${node.childCount ?? 0} 个章节将转入「未分卷」，正文不会丢失。`,
        confirmText: node.kind === 'Chapter' ? '移入回收站' : '删除卷',
        danger: true,
        onOk: () => {
          void (async () => {
            try {
              await bridge.call('ChapterTree.DeleteToRecycle', {
                kind: node.kind,
                id: node.id,
              })
              if (node.kind === 'Chapter' && node.id === chapterRef.current?.chapterId) {
                clearChapter()
              }
              await loadTree()
              showToast(
                node.kind === 'Chapter'
                  ? `已删除「${node.title}」，可在回收站恢复。`
                  : `已删除卷「${node.title}」，${node.childCount ?? 0} 个章节已转入「未分卷」。`,
              )
            } catch (err) {
              showToast(`删除失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [loadTree, showToast],
  )

  const moveNode = useCallback(
    (node: ChapterNodeDto, direction: -1 | 1) => {
      const siblings =
        node.kind === 'Chapter'
          ? nodes
              .filter((n) => n.kind === 'Chapter' && n.parentVolumeId === node.parentVolumeId)
              .sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id)
          : nodes.filter((n) => n.kind === 'Volume').sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id)
      const index = siblings.findIndex((n) => n.id === node.id)
      const target = index + direction
      if (index < 0 || target < 0 || target >= siblings.length) {
        showToast(direction < 0 ? '已在最顶部。' : '已在最末尾。')
        return
      }
      // 交换位置后统一重编号（服务端只赋值不重算；重复 sort_order 时简单互换会无效）
      const ordered = [...siblings]
      const [moved] = ordered.splice(index, 1)
      ordered.splice(target, 0, moved)
      void (async () => {
        try {
          for (let i = 0; i < ordered.length; i++) {
            const item = ordered[i]
            if (item.sortOrder === i + 1) continue
            await bridge.call('ChapterTree.MoveReorder', {
              kind: item.kind,
              id: item.id,
              newVolumeId: item.kind === 'Chapter' ? item.parentVolumeId : null,
              newSortOrder: i + 1,
            })
          }
          await loadTree()
        } catch (err) {
          showToast(`移动失败：${err instanceof Error ? err.message : '未知错误'}`)
        }
      })()
    },
    [loadTree, nodes, showToast],
  )

  /* ================= 回收站 ================= */
  const openRecycle = useCallback(() => {
    setRecycleOpen(true)
    void (async () => {
      try {
        setRecycled(await bridge.call('ChapterDocument.ListRecycled'))
      } catch (err) {
        showToast(`读取回收站失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    })()
  }, [showToast])

  const restoreRecycled = useCallback(
    (item: ChapterDto) => {
      void (async () => {
        try {
          await bridge.call('ChapterTree.RestoreRecycled', { chapterId: item.id })
          setRecycled(await bridge.call('ChapterDocument.ListRecycled'))
          await loadTree()
          showToast(`已恢复「${item.title}」。`)
        } catch (err) {
          showToast(`恢复失败：${err instanceof Error ? err.message : '未知错误'}`)
        }
      })()
    },
    [loadTree, showToast],
  )

  const purgeRecycled = useCallback(
    (item: ChapterDto) => {
      setConfirm({
        title: '彻底删除',
        message: `将「${item.title}」从回收站彻底删除？该操作不可撤销，版本与批注一并清除。`,
        confirmText: '彻底删除',
        danger: true,
        onOk: () => {
          void (async () => {
            try {
              await bridge.call('ChapterTree.PurgeRecycled', { chapterId: item.id })
              setRecycled(await bridge.call('ChapterDocument.ListRecycled'))
              showToast(`已彻底删除「${item.title}」。`)
            } catch (err) {
              showToast(`彻底删除失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    [showToast],
  )

  /* ================= 批注 ================= */
  const addAnnotation = useCallback(() => {
    const ta = editorRef.current
    if (!ta || ta.selectionStart === ta.selectionEnd) {
      showToast('请先在正文中选中文字，再添加批注。')
      return
    }
    const start = ta.selectionStart
    const end = ta.selectionEnd
    const selected = bodyRef.current.slice(start, end)
    setPrompt({
      title: '添加批注',
      label: '批注内容',
      noteLabel: '类型（批注 / 高亮 / 疑问）默认批注',
      onOk: (value, kindText) => {
        const kind =
          kindText === '高亮' ? 'Highlight' : kindText === '疑问' ? 'Question' : 'Comment'
        const doc = chapterRef.current
        if (doc === null) return
        const item: AnnotationDto = {
          id: 0,
          chapterId: doc.chapterId,
          startOffset: start,
          endOffset: end - 1, // EndOffset 含终点（表 CHECK ≥Start；与 WPF/数据层同口径）
          selectedText: selected,
          noteText: value.trim(),
          kind,
          status: 'Open',
          degraded: false,
          contextBefore: bodyRef.current.slice(Math.max(0, start - 50), start),
          contextAfter: bodyRef.current.slice(end, end + 50),
          createdAtUtc: nowIso(),
          updatedAtUtc: nowIso(),
        }
        void (async () => {
          try {
            const saved = await bridge.call('ChapterDocument.SaveAnnotations', {
              chapterId: doc.chapterId,
              annotations: [...annotations, item],
            })
            setAnnotations(saved)
            setRightTab('annotations')
            showToast('批注已添加。')
          } catch (err) {
            showToast(`添加批注失败：${err instanceof Error ? err.message : '未知错误'}`)
          }
        })()
      },
    })
  }, [annotations, showToast])

  const toggleResolved = useCallback(
    (item: AnnotationDto) => {
      const doc = chapterRef.current
      if (doc === null) return
      const next: AnnotationDto[] = annotations.map((a) =>
        a.id === item.id
          ? { ...a, status: a.status === 'Resolved' ? 'Open' : 'Resolved', updatedAtUtc: nowIso() }
          : a,
      )
      void (async () => {
        try {
          setAnnotations(
            await bridge.call('ChapterDocument.SaveAnnotations', {
              chapterId: doc.chapterId,
              annotations: next,
            }),
          )
        } catch (err) {
          showToast(`更新失败：${err instanceof Error ? err.message : '未知错误'}`)
        }
      })()
    },
    [annotations, showToast],
  )

  const deleteAnnotation = useCallback(
    (item: AnnotationDto) => {
      setConfirm({
        title: '删除批注',
        message: '删除这条批注？该操作不可撤销。',
        confirmText: '删除',
        danger: true,
        onOk: () => {
          const doc = chapterRef.current
          if (doc === null) return
          void (async () => {
            try {
              setAnnotations(
                await bridge.call('ChapterDocument.SaveAnnotations', {
                  chapterId: doc.chapterId,
                  annotations: annotations.filter((a) => a.id !== item.id),
                }),
              )
              showToast('批注已删除。')
            } catch (err) {
              showToast(`删除失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    [annotations, showToast],
  )

  /* ================= 导出 ================= */
  const runExport = useCallback(() => {
    const doc = chapterRef.current
    if (doc === null) {
      showToast('请先选择章节。')
      return
    }
    if (exportPath.trim() === '') {
      showToast('请填写导出文件路径（绝对路径，含文件名）。')
      return
    }
    const volumeId = exportScope === 'volume' ? doc.volumeId : null
    const chapterIds = exportScope === 'chapter' ? [doc.chapterId] : null
    void (async () => {
      try {
        await saveNow(true)
        const result =
          exportFormat === 'md'
            ? await bridge.call('Export.Markdown', {
                volumeId,
                chapterIds,
                targetPath: exportPath.trim(),
              })
            : await bridge.call('Export.Txt', {
                volumeId,
                chapterIds,
                volumeSeparator: '════════ {0} ════════',
                encoding: exportEncoding,
                targetPath: exportPath.trim(),
              })
        setExportOpen(false)
        showToast(`导出完成：${result.chapterCount} 章 / ${result.fileBytes.toLocaleString()} 字节`)
      } catch (err) {
        showToast(`导出失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    })()
  }, [exportEncoding, exportFormat, exportPath, exportScope, saveNow, showToast])

  /* ================= 草稿另存到自选位置（v0.7.0） ================= */
  const saveDraftTo = useCallback(() => {
    const doc = chapterRef.current
    if (doc === null) {
      showToast('请先选择章节。')
      return
    }
    void (async () => {
      try {
        const path = await bridge.call('App.PickSaveFile', {
          title: '保存草稿到…',
          defaultName: `${doc.title}.txt`,
          filter: '文本文件 (*.txt)|*.txt|Markdown (*.md)|*.md',
        })
        if (!path) return
        await bridge.call('App.SaveTextFile', { path, content: bodyRef.current })
        showToast(`草稿已保存：${path}`)
      } catch (err) {
        showToast(`保存草稿失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    })()
  }, [showToast])

  const browseExportPath = useCallback(async () => {
    const ext = exportFormat === 'md' ? 'md' : 'txt'
    try {
      const path = await bridge.call('App.PickSaveFile', {
        title: '选择导出位置',
        defaultName: `${chapterRef.current?.title ?? '稿件'}.${ext}`,
        filter: exportFormat === 'md' ? 'Markdown (*.md)|*.md' : '文本文件 (*.txt)|*.txt',
      })
      if (path) setExportPath(path)
    } catch (err) {
      showToast(`选择位置失败：${err instanceof Error ? err.message : '未知错误'}`)
    }
  }, [exportFormat, showToast])

  const jumpToAnnotation = useCallback((item: AnnotationDto) => {
    requestAnimationFrame(() => {
      const ta = editorRef.current
      if (!ta) return
      ta.focus()
      // EndOffset 为含端点：选区终点 = end + 1
      ta.setSelectionRange(item.startOffset, item.endOffset + 1)
      setSelectionLength(item.endOffset - item.startOffset + 1)
      const { line, column } = caretInfo(bodyRef.current, item.startOffset)
      setCaret({ line, column })
    })
  }, [])

  /* ================= 素材 / 人物 ================= */
  const searchMaterials = useCallback(async () => {
    try {
      const list = await bridge.call('Material.Search', {
        keyword: matKeyword,
        tagNames: null,
        limit: 50,
      })
      setMaterials(list)
    } catch {
      setMaterials([])
    }
  }, [matKeyword])

  const searchEntries = useCallback(async () => {
    try {
      const list = await bridge.call('Entry.Search', {
        keyword: entryKeyword,
        entryType: null,
      })
      setEntries(list)
    } catch {
      setEntries([])
    }
  }, [entryKeyword])

  useEffect(() => {
    if (rightTab === 'materials') void searchMaterials()
  }, [rightTab, searchMaterials])

  useEffect(() => {
    if (rightTab === 'entries') void searchEntries()
  }, [rightTab, searchEntries])

  /* ================= 版本历史 ================= */
  const openVersions = useCallback(() => {
    const doc = chapterRef.current
    if (doc === null) {
      showToast('请先选择章节。')
      return
    }
    setVersionOpen(true)
    setDiff(null)
    void (async () => {
      try {
        const list = await bridge.call('ChapterDocument.ListVersions', {
          chapterId: doc.chapterId,
        })
        setVersions(list)
        setLeftVersion(list[0]?.id ?? null)
        setRightVersion(list[1]?.id ?? null)
      } catch (err) {
        showToast(`读取版本失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    })()
  }, [showToast])

  const saveSnapshot = useCallback(() => {
    const doc = chapterRef.current
    if (doc === null) return
    setPrompt({
      title: '保存当前版本',
      label: '快照名称',
      noteLabel: '备注（可选）',
      onOk: (value, note) => {
        void (async () => {
          try {
            await saveNow(true)
            await bridge.call('ChapterDocument.CreateVersion', {
              chapterId: doc.chapterId,
              body: bodyRef.current,
              name: value.trim(),
              note: note.trim(),
              source: 'Manual',
            })
            const list = await bridge.call('ChapterDocument.ListVersions', {
              chapterId: doc.chapterId,
            })
            setVersions(list)
            showToast(`已保存快照「${value.trim()}」。`)
          } catch (err) {
            showToast(`保存快照失败：${err instanceof Error ? err.message : '未知错误'}`)
          }
        })()
      },
    })
  }, [saveNow, showToast])

  const compareVersions = useCallback(() => {
    if (leftVersion === null || rightVersion === null || leftVersion === rightVersion) {
      showToast('请选择两个不同的版本。')
      return
    }
    void (async () => {
      try {
        setDiff(
          await bridge.call('ChapterDocument.Compare', {
            versionAId: leftVersion,
            versionBId: rightVersion,
          }),
        )
      } catch (err) {
        showToast(`对比失败：${err instanceof Error ? err.message : '未知错误'}`)
      }
    })()
  }, [leftVersion, rightVersion, showToast])

  const restoreVersion = useCallback(
    (version: VersionDto) => {
      setConfirm({
        title: '恢复历史版本',
        message: `目标版本：${version.name || version.source}（${version.wordCount} 字）\n\n当前正文将被替换，当前内容会先自动存为『恢复前快照』，恢复不会删除任何历史版本。`,
        confirmText: '恢复',
        onOk: () => {
          void (async () => {
            try {
              await bridge.call('ChapterDocument.RestoreVersion', { versionId: version.id })
              const doc = chapterRef.current
              if (doc !== null) {
                const fresh = await bridge.call('ChapterDocument.Load', {
                  chapterId: doc.chapterId,
                })
                setChapter(fresh)
                chapterRef.current = fresh
                setBody(fresh.bodyText)
                bodyRef.current = fresh.bodyText
                lastSavedRef.current = fresh.bodyText
                setDirty(false)
                const list = await bridge.call('ChapterDocument.ListVersions', {
                  chapterId: doc.chapterId,
                })
                setVersions(list)
                setDiff(null)
                applyWorkspaceStatus({ chapterTitle: fresh.title, wordCount: fresh.wordCount })
              }
              showToast('已恢复，恢复前内容已存为快照。')
            } catch (err) {
              showToast(`恢复失败：${err instanceof Error ? err.message : '未知错误'}`)
            }
          })()
        },
      })
    },
    [applyWorkspaceStatus, showToast],
  )

  /* ================= 查找替换 ================= */
  const matches = useMemo(() => {
    if (findText === '') return []
    const result: Array<{ start: number; end: number }> = []
    let index = 0
    while (index <= body.length) {
      const at = body.indexOf(findText, index)
      if (at < 0) break
      result.push({ start: at, end: at + findText.length })
      index = at + Math.max(findText.length, 1)
    }
    return result
  }, [body, findText])

  const selectMatch = useCallback((index: number) => {
    const ta = editorRef.current
    if (!ta || index < 0 || index >= matches.length) return
    const m = matches[index]
    ta.focus()
    ta.setSelectionRange(m.start, m.end)
    const { line, column } = caretInfo(bodyRef.current, m.start)
    setCaret({ line, column })
    setSelectionLength(m.end - m.start)
    setMatchIndex(index)
  }, [matches])

  const findNext = useCallback(
    (direction: 1 | -1) => {
      if (matches.length === 0) return
      const current = matchIndex >= 0 ? matchIndex : direction > 0 ? -1 : 0
      const next = (current + direction + matches.length) % matches.length
      selectMatch(next)
    },
    [matchIndex, matches.length, selectMatch],
  )

  const replaceCurrent = useCallback(() => {
    if (matchIndex < 0 || matchIndex >= matches.length) return
    const m = matches[matchIndex]
    updateBody(body.slice(0, m.start) + replaceText + body.slice(m.end))
  }, [body, matchIndex, matches, replaceText, updateBody])

  const replaceAll = useCallback(() => {
    if (findText === '') return
    updateBody(body.split(findText).join(replaceText))
    showToast(`已全部替换（${matches.length} 处）。`)
  }, [body, findText, matches.length, replaceText, showToast, updateBody])

  /* ================= 清空当前章 ================= */
  function clearChapter() {
    setChapter(null)
    chapterRef.current = null
    setSelectedChapterId(null)
    setBody('')
    bodyRef.current = ''
    lastSavedRef.current = ''
    setDirty(false)
    setAnnotations([])
    applyWorkspaceStatus({ chapterTitle: null, wordCount: null })
  }

  /* ================= 渲染 ================= */
  const filteredAnnotations = annotations.filter((a) =>
    annFilter === 'all' ? true : annFilter === 'open' ? a.status === 'Open' : a.status === 'Resolved',
  )
  const wordCount = countWords(body)

  /* ================= 冲刺计时器（学习自 NovelPad/小黑屋） ================= */
  const startSprint = useCallback(
    (minutes: number) => {
      setSprint({ endAt: Date.now() + minutes * 60000, base: countWords(bodyRef.current) })
      setSprintLeft(minutes * 60)
      setSprintOpen(false)
      showToast(`冲刺开始：${minutes} 分钟，写就完了！`)
    },
    [showToast],
  )
  const stopSprint = useCallback(() => {
    const delta = Math.max(0, countWords(bodyRef.current) - (sprint?.base ?? 0))
    setSprint(null)
    showToast(`冲刺结束：本次新增 ${delta} 字`)
  }, [sprint, showToast])
  useEffect(() => {
    if (!sprint) return
    const tick = () => {
      const left = Math.max(0, Math.round((sprint.endAt - Date.now()) / 1000))
      setSprintLeft(left)
      if (left <= 0) {
        const delta = Math.max(0, countWords(bodyRef.current) - sprint.base)
        setSprint(null)
        showToast(`冲刺结束：本次新增 ${delta} 字`)
      }
    }
    const t = setInterval(tick, 500)
    return () => clearInterval(t)
  }, [sprint, showToast])
  const isSaved = !dirty && !saving && savedAt !== null
  const saveStateText = saving ? '保存中…' : dirty ? '未保存' : isSaved ? `已保存 ${savedAt}` : ''

  if (projectName === null) {
    return (
      <div className={styles.page}>
        <div className={styles.emptyState}>
          <span className={styles.emptyIcon}><FileText size={26} aria-hidden /></span>
          <h2>尚未打开项目</h2>
          <p>请先在工作台打开或新建项目，写作台将载入其卷章结构。</p>
        </div>
      </div>
    )
  }

  const bodyEditor = (inImmersive: boolean) => (
    <textarea
      ref={editorRef}
      className={inImmersive ? styles.immersiveEditor : styles.editor}
      style={
        {
          fontFamily,
          fontSize: `${fontSize}px`,
          lineHeight,
          maxWidth: `${pageWidth}px`,
        } as CSSProperties
      }
      value={body}
      placeholder="从这里开始书写…"
      onChange={(e) => {
        updateBody(e.target.value)
        setCaret(caretInfo(e.target.value, e.target.selectionStart))
        setSelectionLength(e.target.selectionEnd - e.target.selectionStart)
      }}
      onSelect={(e) => {
        const ta = e.currentTarget
        setCaret(caretInfo(ta.value, ta.selectionStart))
        setSelectionLength(ta.selectionEnd - ta.selectionStart)
      }}
      spellCheck={false}
    />
  )

  return (
    <div className={`${styles.page} ${immersive ? styles.immersive : ''}`}>
      {!immersive && (
        <>
          {/* 页头 */}
          <header className={styles.header}>
            <div>
              <h1 className={styles.title}>
                <span className={styles.titleBar} aria-hidden />
                写作台
              </h1>
              <p className={styles.subtitle}>章节导航 · 正文纸面 · 批注与版本；Ctrl+S 保存，F11 沉浸写作。</p>
            </div>
            <div className={styles.toolbar}>
              <button type="button" className={styles.toolBtn} onClick={() => void saveNow(false)} title="保存（Ctrl+S）">
                <Save size={14} aria-hidden /> 保存
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                title="查找（Ctrl+F）"
                onClick={() => {
                  setFindOpen(true)
                  setShowReplace(false)
                }}
              >
                <Search size={14} aria-hidden /> 查找
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                title="替换（Ctrl+H）"
                onClick={() => {
                  setFindOpen(true)
                  setShowReplace(true)
                }}
              >
                <Replace size={14} aria-hidden /> 替换
              </button>
              <button type="button" className={styles.toolBtn} onClick={() => setExportOpen(true)}>
                <Download size={14} aria-hidden /> 导出
              </button>
              <button type="button" className={styles.toolBtn} onClick={saveDraftTo} title="把当前草稿保存到自选磁盘位置">
                <FileText size={14} aria-hidden /> 存草稿
              </button>
              <button type="button" className={styles.toolBtn} onClick={openVersions}>
                <History size={14} aria-hidden /> 版本历史
              </button>
              <button type="button" className={styles.toolBtn} onClick={() => setImmersive(true)} title="沉浸写作（F11）">
                <Maximize2 size={14} aria-hidden /> 沉浸 F11
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                title="打开浏览器侧栏（可查资料，不打断写作）"
                onClick={() => {
                  void bridge.call('App.BrowserToggle').catch(() => undefined)
                }}
              >
                <Globe size={14} aria-hidden /> 浏览器
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                onClick={askLayout}
                title="一键排版（Ctrl+Alt+K）：去除每段首尾空格、合并连续空行"
              >
                <Wand2 size={14} aria-hidden /> 一键排版
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                onClick={toggleTypewriter}
                title="打字机滚动：光标所在行保持屏幕居中"
                style={typewriter ? { borderColor: 'var(--color-accent)', color: 'var(--color-accent)' } : undefined}
              >
                <Keyboard size={14} aria-hidden /> 打字机{typewriter ? '开' : ''}
              </button>
              <button
                type="button"
                className={styles.toolBtn}
                onClick={() => (sprint ? stopSprint() : setSprintOpen(true))}
                title={sprint ? '点击结束冲刺' : '冲刺计时：限定时间内统计新增字数'}
                style={sprint ? { borderColor: 'var(--color-accent)', color: 'var(--color-accent)' } : undefined}
              >
                <Timer size={14} aria-hidden />{' '}
                {sprint
                  ? `${String(Math.floor(sprintLeft / 60)).padStart(2, '0')}:${String(sprintLeft % 60).padStart(2, '0')}（+${Math.max(0, countWords(bodyRef.current) - sprint.base)} 字）· 结束`
                  : '冲刺'}
              </button>
            </div>
          </header>

          <div
            className={`${styles.workspace} ${browserSidebarOpen ? styles.workspaceWithBrowser : ''}`}
          >
            {/* 左：章节目录 */}
            <aside className={styles.treePane}>
              <div className={styles.treeHead}>
                <span>章节目录</span>
                <span className={styles.treeHint}>拖拽排序可右键操作</span>
              </div>
              <div className={styles.treeSearchBox}>
                <Search size={14} aria-hidden className={styles.treeSearchIcon} />
                <input
                  className={styles.treeSearch}
                  placeholder="搜索章节…"
                  value={treeSearch}
                  onChange={(e) => setTreeSearch(e.target.value)}
                />
              </div>
              <div className={styles.treeScroll}>
                {groups.length === 0 && (
                  <p className={styles.treeEmpty}>没有匹配的章节。</p>
                )}
                {groups.map((group) => {
                  const isOpen = expanded.has(group.key) || treeSearch !== ''
                  return (
                    <div key={group.key} className={styles.treeGroup}>
                      <div className={styles.groupRow}>
                        <button
                          type="button"
                          className={styles.groupToggle}
                          onClick={() =>
                            setExpanded((prev) => {
                              const next = new Set(prev)
                              if (next.has(group.key)) next.delete(group.key)
                              else next.add(group.key)
                              return next
                            })
                          }
                          aria-label={isOpen ? '收起' : '展开'}
                        >
                          {isOpen ? <ChevronDown size={13} aria-hidden /> : <ChevronRight size={13} aria-hidden />}
                        </button>
                        <Folder size={13} aria-hidden className={styles.groupIcon} />
                        <span className={styles.groupTitle}>{group.title}</span>
                        <span className={styles.groupCount}>{group.chapters.length}</span>
                        {group.volumeId !== null && (
                          <span className={styles.groupActions}>
                            <button
                              type="button"
                              title="新建章"
                              onClick={() => createChapter(group.volumeId)}
                            >
                              <Plus size={13} aria-hidden />
                            </button>
                            <button
                              type="button"
                              title="重命名卷"
                              onClick={() =>
                                renameNode({ kind: 'Volume', id: group.volumeId!, title: group.title })
                              }
                            >
                              <PenLine size={12} aria-hidden />
                            </button>
                            <button
                              type="button"
                              title="删除卷"
                              onClick={() =>
                                deleteNode({
                                  kind: 'Volume',
                                  id: group.volumeId!,
                                  title: group.title,
                                  childCount: group.chapters.length,
                                })
                              }
                            >
                              <Trash2 size={12} aria-hidden />
                            </button>
                          </span>
                        )}
                      </div>
                      {isOpen &&
                        group.chapters.map((c) => (
                          <div
                            key={c.id}
                            className={`${styles.chapterRow} ${
                              selectedChapterId === c.id ? styles.chapterRowActive : ''
                            }`}
                            onClick={() => void openChapter(c.id)}
                          >
                            <span className={styles.statusDot} data-status={c.status ?? 'Draft'} />
                            <span className={styles.chapterTitle}>{c.title}</span>
                            <span className={styles.chapterWords}>{c.wordCount} 字</span>
                            <span className={styles.rowActions}>
                              <button
                                type="button"
                                title="更多"
                                onClick={(e) => {
                                  e.stopPropagation()
                                  setMenuFor(menuFor === `c${c.id}` ? null : `c${c.id}`)
                                }}
                              >
                                ⋯
                              </button>
                              {menuFor === `c${c.id}` && (
                                <span className={styles.rowMenu} onClick={(e) => e.stopPropagation()}>
                                  <button
                                    type="button"
                                    onClick={() => {
                                      setMenuFor(null)
                                      renameNode({ kind: 'Chapter', id: c.id, title: c.title })
                                    }}
                                  >
                                    重命名…
                                  </button>
                                  <button
                                    type="button"
                                    onClick={() => {
                                      setMenuFor(null)
                                      moveNode(c, -1)
                                    }}
                                  >
                                    上移
                                  </button>
                                  <button
                                    type="button"
                                    onClick={() => {
                                      setMenuFor(null)
                                      moveNode(c, 1)
                                    }}
                                  >
                                    下移
                                  </button>
                                  <button
                                    type="button"
                                    className={styles.menuDanger}
                                    onClick={() => {
                                      setMenuFor(null)
                                      deleteNode({ kind: 'Chapter', id: c.id, title: c.title })
                                    }}
                                  >
                                    删除…
                                  </button>
                                </span>
                              )}
                            </span>
                          </div>
                        ))}
                    </div>
                  )
                })}
              </div>
              <div className={styles.treeFooter}>
                <button type="button" onClick={() => createChapter(null)}>
                  ＋新建章
                </button>
                <button type="button" onClick={createVolume}>
                  ＋新建卷
                </button>
                <button type="button" onClick={openRecycle}>
                  <Trash2 size={13} aria-hidden /> 回收站
                </button>
              </div>
            </aside>

            {/* 中：正文 */}
            <section className={styles.editorPane}>
              {chapter !== null ? (
                <div className={styles.chapterBar}>
                  <span className={styles.chapterBarTitle}>{chapter.title}</span>
                  <span className={styles.statusChip}>{chapter.status === 'Draft' ? '草稿' : chapter.status}</span>
                  <span className={styles.chapterBarMeta}>{wordCount} 字</span>
                  <span className={`${styles.saveDot} ${dirty ? styles.saveDotDirty : ''}`} aria-hidden />
                  <span className={styles.saveText}>{saveStateText}</span>
                </div>
              ) : (
                <div className={styles.chapterBar}>
                  <span className={styles.chapterBarTitlePlaceholder}>未选择章节</span>
                </div>
              )}

              <div className={styles.paperArea}>
                {loadingChapter ? (
                  <div className={styles.loading}>正在载入章节…</div>
                ) : chapter !== null ? (
                  <>
                    {bodyEditor(false)}
                    {findOpen && (
                      <div className={styles.findBox}>
                        <div className={styles.findRow}>
                          <span className={styles.findLabel}>查找</span>
                          <input
                            autoFocus
                            value={findText}
                            onChange={(e) => setFindText(e.target.value)}
                            onKeyDown={(e) => {
                              if (e.key === 'Enter' && !e.nativeEvent.isComposing) {
                                e.preventDefault()
                                findNext(e.shiftKey ? -1 : 1)
                              }
                            }}
                            placeholder="输入关键词，Enter 定位"
                          />
                          <span className={styles.findCount}>
                            {matches.length > 0
                              ? `第 ${matchIndex >= 0 ? matchIndex + 1 : 1} / ${matches.length} 处`
                              : findText
                                ? '无匹配'
                                : ''}
                          </span>
                          <button type="button" onClick={() => findNext(-1)} aria-label="上一个">↑</button>
                          <button type="button" onClick={() => findNext(1)} aria-label="下一个">↓</button>
                          <button type="button" onClick={() => setFindOpen(false)} aria-label="关闭">
                            <X size={13} aria-hidden />
                          </button>
                        </div>
                        {showReplace && (
                          <div className={styles.findRow}>
                            <span className={styles.findLabel}>替换</span>
                            <input
                              value={replaceText}
                              onChange={(e) => setReplaceText(e.target.value)}
                              placeholder="替换为…"
                            />
                            <button type="button" onClick={replaceCurrent}>替换当前处</button>
                            <button type="button" className={styles.primarySmall} onClick={replaceAll}>
                              全部替换
                            </button>
                          </div>
                        )}
                      </div>
                    )}
                  </>
                ) : (
                  <div className={styles.emptyState}>
                    <span className={styles.emptyIcon}><PenLine size={26} aria-hidden /></span>
                    {nodes.length === 0 ? (
                      <>
                        <h2>项目还没有章节</h2>
                        <p>新建第一章开始写作；也可先建卷再归类章节。</p>
                        <button type="button" className={styles.primaryBtn} onClick={() => createChapter(null)}>
                          ＋新建第一章
                        </button>
                      </>
                    ) : (
                      <>
                        <h2>从左侧选择章节开始写作</h2>
                        <p>选中章节后将载入正文纸面；切章前未保存的修改会自动落盘。</p>
                      </>
                    )}
                  </div>
                )}
              </div>

              <footer className={styles.statusBar}>
                <span>字数 {wordCount} 字</span>
                <span>第 {caret.line} 行 · 第 {caret.column} 列</span>
                {selectionLength > 0 && <span>选中 {selectionLength} 字</span>}
                <span className={styles.statusSpacer} />
                {selectionLength > 0 && (
                  <button type="button" className={styles.statusAction} onClick={addAnnotation}>
                    添加批注
                  </button>
                )}
                <span>{saveStateText}</span>
              </footer>
            </section>

            {/* 右：辅助面板 */}
            <aside className={styles.sidePane}>
              <div className={styles.sideTabs}>
                <button
                  type="button"
                  className={rightTab === 'annotations' ? styles.sideTabActive : ''}
                  onClick={() => setRightTab('annotations')}
                >
                  批注
                </button>
                <button
                  type="button"
                  className={rightTab === 'materials' ? styles.sideTabActive : ''}
                  onClick={() => setRightTab('materials')}
                >
                  素材
                </button>
                <button
                  type="button"
                  className={rightTab === 'entries' ? styles.sideTabActive : ''}
                  onClick={() => setRightTab('entries')}
                >
                  人物
                </button>
              </div>

              {rightTab === 'annotations' && (
                <div className={styles.sideBody}>
                  <div className={styles.sideHead}>
                    <span>批注 ({annotations.length})</span>
                    <select
                      value={annFilter}
                      onChange={(e) => setAnnFilter(e.target.value as 'all' | 'open' | 'resolved')}
                    >
                      <option value="all">全部</option>
                      <option value="open">未解决</option>
                      <option value="resolved">已解决</option>
                    </select>
                  </div>
                  <div className={styles.sideScroll}>
                    {filteredAnnotations.length === 0 && (
                      <p className={styles.sideEmpty}>本章暂无批注：选中正文后点击「添加批注」。</p>
                    )}
                    {filteredAnnotations.map((a) => (
                      <div
                        key={a.id}
                        className={`${styles.annotationCard} ${a.status === 'Resolved' ? styles.annotationResolved : ''}`}
                      >
                        <div className={styles.annotationHead}>
                          <span className={styles.annotationKind}>
                            {a.kind === 'Highlight' ? '高亮' : a.kind === 'Question' ? '疑问' : a.kind === 'MaterialRef' ? '素材' : '批注'}
                          </span>
                          <span className={styles.annotationStatus}>
                            {a.status === 'Resolved' ? '已解决' : '未解决'}
                          </span>
                        </div>
                        <p className={styles.annotationNote}>{a.noteText || '（无批注内容）'}</p>
                        <p className={styles.annotationQuote}>「{a.selectedText}」</p>
                        <div className={styles.annotationActions}>
                          <button type="button" onClick={() => jumpToAnnotation(a)}>跳转</button>
                          <button type="button" onClick={() => toggleResolved(a)}>
                            {a.status === 'Resolved' ? '恢复未解决' : '标记已解决'}
                          </button>
                          <button type="button" className={styles.dangerText} onClick={() => deleteAnnotation(a)}>
                            删除
                          </button>
                        </div>
                      </div>
                    ))}
                  </div>
                  <button type="button" className={styles.primaryBtnFull} onClick={addAnnotation}>
                    ＋添加批注（选中正文后）
                  </button>
                </div>
              )}

              {rightTab === 'materials' && (
                <div className={styles.sideBody}>
                  <div className={styles.sideSearch}>
                    <Search size={13} aria-hidden />
                    <input
                      placeholder="搜索素材（标题含 / 内容含）…"
                      value={matKeyword}
                      onChange={(e) => setMatKeyword(e.target.value)}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter' && !e.nativeEvent.isComposing) void searchMaterials()
                      }}
                    />
                  </div>
                  <div className={styles.sideScroll}>
                    {materials.length === 0 && <p className={styles.sideEmpty}>没有匹配的素材。</p>}
                    {materials.map((m) => (
                      <div key={m.id} className={styles.insertItem}>
                        <span className={styles.insertTitle}>{m.title}</span>
                        <span className={styles.insertMeta}>{countWords(m.contentText)} 字</span>
                        <button type="button" onClick={() => insertAtCaret(m.contentText)}>
                          插入
                        </button>
                      </div>
                    ))}
                  </div>
                </div>
              )}

              {rightTab === 'entries' && (
                <div className={styles.sideBody}>
                  <div className={styles.sideSearch}>
                    <Search size={13} aria-hidden />
                    <input
                      placeholder="搜索词条（人物/地点/组织/物品/事件/概念）…"
                      value={entryKeyword}
                      onChange={(e) => setEntryKeyword(e.target.value)}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter' && !e.nativeEvent.isComposing) void searchEntries()
                      }}
                    />
                  </div>
                  <div className={styles.sideScroll}>
                    {entries.length === 0 && <p className={styles.sideEmpty}>没有匹配的词条。</p>}
                    {entries.map((e) => (
                      <div key={e.id} className={styles.insertItem}>
                        <span className={styles.insertTitle}>{e.name}</span>
                        <span className={styles.insertMeta}>{e.type}</span>
                        <button type="button" onClick={() => insertAtCaret(e.name)}>
                          插入
                        </button>
                      </div>
                    ))}
                  </div>
                </div>
              )}
            </aside>
          </div>
        </>
      )}

      {/* 沉浸写作（React 覆盖层，修复 WPF Popup 在混合宿主下不可用问题） */}
      {immersive && (
        <div className={styles.immersiveOverlay}>
          <div className={styles.immersiveTop}>
            <span className={styles.immersiveTitle}>{chapter?.title ?? '沉浸写作'}</span>
            <span className={styles.immersiveMeta}>
              {wordCount} 字 · {saveStateText || '未修改'}
            </span>
            <button type="button" onClick={() => setImmersive(false)}>
              <Minimize2 size={14} aria-hidden /> 退出沉浸（Esc / F11）
            </button>
          </div>
          <div className={styles.immersivePaper}>
            {chapter !== null ? bodyEditor(true) : (
              <p className={styles.immersiveHint}>请先在写作台选择章节。</p>
            )}
          </div>
          <div className={styles.immersiveBottom}>
            <span>字数 {wordCount} 字</span>
            <span>第 {caret.line} 行 · 第 {caret.column} 列</span>
            <span>{saveStateText}</span>
          </div>
        </div>
      )}

      {/* 回收站 */}
      {recycleOpen && (
        <div className={styles.modalMask} onClick={() => setRecycleOpen(false)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>回收站</h3>
              <button type="button" onClick={() => setRecycleOpen(false)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.modalHint}>章删除进回收站可恢复；卷删除为物理删除（章节转入未分卷）。</p>
            <div className={styles.modalList}>
              {recycled.length === 0 && <p className={styles.sideEmpty}>回收站为空。</p>}
              {recycled.map((item) => (
                <div key={item.id} className={styles.recycleRow}>
                  <span className={styles.recycleTitle}>{item.title}</span>
                  <span className={styles.recycleMeta}>{item.wordCount} 字</span>
                  <button type="button" onClick={() => restoreRecycled(item)}>恢复</button>
                  <button type="button" className={styles.dangerText} onClick={() => purgeRecycled(item)}>
                    彻底删除
                  </button>
                </div>
              ))}
            </div>
            <div className={styles.modalFoot}>
              <button type="button" onClick={() => setRecycleOpen(false)}>关闭</button>
            </div>
          </div>
        </div>
      )}

      {/* 版本历史 */}
      {versionOpen && (
        <div className={styles.modalMask} onClick={() => setVersionOpen(false)}>
          <div className={`${styles.modal} ${styles.modalWide}`} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>版本历史 · {chapter?.title ?? ''}</h3>
              <button type="button" onClick={() => setVersionOpen(false)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <div className={styles.versionToolbar}>
              <select value={leftVersion ?? ''} onChange={(e) => setLeftVersion(Number(e.target.value) || null)}>
                <option value="">左：选择版本</option>
                {versions.map((v) => (
                  <option key={v.id} value={v.id}>
                    {v.name || v.source} · {v.wordCount} 字 · {new Date(v.createdAtUtc).toLocaleString('zh-CN')}
                  </option>
                ))}
              </select>
              <span>⟷</span>
              <select value={rightVersion ?? ''} onChange={(e) => setRightVersion(Number(e.target.value) || null)}>
                <option value="">右：选择版本</option>
                {versions.map((v) => (
                  <option key={v.id} value={v.id}>
                    {v.name || v.source} · {v.wordCount} 字 · {new Date(v.createdAtUtc).toLocaleString('zh-CN')}
                  </option>
                ))}
              </select>
              <button type="button" className={styles.primarySmall} onClick={compareVersions}>
                执行对比
              </button>
              {diff !== null && (
                <button type="button" onClick={() => setDiff(null)}>清除对比</button>
              )}
              <button type="button" onClick={saveSnapshot}>保存当前版本…</button>
            </div>

            {diff !== null ? (
              <>
                <p className={styles.diffSummary}>
                  新增 {diff.wordsAdded} 字 · 删除 {diff.wordsDeleted} 字 · 修改 {diff.paragraphsModified} 段 · 净变化{' '}
                  {diff.netChange >= 0 ? `+${diff.netChange}` : diff.netChange} 字
                </p>
                <div className={styles.diffGrid}>
                  <div className={styles.diffHeader}>旧版本（左栏）</div>
                  <div className={styles.diffHeader}>新版本（右栏）</div>
                  {diff.segments.map((seg, i) => (
                    <div key={i} className={styles.diffRow}>
                      <div className={`${styles.diffCell} ${seg.kind === 'Deleted' ? styles.diffDeleted : seg.kind === 'Modified' ? styles.diffModified : ''}`}>
                        {seg.oldText || '　'}
                      </div>
                      <div className={`${styles.diffCell} ${seg.kind === 'Added' ? styles.diffAdded : seg.kind === 'Modified' ? styles.diffModified : ''}`}>
                        {seg.newText || '　'}
                      </div>
                    </div>
                  ))}
                </div>
              </>
            ) : (
              <div className={styles.modalList}>
                {versions.length === 0 && <p className={styles.sideEmpty}>该章还没有版本快照。</p>}
                {versions.map((v) => (
                  <div key={v.id} className={styles.versionRow}>
                    <span className={styles.versionName}>
                      {v.name || (v.source === 'PreRestore' ? '恢复前快照' : v.source === 'Auto' ? '自动' : '快照')}
                    </span>
                    <span className={styles.versionMeta}>
                      {new Date(v.createdAtUtc).toLocaleString('zh-CN')} · {v.wordCount} 字
                    </span>
                    <button type="button" onClick={() => restoreVersion(v)}>恢复</button>
                  </div>
                ))}
              </div>
            )}
            <div className={styles.modalFoot}>
              <button type="button" onClick={() => setVersionOpen(false)}>关闭</button>
            </div>
          </div>
        </div>
      )}

      {/* 导出 */}
      {exportOpen && (
        <div className={styles.modalMask} onClick={() => setExportOpen(false)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>导出稿件</h3>
              <button type="button" onClick={() => setExportOpen(false)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <div className={styles.exportGrid}>
              <label className={styles.modalLabel}>
                导出范围
                <select value={exportScope} onChange={(e) => setExportScope(e.target.value as typeof exportScope)}>
                  <option value="all">全部章节</option>
                  <option value="volume" disabled={chapter?.volumeId == null}>当前卷</option>
                  <option value="chapter" disabled={chapter === null}>当前章</option>
                </select>
              </label>
              <label className={styles.modalLabel}>
                格式
                <select value={exportFormat} onChange={(e) => setExportFormat(e.target.value as 'txt' | 'md')}>
                  <option value="txt">纯文本（TXT）</option>
                  <option value="md">Markdown（MD）</option>
                </select>
              </label>
              <label className={styles.modalLabel}>
                编码（TXT）
                <select
                  value={exportEncoding}
                  onChange={(e) => setExportEncoding(e.target.value as 'Utf8' | 'Gb18030')}
                  disabled={exportFormat === 'md'}
                >
                  <option value="Utf8">UTF-8（无 BOM）</option>
                  <option value="Gb18030">GB18030</option>
                </select>
              </label>
            </div>
            <label className={styles.modalLabel}>
              目标文件绝对路径
              <div className={styles.pathRow}>
                <input
                  value={exportPath}
                  onChange={(e) => setExportPath(e.target.value)}
                  placeholder="点击右侧「浏览…」选择保存位置，或直接粘贴绝对路径"
                />
                <button type="button" className={styles.toolBtn} onClick={() => void browseExportPath()}>
                  <Folder size={14} aria-hidden /> 浏览…
                </button>
              </div>
            </label>
            <div className={styles.modalFoot}>
              <button type="button" onClick={() => setExportOpen(false)}>取消</button>
              <button type="button" className={styles.primarySmall} onClick={runExport}>导出</button>
            </div>
          </div>
        </div>
      )}

      {/* 输入弹窗 */}
      {/* 冲刺时长选择弹窗（学习自 NovelPad sprint） */}
      {sprintOpen && (
        <div className={styles.modalMask} onClick={() => setSprintOpen(false)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>冲刺计时</h3>
              <button type="button" onClick={() => setSprintOpen(false)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.confirmMessage}>
              选定冲刺时长，期间实时统计本章节新增字数；时间到自动结束并汇报战果。
            </p>
            <div
              className={styles.modalFoot}
              style={{ justifyContent: 'center', gap: 'var(--space-sm)' }}
            >
              {[10, 15, 30].map((m) => (
                <button
                  key={m}
                  type="button"
                  className={styles.primarySmall}
                  onClick={() => startSprint(m)}
                >
                  {m} 分钟
                </button>
              ))}
            </div>
          </div>
        </div>
      )}
      {prompt && (
        <div className={styles.modalMask} onClick={() => setPrompt(null)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>{prompt.title}</h3>
              <button type="button" onClick={() => setPrompt(null)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <PromptBody prompt={prompt} onClose={() => setPrompt(null)} />
          </div>
        </div>
      )}

      {/* 确认弹窗 */}
      {confirm && (
        <div className={styles.modalMask} onClick={() => setConfirm(null)}>
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <div className={styles.modalHead}>
              <h3>{confirm.title}</h3>
              <button type="button" onClick={() => setConfirm(null)} aria-label="关闭">
                <X size={15} aria-hidden />
              </button>
            </div>
            <p className={styles.confirmMessage}>{confirm.message}</p>
            <div className={styles.modalFoot}>
              <button type="button" onClick={() => setConfirm(null)}>取消</button>
              <button
                type="button"
                className={confirm.danger ? styles.dangerBtn : styles.primarySmall}
                onClick={() => {
                  confirm.onOk()
                  setConfirm(null)
                }}
              >
                {confirm.confirmText ?? '确定'}
              </button>
            </div>
          </div>
        </div>
      )}

      {toast !== null && <div className={styles.toast}>{toast}</div>}
    </div>
  )
}

/** 提示输入弹窗体（独立组件保证输入态不被父级重渲染清空） */
function PromptBody({ prompt, onClose }: { prompt: PromptState; onClose: () => void }) {
  const [value, setValue] = useState(prompt.initial ?? '')
  const [note, setNote] = useState(prompt.initialNote ?? '')
  const ok = () => {
    if (value.trim() === '') return
    prompt.onOk(value, note)
    onClose()
  }
  return (
    <>
      <label className={styles.modalLabel}>
        {prompt.label}
        <input
          autoFocus
          value={value}
          onChange={(e) => setValue(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.nativeEvent.isComposing) {
              e.preventDefault()
              ok()
            }
          }}
        />
      </label>
      {prompt.noteLabel !== undefined && (
        <label className={styles.modalLabel}>
          {prompt.noteLabel}
          <input value={note} onChange={(e) => setNote(e.target.value)} />
        </label>
      )}
      <div className={styles.modalFoot}>
        <button type="button" onClick={onClose}>取消</button>
        <button type="button" className={styles.primarySmall} onClick={ok}>确定</button>
      </div>
    </>
  )
}