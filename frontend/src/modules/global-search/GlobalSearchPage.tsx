/**
 * 全局搜索页 —— 批次 2 真数据接入
 *
 * 数据来源：GlobalSearch.Search（C# IGlobalSearchService 12 域并行聚合，单域 2s 超时标注部分结果）。
 * 交互：
 * - 关键词输入 + 12 域筛选（默认全选，空选视为全选——与 C# 契约一致）；
 * - 结果按域分组渲染，命中片段高亮；
 * - 点击结果 → jumpToResult：跳转协议 = 先发 App.Navigate（宿主路由，AD-076；C# 白名单登记后生效，
 *   Mock/未登记时静默忽略 UnknownMethod）+ 本地 SPA 路由跳写作台并携带章节定位参数，
 *   同时把跳转意图写入 zustand（searchJump），写作台页装载时消费定位到命中偏移。
 */
import { useCallback, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import { CornerDownRight, Search, SearchX } from 'lucide-react'
import { bridge, SEARCH_DOMAINS } from '@/bridge'
import type {
  GlobalSearchHitDto,
  GlobalSearchResultDto,
  SearchDomain,
} from '@/bridge'
import { useAppStore } from '@/store/appStore'
import styles from './GlobalSearchPage.module.css'

/** 命中片段渲染：对命中关键词做高亮（纯前端展示，C# context 已含前后约 40 字符） */
function HighlightContext({ context, keyword }: { context: string; keyword: string }) {
  const kw = keyword.trim()
  if (kw === '') return <span className={styles.hitContext}>{context}</span>
  const parts: Array<{ text: string; hit: boolean }> = []
  const lower = context.toLowerCase()
  const lowerKw = kw.toLowerCase()
  let cursor = 0
  let idx = lower.indexOf(lowerKw)
  while (idx !== -1) {
    if (idx > cursor) parts.push({ text: context.slice(cursor, idx), hit: false })
    parts.push({ text: context.slice(idx, idx + kw.length), hit: true })
    cursor = idx + kw.length
    idx = lower.indexOf(lowerKw, cursor)
  }
  if (cursor < context.length) parts.push({ text: context.slice(cursor), hit: false })
  return (
    <span className={styles.hitContext}>
      {parts.map((p, i) =>
        p.hit ? (
          <mark className={styles.hitMark} key={i}>
            {p.text}
          </mark>
        ) : (
          <span key={i}>{p.text}</span>
        ),
      )}
    </span>
  )
}

export function GlobalSearchPage() {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const setSearchJump = useAppStore((s) => s.setSearchJump)

  const [keywordInput, setKeywordInput] = useState('')
  const [keyword, setKeyword] = useState('')
  const [selectedDomains, setSelectedDomains] = useState<Set<SearchDomain>>(
    () => new Set(SEARCH_DOMAINS.map((d) => d.value)),
  )
  const [result, setResult] = useState<GlobalSearchResultDto | null>(null)
  const [searching, setSearching] = useState(false)
  const [searchError, setSearchError] = useState<string | null>(null)

  /** 域筛选切换 */
  const toggleDomain = useCallback((value: SearchDomain) => {
    setSelectedDomains((prev) => {
      const next = new Set(prev)
      if (next.has(value)) next.delete(value)
      else next.add(value)
      return next
    })
  }, [])

  /** 执行搜索（空选视为全选；关键词空白不发请求） */
  const doSearch = useCallback(async () => {
    const kw = keywordInput.trim()
    if (kw === '' || searching) return
    setSearching(true)
    setSearchError(null)
    try {
      const domains =
        selectedDomains.size === SEARCH_DOMAINS.length ? null : [...selectedDomains]
      const res = await bridge.call('GlobalSearch.Search', {
        keyword: kw,
        domains,
        exactMatch: false,
        includeAlias: true,
        limit: 20,
      })
      setKeyword(kw)
      setResult(res)
    } catch (err) {
      // 未打开项目等宿主业务错误：展示话术并清空结果
      setSearchError(err instanceof Error ? err.message : '搜索失败')
      setResult(null)
    } finally {
      setSearching(false)
    }
  }, [keywordInput, selectedDomains, searching])

  /**
   * 点击结果跳转：
   * 1) 跳转协议第①步——发送 App.Navigate + 目标页参数（宿主路由已登记白名单：
   *    宿主窗口按 page 切层并回推 'app.navigate' 确认事件；Mock/异常静默忽略，
   *    不影响本地路由兜底）；
   * 2) 有可跳转章节的命中：写入 searchJump 意图并本地路由跳 /writing-desk。
   */
  const jumpToResult = useCallback(
    async (hit: GlobalSearchHitDto) => {
      const page = hit.chapterId !== null ? '/writing-desk' : '/global-search'
      try {
        // 批次 6：定位参数改平铺字段（宿主 C# NavigateParams 解析 chapterId/offset/length 并跳章定位）
        await bridge.call('App.Navigate', {
          page,
          chapterId: hit.chapterId ?? undefined,
          offset: hit.offset ?? undefined,
          length: hit.length ?? undefined,
        })
      } catch {
        // 静默：App.Navigate 尚未在 C# 白名单登记时返回 UnknownMethod，本地路由兜底生效
      }
      if (hit.chapterId !== null) {
        setSearchJump({
          chapterId: hit.chapterId,
          offset: hit.offset,
          length: hit.length,
          title: hit.title,
        })
        navigateVT('/writing-desk')
      }
    },
    [navigate, setSearchJump],
  )

  const hasSearched = result !== null
  const groupsWithHits = result?.groups.filter((g) => g.hits.length > 0) ?? []

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>全局搜索</h1>
      <p className={styles.description}>
        一处检索全部内容：正文、章节、批注、素材、词条、剧情卡、伏笔 12 域全文搜索。
      </p>

      {/* 搜索行：回车即搜 */}
      <div className={styles.searchRow}>
        <input
          className={styles.searchInput}
          value={keywordInput}
          onChange={(e) => setKeywordInput(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.nativeEvent.isComposing) void doSearch()
          }}
          placeholder="输入关键词（子串匹配；Ctrl+Shift+F 快速唤起）"
          aria-label="搜索关键词"
        />
        <button
          type="button"
          className={styles.searchBtn}
          disabled={searching || keywordInput.trim() === ''}
          onClick={() => void doSearch()}
        >
          <Search size={16} aria-hidden />
          {searching ? '搜索中…' : '搜索'}
        </button>
      </div>

      {/* 12 域筛选胶囊（默认全选；空选视为全选） */}
      <div className={styles.domainRow}>
        {SEARCH_DOMAINS.map((d) => (
          <button
            key={d.value}
            type="button"
            className={`${styles.domainChip} ${
              selectedDomains.has(d.value) ? styles.domainChipOn : ''
            }`}
            onClick={() => toggleDomain(d.value)}
          >
            {d.label}
          </button>
        ))}
      </div>

      {searchError !== null && (
        <p className={styles.resultSummary} style={{ color: 'var(--color-error)' }}>
          搜索失败：{searchError}
        </p>
      )}

      {/* 结果摘要 */}
      {hasSearched && !searching && (
        <p className={styles.resultSummary}>
          关键词「{result!.keyword}」共 {result!.totalHits} 处命中
          {groupsWithHits.length === 0 && '——换个关键词或检查域筛选试试'}
        </p>
      )}

      {/* 空态：尚未搜索 / 无命中 */}
      {!hasSearched && !searching && searchError === null && (
        <div className={styles.empty}>
          <Search size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>跨域检索你的整部作品</div>
          <span>输入关键词后按回车，结果将按域分组展示；点击可跳转的命中会直达对应章节位置。</span>
        </div>
      )}

      {/* 分组结果 */}
      {groupsWithHits.map((group) => (
        <section className={styles.group} key={group.domain}>
          <h2 className={styles.groupHeader}>
            {group.domainLabel}
            <span className={styles.hitCount}>{group.hits.length} 条</span>
            {group.partial && (
              <span className={`${styles.hitCount} ${styles.partialNote}`}>
                · 该域超时，结果不完整
              </span>
            )}
          </h2>
          {group.hits.map((hit) => (
            <button
              type="button"
              key={`${hit.objectId}-${hit.offset ?? 'na'}`}
              className={styles.hit}
              onClick={() => void jumpToResult(hit)}
            >
              <span className={styles.hitTitle}>
                {hit.title}
                {hit.chapterId !== null && (
                  <span className={styles.hitJumpable}>
                    <CornerDownRight size={13} aria-hidden />
                    跳转到章节
                  </span>
                )}
              </span>
              <HighlightContext context={hit.context} keyword={keyword} />
            </button>
          ))}
        </section>
      ))}

      {/* 搜索后无命中的兜底空态图标 */}
      {hasSearched && !searching && result!.totalHits === 0 && (
        <div className={styles.empty}>
          <SearchX size={40} className={styles.emptyIcon} aria-hidden />
          <div className={styles.emptyTitle}>没有找到相关内容</div>
          <span>试试更短的关键词，或展开全部 12 个搜索域。</span>
        </div>
      )}
    </div>
  )
}
