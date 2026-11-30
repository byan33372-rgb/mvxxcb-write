/**
 * 设定库页（列表视图 + 词条详情路由壳）—— 批次 3A 真数据接入 / 批次 4 路径路由启用
 *
 * 【路由说明】
 *   批次 3A 时 App.tsx 路由表不在授权改动范围，详情视图暂以查询参数深链承载
 *   （`/worldbuilding?entryId=<id>`）。批次 4 已解禁 App.tsx，现正式登记路径路由
 *   `worldbuilding/:id`，并保留 `?entryId=` 查询参数作为兼容回退——
 *   两处入口都能直达详情，刷新/深链安全（HashRouter，无服务端重写依赖）。
 *
 * 【列表数据流】
 *   Entry.Search(keyword, entryType)——C# 契约【空关键词返回空集】（设定库无全量列举接口，
 *   检索为唯一入口），故初始态呈现引导空态而非伪列表；类型过滤由六类页签承载。
 *
 * 【页签切换不叠影】
 *   与 WPF 版差异：本页六类页签是 React 条件渲染（selectedType state 驱动重渲染、
 *   单一 DOM 树替换），不存在 WPF 多 Panel 叠放可能产生的叠影问题。
 *
 * 【新建词条】Entry.Create（按类型预置模板字段）→ 成功后刷新列表并打开详情。
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import { useNavigate, useParams, useSearchParams } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import {
  AlertTriangle,
  BookOpen,
  Loader2,
  Plus,
  Search,
  SearchX,
  X,
} from 'lucide-react'
import { bridge, ENTRY_TYPE_LABELS } from '@/bridge'
import type { EntryDto, EntryTypeValue } from '@/bridge'
import { EntryDetailPage } from './EntryDetailPage'
import { errText, ModalShell, ToastWrap, useToasts } from './ui'
import styles from './WorldbuildingPage.module.css'

export function WorldbuildingPage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const [searchParams, setSearchParams] = useSearchParams()
  /* 路径参数（批次 4 正式路由 worldbuilding/:id） */
  const params = useParams<{ id?: string }>()

  /* 深链解析：优先路径段 :id，回退查询参数 ??entryId=（兼容批次 3 旧链接）；非法值按列表处理 */
  const entryIdRaw = params.id ?? searchParams.get('entryId')
  const entryId =
    entryIdRaw !== null && entryIdRaw !== undefined && /^\d+$/.test(entryIdRaw)
      ? Number(entryIdRaw)
      : null

  /* ---- 列表状态（详情↔列表切换时组件实例不卸载，筛选状态天然保持） ---- */
  const { toasts, toast } = useToasts()
  const [keywordInput, setKeywordInput] = useState('')
  const [selectedType, setSelectedType] = useState<EntryTypeValue | null>(null)
  const [entries, setEntries] = useState<EntryDto[] | null>(null)
  const [listLoading, setListLoading] = useState(false)
  const [listError, setListError] = useState<string | null>(null)
  const [searched, setSearched] = useState(false)
  /* 新建词条弹窗 */
  const [createOpen, setCreateOpen] = useState(false)
  const [createType, setCreateType] = useState<EntryTypeValue>('Character')
  const [createName, setCreateName] = useState('')
  const [createSummary, setCreateSummary] = useState('')
  const [creating, setCreating] = useState(false)

  /** ref 镜像最新检索条件（事件回刷 / 返回列表时免闭包过期） */
  const filterRef = useRef({ keyword: '', type: null as EntryTypeValue | null })

  /** 词条检索（关键词空白不发请求——C# 契约空关键词返回空集） */
  const loadEntries = useCallback(async (kw: string, type: EntryTypeValue | null) => {
    if (kw.trim() === '') {
      // 引导空态：设定库无全量列举接口
      setEntries(null)
      setSearched(false)
      setListError(null)
      return
    }
    filterRef.current = { keyword: kw, type }
    setListLoading(true)
    setListError(null)
    setSearched(true)
    try {
      setEntries(await bridge.call('Entry.Search', { keyword: kw, entryType: type }))
    } catch (err) {
      setEntries([])
      setListError(errText(err))
    } finally {
      setListLoading(false)
    }
  }, [])

  /* 关键词防抖（350ms）自动检索 */
  useEffect(() => {
    const timer = setTimeout(() => {
      void loadEntries(keywordInput.trim(), selectedType)
    }, 350)
    return () => clearTimeout(timer)
  }, [keywordInput, selectedType, loadEntries])

  /** 打开词条详情：路径路由深链（/worldbuilding/<id>，批次 4 正式启用） */
  const openDetail = useCallback(
    (id: number) => {
      navigate(`/worldbuilding/${id}`)
    },
    [navigate],
  )

  /** 返回列表：回列表路由（顺带清掉旧版 ?entryId= 参数 + 回刷，词条名可能已在详情页被改名） */
  const backToList = useCallback(() => {
    navigateVT('/worldbuilding')
    void loadEntries(filterRef.current.keyword, filterRef.current.type)
  }, [navigate, loadEntries])

  /** 新建词条：Entry.Create（按类型预置模板字段）→ 刷新 + 直开详情 */
  const doCreate = useCallback(async () => {
    const name = createName.trim()
    if (name === '') {
      toast('请输入词条名', 'warn')
      return
    }
    setCreating(true)
    try {
      const newId = await bridge.call('Entry.Create', {
        entryType: createType,
        name,
        summary: createSummary.trim(),
      })
      toast(`词条「${name}」已创建`)
      setCreateOpen(false)
      setCreateName('')
      setCreateSummary('')
      // 成功后刷新列表并打开详情（任务书指定流程）
      void loadEntries(filterRef.current.keyword, filterRef.current.type)
      openDetail(newId)
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setCreating(false)
    }
  }, [createType, createName, createSummary, toast, loadEntries, openDetail])

  /* ============ 详情视图分支（查询参数路由；组件实例不卸载、列表状态保持） ============ */
  if (entryId !== null) {
    return (
      <>
        <EntryDetailPage
          key={entryId}
          entryId={entryId}
          onBack={backToList}
          onDeleted={() => {
            setSearchParams({})
            void loadEntries(filterRef.current.keyword, filterRef.current.type)
          }}
        />
        <ToastWrap toasts={toasts} />
      </>
    )
  }

  /* ============ 列表视图 ============ */
  return (
    <div className={styles.page}>
      {/* 页头：标题 + 新建词条 */}
      <div className={styles.header}>
        <div>
          <h1 className={styles.title}>设定库</h1>
          <p className={styles.description}>
            人物 / 地点 / 组织 / 物品 / 事件 / 概念六类世界观词条的检索与维护。
          </p>
        </div>
        <button
          type="button"
          className={styles.primaryBtn}
          onClick={() => setCreateOpen(true)}
        >
          <Plus size={14} aria-hidden /> 新建词条
        </button>
      </div>

      {/* 搜索行 */}
      <div className={styles.searchRow}>
        <Search size={15} className={styles.searchIcon} aria-hidden />
        <input
          className={styles.searchInput}
          placeholder="检索词条名称、别名与设定全文（设定库以检索为唯一列举入口）"
          value={keywordInput}
          onChange={(e) => setKeywordInput(e.target.value)}
        />
        {keywordInput !== '' && (
          <button
            type="button"
            className={styles.iconBtn}
            title="清空关键词"
            onClick={() => setKeywordInput('')}
          >
            <X size={14} aria-hidden />
          </button>
        )}
      </div>

      {/* 六类页签（条件渲染，无叠影——React 重渲染替换 DOM，与 WPF 版差异见文件头说明） */}
      <div className={styles.typeTabs}>
        <button
          type="button"
          className={`${styles.typeTab} ${selectedType === null ? styles.typeTabOn : ''}`}
          onClick={() => setSelectedType(null)}
        >
          全部
        </button>
        {ENTRY_TYPE_LABELS.map((t) => (
          <button
            key={t.value}
            type="button"
            className={`${styles.typeTab} ${selectedType === t.value ? styles.typeTabOn : ''}`}
            onClick={() => setSelectedType(t.value)}
          >
            {t.label}
          </button>
        ))}
      </div>

      {/* 列表三态：加载 / 错误 / 引导空态与无命中 */}
      {listLoading && (
        <div className={styles.stateBox}>
          <Loader2 size={16} className={styles.spin} aria-hidden /> 检索中…
        </div>
      )}
      {listError !== null && (
        <div className={styles.stateBox}>
          <AlertTriangle size={16} aria-hidden /> {listError}
        </div>
      )}
      {!listLoading && listError === null && entries === null && (
        <div className={styles.stateBox}>
          <Search size={16} aria-hidden />
          输入关键词开始检索；支持名称、别名与介绍内容。
          （支持名称 / 别名 / 设定全文）。
        </div>
      )}
      {!listLoading && listError === null && searched && entries !== null && entries.length === 0 && (
        <div className={styles.stateBox}>
          <SearchX size={16} aria-hidden /> 没有命中的词条：换个关键词，或用「新建词条」补录。
        </div>
      )}

      {/* 词条行集：行 = 类型徽标 + 名称 + 摘要截断 */}
      <ul className={styles.entryList}>
        {(entries ?? []).map((en) => (
          <li key={en.id}>
            <button
              type="button"
              className={styles.entryRow}
              onClick={() => openDetail(en.id)}
            >
              <span className={styles.entryTypeBadge}>
                {ENTRY_TYPE_LABELS.find((t) => t.value === en.type)?.label ?? en.type}
              </span>
              <span className={styles.entryName}>{en.name}</span>
              <span className={styles.entrySummary}>{en.summary === '' ? '（无摘要）' : en.summary}</span>
            </button>
          </li>
        ))}
      </ul>

      <ToastWrap toasts={toasts} />

      {/* 新建词条弹窗：类型选择 + 名称（必填）+ 摘要（可选） */}
      {createOpen && (
        <ModalShell title="新建词条" onClose={() => setCreateOpen(false)}>
          <p className={styles.modalNote}>
            创建后按所选类型预置模板属性字段（C# 契约 Entry.CreateAsync，单事务 + FTS 同步）。
          </p>
          <div className={styles.createTypeRow}>
            {ENTRY_TYPE_LABELS.map((t) => (
              <button
                key={t.value}
                type="button"
                className={`${styles.typeTab} ${createType === t.value ? styles.typeTabOn : ''}`}
                onClick={() => setCreateType(t.value)}
              >
                {t.label}
              </button>
            ))}
          </div>
          <input
            className={styles.modalInput}
            autoFocus
            placeholder="词条名（必填）"
            value={createName}
            onChange={(e) => setCreateName(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && !e.nativeEvent.isComposing) void doCreate()
            }}
          />
          <textarea
            className={styles.modalTextarea}
            placeholder="一句话摘要（可选）"
            value={createSummary}
            onChange={(e) => setCreateSummary(e.target.value)}
          />
          <div className={styles.modalBtns}>
            <button
              type="button"
              className={styles.primaryBtn}
              disabled={creating || createName.trim() === ''}
              onClick={() => void doCreate()}
            >
              {creating && <Loader2 size={13} className={styles.spin} aria-hidden />}
              <BookOpen size={14} aria-hidden /> 创建
            </button>
            <button
              type="button"
              className={styles.ghostBtn}
              onClick={() => setCreateOpen(false)}
            >
              取消
            </button>
          </div>
        </ModalShell>
      )}
    </div>
  )
}
