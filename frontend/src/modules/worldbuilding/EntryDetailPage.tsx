/**
 * 词条详情页（设定库八区载荷）—— 批次 3A 真数据接入
 *
 * 【数据来源】
 *   - Entry.GetDetail（八区载荷：基本信息 + 别名 + 字段 + 图片 + 关系 + 参见 + 出场统计，一次往返）；
 *   - Entry.GetAppearance(includeCandidates=true)（出场章节 + 待确认候选提及，独立装载不阻塞主体）；
 *   - 关系列表直接取 detail.relations（GetDetail 已含 from+to 双向合并结果，免二次请求）。
 *
 * 【八区交互与接口状态（如实标注）】
 *   ① 基本信息（名称/摘要/介绍）→ Entry.Update（白名单内，null 列不变）；
 *   ② 属性字段按 value_type 渲染编辑控件（Text/MultiText/Number/Date/FuzzyDate 文本框、
 *      Bool 开关、Option 下拉、MultiOption 多选、EntryRef 只读）→ Entry.SaveField
 *      （批次 3A 前端先行、批次 4 已登记 C# 白名单；Number/Bool 格式仍先行本地校验）；
 *   ③ 别名增删 → Entry.AddAlias / Entry.RemoveAlias（批次 4 已登记 C# 白名单）；
 *   ④ 关系列表 + 添加（词条搜索选择器 + 关系类型下拉 + 双向勾选 + 自定义说明）+ 删除
 *      → Entry.AddRelation / Entry.RemoveRelation（批次 4 已登记 C# 白名单）；
 *   ⑤ 图片集 → detail.images（AssetService 未过桥：缩略图需宿主虚拟主机映射后直显，
 *      当前占位展示路径/尺寸/图注，如实标注）；
 *   ⑥ 待确认提及 → Mention.Confirm / Mention.Ignore（批次 4 已登记 C# 白名单）；
 *   ⑦ 出场章节（Confirmed 分组）→ 点击跳转：App.Navigate（宿主路由）+ 本地路由兜底
 *      + searchJump 意图（沿用全局搜索页既定跳转协议，写作台消费偏移定位）；
 *   ⑧ 删除词条 → 确认弹窗（影响面由详情数据实时估算：别名/字段值/关系/参见/提及/图片计数）
 *      → Entry.Delete（白名单内，返回服务端真实影响面回执）。
 *   说明：②③④⑥ 的调用方仍保留 UnknownMethod 容错分支（防御白名单回退），
 *   但正常路径不再预期该错误——批次 4 已把前端 87 项与 C# 白名单逐项对齐。
 */
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { makeNavigateVT } from '@/lib/navigateVT'
import {
  AlertTriangle,
  ArrowLeft,
  ArrowRight,
  Check,
  CornerDownRight,
  Image as ImageIcon,
  Loader2,
  Plus,
  Star,
  Trash2,
  UserX,
} from 'lucide-react'
import {
  bridge,
  ENTRY_RELATION_TYPES,
  ENTRY_TYPE_LABEL_MAP,
  FIELD_VALUE_TYPE_LABELS,
  relationTypeLabel,
} from '@/bridge'
import type {
  EntryDetailDto,
  EntryFieldDto,
  EntryDto,
  MentionDto,
} from '@/bridge'
import { useAppStore } from '@/store/appStore'
import { errText, ModalShell, ToastWrap, useToasts } from './ui'
import styles from './WorldbuildingPage.module.css'

/* =====================================================================================
 * 词条图片缩略图（批次 5）：宿主把 <项目目录>/attachments 映射为 https://assets.local/
 * 优先缩略图，缺失回退原图；加载失败（文件丢失/映射未就绪）显示占位图标，不弹错误。
 * ===================================================================================== */

/** 相对路径 → assets.local URL（保持目录层级，逐段编码，防空格/中文文件名破坏 URL） */
function assetUrl(projectDir: string, relPath: string): string {
  const encoded = relPath.split('/').map(encodeURIComponent).join('/')
  return `https://assets.local/${encodeURIComponent(projectDir)}/attachments/${encoded}`
}

/**
 * UTC 时间戳 → 本地日期（yyyy-MM-dd）。v0.7.2 修复：此前直接截取 UTC 字符串前 10 位，
 * 东八区用户在 20:00 后创建的词条会显示成"昨天"的日期。
 */
function formatUtcDate(isoUtc: string): string {
  const d = new Date(isoUtc)
  if (Number.isNaN(d.getTime())) return isoUtc.slice(0, 10)
  const y = d.getFullYear()
  const m = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return `${y}-${m}-${day}`
}

function EntryImageThumb({
  relPath,
  thumbRelPath,
  caption,
}: {
  relPath: string
  thumbRelPath: string | null
  caption: string
}) {
  // 宿主启动时把 <数据根>/projects 映射为 assets.local（映射必须早于页面加载才生效），
  // 前端按当前项目目录名拼 URL；项目路径未知时直接显示占位。
  const projectDbPath = useAppStore((s) => s.projectDbPath)
  const projectDir =
    projectDbPath === null
      ? null
      : projectDbPath.replace(/\\/g, '/').split('/').filter(Boolean).at(-2) ?? null

  // 三态源：缩略图 → 原图 → 占位（任一环节失败自动降级，最多两次尝试）
  const [stage, setStage] = useState<'thumb' | 'full' | 'failed'>(
    thumbRelPath === null ? 'full' : 'thumb',
  )
  if (stage === 'failed' || projectDir === null) {
    return (
      <div className={styles.imagePlaceholder}>
        <ImageIcon size={22} aria-hidden />
      </div>
    )
  }
  return (
    <img
      className={styles.imageThumb}
      src={assetUrl(projectDir, stage === 'thumb' && thumbRelPath !== null ? thumbRelPath : relPath)}
      alt={caption === '' ? '词条图片' : caption}
      loading="lazy"
      onError={() => setStage(stage === 'thumb' ? 'full' : 'failed')}
    />
  )
}

/* =====================================================================================
 * 属性字段控件：按 value_type 渲染（九值，AD-057）
 * ===================================================================================== */

/** 字段控件统一入参：当前草稿值 + 变更回调（由父级统一保存） */
function FieldControl({
  field,
  value,
  onChange,
  disabled,
}: {
  field: EntryFieldDto
  value: string
  onChange: (next: string) => void
  disabled: boolean
}) {
  const options = useMemo(
    () => field.optionsText.split('|').map((s) => s.trim()).filter((s) => s !== ''),
    [field.optionsText],
  )
  switch (field.valueType) {
    case 'Text':
    case 'FuzzyDate':
      return (
        <input
          className={styles.fieldInput}
          value={value}
          disabled={disabled}
          placeholder={field.isRequired ? '必填' : '未填写'}
          onChange={(e) => onChange(e.target.value)}
        />
      )
    case 'MultiText':
      return (
        <textarea
          className={styles.fieldTextarea}
          value={value}
          disabled={disabled}
          onChange={(e) => onChange(e.target.value)}
        />
      )
    case 'Number':
      return (
        <input
          className={styles.fieldInput}
          inputMode="decimal"
          value={value}
          disabled={disabled}
          placeholder="数值"
          onChange={(e) => onChange(e.target.value)}
        />
      )
    case 'Date':
      // 精确日期：ISO yyyy-MM-dd（字典序即时间序），原生日期控件
      return (
        <input
          className={styles.fieldInput}
          type="date"
          value={value}
          disabled={disabled}
          onChange={(e) => onChange(e.target.value)}
        />
      )
    case 'Option':
      return (
        <select
          className={styles.fieldSelect}
          value={value}
          disabled={disabled}
          onChange={(e) => onChange(e.target.value)}
        >
          <option value="">（未填写）</option>
          {options.map((op) => (
            <option key={op} value={op}>
              {op}
            </option>
          ))}
        </select>
      )
    case 'MultiOption':
      // 多选：value_text 竖线分隔多值（DB 约定）
      return (
        <div className={styles.multiOptionRow}>
          {options.map((op) => {
            const picked = value.split('|').map((s) => s.trim()).filter((s) => s !== '')
            const on = picked.includes(op)
            const next = on
              ? picked.filter((p) => p !== op).join('|')
              : [...picked, op].join('|')
            return (
              <button
                key={op}
                type="button"
                disabled={disabled}
                className={`${styles.optionChip} ${on ? styles.optionChipOn : ''}`}
                onClick={() => onChange(next)}
              >
                {op}
              </button>
            )
          })}
        </div>
      )
    case 'Bool':
      // 开关：value_text 仅 "0"/"1"（服务端校验口径）
      return (
        <button
          type="button"
          role="switch"
          aria-checked={value === '1'}
          disabled={disabled}
          className={`${styles.boolSwitch} ${value === '1' ? styles.boolSwitchOn : ''}`}
          onClick={() => onChange(value === '1' ? '0' : '1')}
        >
          <span className={styles.boolKnob} />
          <span className={styles.boolText}>{value === '1' ? '是' : '否'}</span>
        </button>
      )
    case 'EntryRef':
      // 词条引用：无引用选择器过桥，当前只读展示（如实标注）
      return <span className={styles.fieldRefText}>{value === '' ? '（未填写）' : value}</span>
    default:
      return <span className={styles.fieldRefText}>{value}</span>
  }
}

/* =====================================================================================
 * 主组件
 * ===================================================================================== */

export function EntryDetailPage({
  entryId,
  onBack,
  onDeleted,
}: {
  entryId: number
  onBack: () => void
  onDeleted: () => void
}) {
  const navigate = useNavigate()
  const navigateVT = makeNavigateVT(navigate)
  const setSearchJump = useAppStore((s) => s.setSearchJump)
  const { toasts, toast } = useToasts()

  /* ---- 详情主体 ---- */
  const [detail, setDetail] = useState<EntryDetailDto | null>(null)
  const [detailLoading, setDetailLoading] = useState(true)
  const [detailError, setDetailError] = useState<string | null>(null)

  /* ---- 基本信息（①） ---- */
  const [name, setName] = useState('')
  const [summary, setSummary] = useState('')
  const [detailText, setDetailText] = useState('')
  const [basicSaving, setBasicSaving] = useState(false)

  /* ---- 属性字段（②）草稿表 ---- */
  const [drafts, setDrafts] = useState<Record<number, string>>({})
  const [savingFieldId, setSavingFieldId] = useState<number | null>(null)

  /* ---- 别名（③） ---- */
  const [aliasInput, setAliasInput] = useState('')
  const [aliasBusy, setAliasBusy] = useState(false)

  /* ---- 关系（④）添加表单 ---- */
  const [relQuery, setRelQuery] = useState('')
  const [relResults, setRelResults] = useState<EntryDto[]>([])
  const [relTarget, setRelTarget] = useState<EntryDto | null>(null)
  const [relType, setRelType] = useState('Related')
  const [relText, setRelText] = useState('')
  const [relBidirectional, setRelBidirectional] = useState(false)
  const [relBusy, setRelBusy] = useState(false)

  /* ---- 提及与出场（⑥⑦） ---- */
  const [appearance, setAppearance] = useState<MentionDto[] | null>(null)
  const [appearanceError, setAppearanceError] = useState<string | null>(null)
  const [mentionBusyId, setMentionBusyId] = useState<number | null>(null)

  /* ---- 删除（⑧） ---- */
  const [deleteOpen, setDeleteOpen] = useState(false)
  const [deleting, setDeleting] = useState(false)

  /* ===================================================================================
   * 装载：详情八区（Entry.GetDetail）+ 出场提及（Entry.GetAppearance）
   * =================================================================================== */

  const loadDetail = useCallback(async () => {
    setDetailLoading(true)
    setDetailError(null)
    try {
      const d = await bridge.call('Entry.GetDetail', { entryId })
      setDetail(d)
      if (d) {
        // 详情到位后重置各编辑区草稿（避免旧词条残留）
        setName(d.name)
        setSummary(d.summary)
        setDetailText(d.detailText)
        const draftMap: Record<number, string> = {}
        for (const f of d.fields) draftMap[f.definitionId] = f.valueText
        setDrafts(draftMap)
      }
    } catch (err) {
      setDetail(null)
      setDetailError(errText(err))
    } finally {
      setDetailLoading(false)
    }
  }, [entryId])

  const loadAppearance = useCallback(async () => {
    setAppearanceError(null)
    try {
      setAppearance(
        await bridge.call('Entry.GetAppearance', { entryId, includeCandidates: true }),
      )
    } catch (err) {
      setAppearance([])
      setAppearanceError(errText(err))
    }
  }, [entryId])

  useEffect(() => {
    void loadDetail()
    void loadAppearance()
  }, [loadDetail, loadAppearance])

  /* ===================================================================================
   * ① 基本信息：Entry.Update（null 列不变；本页三列均有值才发请求，无变更不发）
   * =================================================================================== */

  const basicDirty =
    detail !== null && (name !== detail.name || summary !== detail.summary || detailText !== detail.detailText)

  const saveBasic = useCallback(async () => {
    if (detail === null || !basicDirty) return
    setBasicSaving(true)
    try {
      await bridge.call('Entry.Update', {
        entryId,
        name: name.trim() === '' ? null : name,
        summary,
        detailText,
      })
      toast('基本信息已保存')
      await loadDetail()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setBasicSaving(false)
    }
  }, [detail, basicDirty, entryId, name, summary, detailText, toast, loadDetail])

  /* ===================================================================================
   * ② 属性字段保存：Entry.SaveField（批次 4 已登记 C# 白名单；Number/Bool 本地先行校验）
   * =================================================================================== */

  const saveField = useCallback(
    async (field: EntryFieldDto, valueText: string) => {
      if (valueText === field.valueText) return // 未变更不落写
      // 客户端先行校验（与服务端 SaveFieldAsync 校验口径一致）
      if (field.valueType === 'Number' && valueText !== '' && !/^-?\d+(\.\d+)?$/.test(valueText)) {
        toast(`字段「${field.label}」需为数值（如 17 或 -3.5）`, 'warn')
        return
      }
      setSavingFieldId(field.definitionId)
      try {
        await bridge.call('Entry.SaveField', {
          entryId,
          definitionId: field.definitionId,
          valueText,
        })
        // 本地即时回写（服务端成功回执 null，无需整页重载）
        setDetail((prev) =>
          prev === null
            ? prev
            : {
                ...prev,
                fields: prev.fields.map((f) =>
                  f.definitionId === field.definitionId ? { ...f, valueText } : f,
                ),
              },
        )
      } catch (err) {
        toast(errText(err), 'err')
      } finally {
        setSavingFieldId(null)
      }
    },
    [entryId, toast],
  )

  /* ===================================================================================
   * ③ 别名增删：Entry.AddAlias / Entry.RemoveAlias（批次 4 已登记 C# 白名单）
   * =================================================================================== */

  const addAlias = useCallback(async () => {
    const text = aliasInput.trim()
    if (text === '') {
      toast('请输入别名文本', 'warn')
      return
    }
    setAliasBusy(true)
    try {
      await bridge.call('Entry.AddAlias', { entryId, aliasText: text })
      setAliasInput('')
      toast(`别名「${text}」已添加`)
      await loadDetail()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setAliasBusy(false)
    }
  }, [aliasInput, entryId, toast, loadDetail])

  const removeAlias = useCallback(
    async (aliasId: number, aliasText: string) => {
      try {
        await bridge.call('Entry.RemoveAlias', { aliasId })
        toast(`别名「${aliasText}」已删除`)
        await loadDetail()
      } catch (err) {
        toast(errText(err), 'err')
      }
    },
    [entryId, toast, loadDetail],
  )

  /* ===================================================================================
   * ③b 图片导入/删除（v0.7.3 补齐 React 迁移缺口）：App.PickOpenFile 选图 → Entry.AddImage
   *    （AssetService 白名单/大小校验、sha256 去重、缩略图）；Entry.RemoveImage 删除行并引用计数-1
   * =================================================================================== */

  const [imageBusy, setImageBusy] = useState(false)

  const addImage = useCallback(async () => {
    if (imageBusy) return
    try {
      const picked = await bridge.call('App.PickOpenFile', {
        title: '选择要导入的图片',
        filter: '图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif',
      })
      if (picked === null || picked === '') return
      setImageBusy(true)
      await bridge.call('Entry.AddImage', { entryId, filePath: picked })
      toast('图片已导入')
      await loadDetail()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setImageBusy(false)
    }
  }, [entryId, toast, loadDetail, imageBusy])

  const removeImage = useCallback(
    async (entryImageId: number) => {
      try {
        await bridge.call('Entry.RemoveImage', { entryImageId })
        toast('图片已删除')
        await loadDetail()
      } catch (err) {
        toast(errText(err), 'err')
      }
    },
    [toast, loadDetail],
  )

  /* ===================================================================================
   * ④ 关系：目标词条搜索选择器（Entry.Search 防抖）+ 添加/删除（批次 4 已登记 C# 白名单）
   * =================================================================================== */

  /* 关系目标搜索：350ms 防抖（Entry.Search 空关键词返回空集，见列表页说明） */
  useEffect(() => {
    if (relTarget !== null || relQuery.trim() === '') {
      setRelResults([])
      return
    }
    const timer = setTimeout(async () => {
      try {
        const rows = await bridge.call('Entry.Search', {
          keyword: relQuery.trim(),
          entryType: null,
        })
        // 排除自身（自环被 C# 拒绝）与已选目标
        setRelResults(rows.filter((r) => r.id !== entryId).slice(0, 8))
      } catch (err) {
        toast(errText(err), 'err')
      }
    }, 350)
    return () => clearTimeout(timer)
  }, [relQuery, relTarget, entryId, toast])

  const addRelation = useCallback(async () => {
    if (relTarget === null) {
      toast('请先选择关系目标词条', 'warn')
      return
    }
    if (relType === 'Custom' && relText.trim() === '') {
      toast('自定义关系必须填写关系说明', 'warn')
      return
    }
    setRelBusy(true)
    try {
      await bridge.call('Entry.AddRelation', {
        fromEntryId: entryId,
        toEntryId: relTarget.id,
        relType,
        relText: relText.trim(),
        bidirectional: relBidirectional,
      })
      toast('关系已添加')
      setRelTarget(null)
      setRelQuery('')
      setRelText('')
      setRelBidirectional(false)
      await loadDetail()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setRelBusy(false)
    }
  }, [relTarget, relType, relText, relBidirectional, entryId, toast, loadDetail])

  const removeRelation = useCallback(
    async (relationId: number) => {
      try {
        await bridge.call('Entry.RemoveRelation', { relationId })
        toast('关系已删除')
        await loadDetail()
      } catch (err) {
        toast(errText(err), 'err')
      }
    },
    [entryId, toast, loadDetail],
  )

  /* ===================================================================================
   * ⑥ 提及确认/忽略：Mention.Confirm / Mention.Ignore（批次 4 已登记 C# 白名单）
   * =================================================================================== */

  const handleMention = useCallback(
    async (mentionId: number, action: 'Confirm' | 'Ignore') => {
      setMentionBusyId(mentionId)
      try {
        await bridge.call(action === 'Confirm' ? 'Mention.Confirm' : 'Mention.Ignore', {
          mentionId,
        })
        toast(action === 'Confirm' ? '提及已确认（计入出场统计）' : '提及已忽略（不再入候选）')
        await loadAppearance()
        // v0.7.2 修复：确认/忽略后同步刷新详情计数（此前统计脚注 confirmedCount 等滞留旧值）
        await loadDetail()
      } catch (err) {
        toast(errText(err), 'err')
      } finally {
        setMentionBusyId(null)
      }
    },
    [toast, loadAppearance, loadDetail],
  )

  /* ===================================================================================
   * ⑦ 出场章节分组 + 跳转（App.Navigate + searchJump 意图，沿用全局搜索跳转协议）
   * =================================================================================== */

  /** Confirmed 提及按章节分组（保持 C# 卷章序返回顺序） */
  const appearanceGroups = useMemo(() => {
    const groups: Array<{ chapterId: number; chapterTitle: string; rows: MentionDto[] }> = []
    const byId = new Map<number, { chapterTitle: string; rows: MentionDto[] }>()
    for (const m of appearance ?? []) {
      if (m.status !== 'Confirmed') continue
      const hit = byId.get(m.chapterId)
      if (hit) hit.rows.push(m)
      else {
        const g = { chapterId: m.chapterId, chapterTitle: m.chapterTitle, rows: [m] }
        byId.set(m.chapterId, g)
        groups.push(g)
      }
    }
    return groups
  }, [appearance])

  /** 候选提及列表（⑥ 待确认区） */
  const candidateMentions = useMemo(
    () => (appearance ?? []).filter((m) => m.status === 'Candidate'),
    [appearance],
  )

  /** 点击出场章节跳转：宿主路由 + 本地路由兜底 + 写作台偏移定位意图 */
  const jumpToMention = useCallback(
    async (m: MentionDto) => {
      try {
        // 批次 6：定位参数改平铺字段（宿主 C# NavigateParams 解析 chapterId/offset/length 并跳章定位）
        await bridge.call('App.Navigate', {
          page: '/writing-desk',
          chapterId: m.chapterId,
          offset: m.startOffset,
          length: m.endOffset - m.startOffset,
        })
      } catch {
        // 静默：宿主路由未登记时 UnknownMethod，本地路由兜底生效
      }
      setSearchJump({
        chapterId: m.chapterId,
        offset: m.startOffset,
        length: m.endOffset - m.startOffset,
        title: `${detail?.name ?? '词条'} @ ${m.chapterTitle}`,
      })
      navigateVT('/writing-desk')
    },
    [detail, navigate, setSearchJump],
  )

  /* ===================================================================================
   * ⑧ 删除词条：确认弹窗（影响面由详情数据估算）→ Entry.Delete（白名单内，回执真实影响面）
   * =================================================================================== */

  /** 详情数据可得时的删除影响面估算（服务端回执为准，此处供弹窗先行展示） */
  const impactPreview = useMemo(() => {
    if (detail === null) return null
    return [
      { label: '别名', count: detail.aliases.length },
      { label: '字段值', count: detail.fields.filter((f) => f.valueText !== '').length },
      { label: '语义关系', count: detail.relations.length },
      { label: '参见链接', count: detail.links.length },
      { label: '正文提及', count: detail.confirmedCount + detail.candidateCount },
      { label: '图片', count: detail.images.length },
    ]
  }, [detail])

  const doDelete = useCallback(async () => {
    setDeleting(true)
    try {
      const impact = await bridge.call('Entry.Delete', { entryId })
      toast(
        impact
          ? `词条「${impact.name}」已删除（别名 ${impact.aliasCount} / 关系 ${impact.relationCount} / 提及 ${impact.mentionCount} 处一并清理）`
          : '词条已删除',
      )
      setDeleteOpen(false)
      onDeleted()
    } catch (err) {
      toast(errText(err), 'err')
    } finally {
      setDeleting(false)
    }
  }, [entryId, toast, onDeleted])

  /* ===================================================================================
   * 渲染
   * =================================================================================== */

  return (
    <div className={styles.detailPage}>
      {/* 详情头：返回 + 类型徽标 + 词条名 + 删除 */}
      <div className={styles.detailTop}>
        <button type="button" className={styles.ghostBtn} onClick={onBack}>
          <ArrowLeft size={14} aria-hidden /> 返回列表
        </button>
        {detail !== null && (
          <>
            <span className={styles.entryTypeBadge}>
              {ENTRY_TYPE_LABEL_MAP[detail.type as keyof typeof ENTRY_TYPE_LABEL_MAP] ?? detail.type}
            </span>
            <h1 className={styles.detailName}>{detail.name}</h1>
            {detail.favorite && <Star size={15} className={styles.starOn} aria-hidden />}
          </>
        )}
        <div className={styles.detailTopSpacer} />
        <button
          type="button"
          className={styles.dangerGhostBtn}
          onClick={() => setDeleteOpen(true)}
        >
          <Trash2 size={14} aria-hidden /> 删除词条
        </button>
      </div>

      {/* 详情主体三态 */}
      {detailLoading && (
        <div className={styles.stateBox}>
          <Loader2 size={16} className={styles.spin} aria-hidden /> 词条详情装载中…
        </div>
      )}
      {detailError !== null && (
        <div className={styles.stateBox}>
          <AlertTriangle size={16} aria-hidden /> {detailError}
        </div>
      )}
      {!detailLoading && detailError === null && detail === null && (
        <div className={styles.stateBox}>
          暂无可展示的词条详情。
        </div>
      )}

      {detail !== null && (
        <div className={styles.detailBody}>
          {/* ===== ① 基本信息 ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>基本信息</h2>
            <div className={styles.basicGrid}>
              <label className={styles.fieldLabel}>
                名称
                <input
                  className={styles.fieldInput}
                  value={name}
                  onChange={(e) => setName(e.target.value)}
                />
              </label>
              <label className={styles.fieldLabel}>
                摘要
                <input
                  className={styles.fieldInput}
                  value={summary}
                  onChange={(e) => setSummary(e.target.value)}
                />
              </label>
            </div>
            <label className={styles.fieldLabel}>
              介绍
              <textarea
                className={styles.fieldTextarea}
                rows={6}
                value={detailText}
                onChange={(e) => setDetailText(e.target.value)}
              />
            </label>
            <div className={styles.zoneActions}>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={!basicDirty || basicSaving}
                onClick={() => void saveBasic()}
              >
                {basicSaving && <Loader2 size={13} className={styles.spin} aria-hidden />}
                保存基本信息
              </button>
              <span className={styles.metaText}>
                创建于 {formatUtcDate(detail.createdAtUtc)} · 更新于 {formatUtcDate(detail.updatedAtUtc)}
              </span>
            </div>
          </section>

          {/* ===== ② 属性字段（value_type 渲染；SaveField 已于批次 4 登记 C# 白名单） ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              属性字段
              <span className={styles.zoneCount}>（{detail.fields.length}）</span>
            </h2>
            <p className={styles.apiNote}>
              修改后自动保存；数字、开关等字段会先校验格式，填写有误会就地提示。
            </p>
            <div className={styles.fieldList}>
              {detail.fields.map((f) => (
                <div
                  key={f.definitionId}
                  className={`${styles.fieldRow} ${f.isArchived ? styles.fieldRowArchived : ''}`}
                >
                  <div className={styles.fieldHead}>
                    <span className={styles.fieldName}>{f.label}</span>
                    <span className={styles.fieldValueType}>
                      {FIELD_VALUE_TYPE_LABELS[f.valueType] ?? f.valueType}
                    </span>
                    {f.isRequired && <span className={styles.fieldRequired}>必填</span>}
                    {f.isArchived && <span className={styles.fieldArchived}>已停用</span>}
                    {savingFieldId === f.definitionId && (
                      <Loader2 size={12} className={styles.spin} aria-hidden />
                    )}
                  </div>
                  <FieldControl
                    field={f}
                    value={drafts[f.definitionId] ?? f.valueText}
                    disabled={savingFieldId === f.definitionId}
                    onChange={(next) => {
                      setDrafts((prev) => ({ ...prev, [f.definitionId]: next }))
                      // 即时型控件（Bool/Option/MultiOption）变更即保存；文本类在失焦时保存
                      if (['Bool', 'Option', 'MultiOption'].includes(f.valueType)) {
                        void saveField(f, next)
                      }
                    }}
                  />
                  {['Text', 'MultiText', 'Number', 'Date', 'FuzzyDate'].includes(f.valueType) && (
                    <div className={styles.fieldSaveRow}>
                      <button
                        type="button"
                        className={styles.tagAddBtn}
                        onClick={() => void saveField(f, drafts[f.definitionId] ?? f.valueText)}
                      >
                        保存
                      </button>
                    </div>
                  )}
                </div>
              ))}
              {detail.fields.length === 0 && (
                <div className={styles.hintBox}>该类型未定义属性字段</div>
              )}
            </div>
          </section>

          {/* ===== ③ 别名 ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              别名
              <span className={styles.zoneCount}>（{detail.aliases.length}）</span>
            </h2>
            <p className={styles.apiNote}>
              别名同样参与正文提及识别；单字别名仅登记，不参与自动扫描。
            </p>
            <div className={styles.aliasRow}>
              {detail.aliases.map((a) => (
                <span key={a.id} className={styles.aliasChip}>
                  {a.aliasText}
                  <button
                    type="button"
                    className={styles.aliasRemove}
                    title="删除别名"
                    onClick={() => void removeAlias(a.id, a.aliasText)}
                  >
                    ×
                  </button>
                </span>
              ))}
              {detail.aliases.length === 0 && (
                <span className={styles.hintBoxInline}>暂无别名</span>
              )}
            </div>
            <div className={styles.aliasForm}>
              <input
                className={styles.fieldInput}
                placeholder="新别名"
                value={aliasInput}
                onChange={(e) => setAliasInput(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && !e.nativeEvent.isComposing) void addAlias()
                }}
              />
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={aliasBusy || aliasInput.trim() === ''}
                onClick={() => void addAlias()}
              >
                {aliasBusy && <Loader2 size={13} className={styles.spin} aria-hidden />}
                <Plus size={13} aria-hidden /> 添加
              </button>
            </div>
          </section>

          {/* ===== ④ 语义关系 ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              语义关系
              <span className={styles.zoneCount}>（{detail.relations.length}）</span>
            </h2>
            <p className={styles.apiNote}>
              关系双向去重、禁止自环；勾选「对称关系」会同时建立反向关系。
            </p>
            <ul className={styles.relationList}>
              {detail.relations.map((r) => (
                <li key={r.id} className={styles.relationRow}>
                  <span className={styles.relationNames}>
                    {r.fromName}
                    <span className={styles.relationArrow}>
                      {r.bidirectional ? ' ↔ ' : r.isOutgoing ? ' → ' : ' ← '}
                    </span>
                    {r.toName}
                    {!r.isOutgoing && <span className={styles.relationFlag}>（反向查得）</span>}
                  </span>
                  <span className={styles.relationType}>
                    {relationTypeLabel(r.relType)}
                    {r.relText !== '' && `：${r.relText}`}
                  </span>
                  <button
                    type="button"
                    className={styles.iconBtn}
                    title="删除关系"
                    onClick={() => void removeRelation(r.id)}
                  >
                    <Trash2 size={13} aria-hidden />
                  </button>
                </li>
              ))}
              {detail.relations.length === 0 && (
                <li className={styles.hintBox}>暂无关系，可用下方表单添加。</li>
              )}
            </ul>
            {/* 添加关系表单：目标词条搜索选择器 + 关系类型下拉 + 双向勾选 + 自定义说明 */}
            <div className={styles.relationForm}>
              <div className={styles.relTargetBox}>
                {relTarget === null ? (
                  <>
                    <input
                      className={styles.fieldInput}
                      placeholder="搜索要关联的词条…"
                      value={relQuery}
                      onChange={(e) => setRelQuery(e.target.value)}
                    />
                    {relResults.length > 0 && (
                      <ul className={styles.relDropdown}>
                        {relResults.map((r) => (
                          <li key={r.id}>
                            <button
                              type="button"
                              className={styles.relOption}
                              onClick={() => {
                                setRelTarget(r)
                                setRelResults([])
                              }}
                            >
                              <span className={styles.entryTypeBadge}>
                                {ENTRY_TYPE_LABEL_MAP[r.type as keyof typeof ENTRY_TYPE_LABEL_MAP] ??
                                  r.type}
                              </span>
                              {r.name}
                            </button>
                          </li>
                        ))}
                      </ul>
                    )}
                  </>
                ) : (
                  <span className={styles.relTargetPicked}>
                    目标：
                    <span className={styles.entryTypeBadge}>
                      {ENTRY_TYPE_LABEL_MAP[relTarget.type as keyof typeof ENTRY_TYPE_LABEL_MAP] ??
                        relTarget.type}
                    </span>
                    {relTarget.name}
                    <button
                      type="button"
                      className={styles.tagAddBtn}
                      onClick={() => setRelTarget(null)}
                    >
                      重选
                    </button>
                  </span>
                )}
              </div>
              <select
                className={styles.fieldSelect}
                value={relType}
                onChange={(e) => setRelType(e.target.value)}
              >
                {ENTRY_RELATION_TYPES.map((t) => (
                  <option key={t.value} value={t.value}>
                    {t.label}
                  </option>
                ))}
              </select>
              <input
                className={styles.fieldInput}
                placeholder={relType === 'Custom' ? '关系说明（自定义必填）' : '关系说明（可选）'}
                value={relText}
                onChange={(e) => setRelText(e.target.value)}
              />
              <label className={styles.checkLabel}>
                <input
                  type="checkbox"
                  checked={relBidirectional}
                  onChange={(e) => setRelBidirectional(e.target.checked)}
                />
                对称关系
              </label>
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={relBusy || relTarget === null}
                onClick={() => void addRelation()}
              >
                {relBusy && <Loader2 size={13} className={styles.spin} aria-hidden />}
                <Plus size={13} aria-hidden /> 添加关系
              </button>
            </div>
          </section>

          {/* ===== ⑤ 图片集（批次 5：宿主把项目 attachments/ 映射为 assets.local 虚拟主机） ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              图片集
              <span className={styles.zoneCount}>（{detail.images.length}）</span>
              <button
                type="button"
                className={styles.ghostBtn}
                disabled={imageBusy}
                onClick={() => void addImage()}
              >
                <Plus size={13} aria-hidden />
                {imageBusy ? '导入中…' : '添加图片'}
              </button>
            </h2>
            <p className={styles.apiNote}>
              支持 PNG/JPG/WebP/GIF（≤20MB）；同图自动去重，导入后自动生成缩略图；加载失败时显示占位图。
            </p>
            <div className={styles.imageGrid}>
              {detail.images.map((img) => (
                <figure key={img.id} className={styles.imageCard}>
                  <EntryImageThumb
                    relPath={img.relPath}
                    thumbRelPath={img.thumbRelPath}
                    caption={img.caption}
                  />
                  <figcaption className={styles.imageCaption}>
                    {img.caption === '' ? '（无图注）' : img.caption}
                  </figcaption>
                  <div className={styles.imageMeta} title={img.relPath}>
                    {img.relPath}
                    {img.width !== null && img.height !== null
                      ? ` · ${img.width}×${img.height}`
                      : ''}
                    {img.thumbRelPath === null ? ' · 缩略图缺失' : ''}
                  </div>
                  <button
                    type="button"
                    className={styles.ghostBtn}
                    onClick={() => void removeImage(img.id)}
                  >
                    删除图片
                  </button>
                </figure>
              ))}
              {detail.images.length === 0 && (
                <div className={styles.hintBox}>
                  暂无图片。点击上方「添加图片」从磁盘导入（PNG/JPG/WebP/GIF）。
                </div>
              )}
            </div>
          </section>

          {/* ===== ⑥ 待确认提及 ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              待确认提及
              <span className={styles.zoneCount}>（{candidateMentions.length}）</span>
            </h2>
            <p className={styles.apiNote}>
              正文中出现的名称会先列为候选：确认后计入出场统计，忽略后不再提示。
            </p>
            {appearanceError !== null && <div className={styles.errorBox}>{appearanceError}</div>}
            <ul className={styles.mentionList}>
              {candidateMentions.map((m) => (
                <li key={m.id} className={styles.mentionRow}>
                  <div className={styles.mentionHead}>
                    <UserX size={13} aria-hidden />
                    <span className={styles.mentionChapter}>{m.chapterTitle}</span>
                    <span className={styles.mentionOffset}>
                      偏移 {m.startOffset}–{m.endOffset}
                    </span>
                    <div className={styles.mentionActions}>
                      <button
                        type="button"
                        className={styles.confirmBtn}
                        disabled={mentionBusyId === m.id}
                        onClick={() => void handleMention(m.id, 'Confirm')}
                      >
                        <Check size={13} aria-hidden /> 确认
                      </button>
                      <button
                        type="button"
                        className={styles.ignoreBtn}
                        disabled={mentionBusyId === m.id}
                        onClick={() => void handleMention(m.id, 'Ignore')}
                      >
                        忽略
                      </button>
                    </div>
                  </div>
                  <div className={styles.mentionContext}>
                    {m.contextBefore}
                    <mark className={styles.mentionMark}>{m.matchedText}</mark>
                    {m.contextAfter}
                  </div>
                </li>
              ))}
              {candidateMentions.length === 0 && appearance !== null && (
                <li className={styles.hintBox}>暂无待确认的提及。</li>
              )}
            </ul>
          </section>

          {/* ===== ⑦ 出场章节 ===== */}
          <section className={styles.zone}>
            <h2 className={styles.zoneTitle}>
              出场章节
              <span className={styles.zoneCount}>（{appearanceGroups.length} 章）</span>
            </h2>
            <p className={styles.apiNote}>
              按章节顺序汇总已确认的出场位置；点击可跳转到正文首次提及处。
            </p>
            <ul className={styles.appearanceList}>
              {appearanceGroups.map((g) => {
                const first = g.rows[0]
                return (
                  <li key={g.chapterId}>
                    <button
                      type="button"
                      className={styles.appearanceRow}
                      onClick={() => void jumpToMention(first)}
                      title="跳转写作台并定位首次提及"
                    >
                      <CornerDownRight size={13} aria-hidden />
                      <span className={styles.appearanceChapter}>{g.chapterTitle}</span>
                      <span className={styles.appearanceCount}>{g.rows.length} 处提及</span>
                      <ArrowRight size={13} aria-hidden />
                    </button>
                  </li>
                )
              })}
              {appearanceGroups.length === 0 && appearance !== null && (
                <li className={styles.hintBox}>该词条尚未在正文出场（确认提及后计入）</li>
              )}
            </ul>
          </section>

          {/* ===== 统计脚注（详情八区计数） ===== */}
          <div className={styles.detailFooter}>
            已确认提及 {detail.confirmedCount} · 候选提及 {detail.candidateCount} · 涉及章节{' '}
            {detail.chapterCount}
            {detail.firstChapterTitle !== null && ` · 首次出场《${detail.firstChapterTitle}》`}
          </div>
        </div>
      )}

      <ToastWrap toasts={toasts} />

      {/* ===== ⑧ 删除确认弹窗（影响面先行展示，服务端回执为准） ===== */}
      {deleteOpen && (
        <ModalShell title="删除词条" onClose={() => (deleting ? null : setDeleteOpen(false))}>
          <p className={styles.modalNote}>
            确定删除词条「{detail?.name ?? `#${entryId}`}」吗？以下关联数据将由数据库级联清理，
            此操作不可撤销：
          </p>
          {impactPreview !== null && (
            <ul className={styles.impactList}>
              {impactPreview.map((it) => (
                <li key={it.label}>
                  {it.label}：<strong>{it.count}</strong> 项
                </li>
              ))}
            </ul>
          )}
          <p className={styles.modalNoteSmall}>以服务端删除回执的真实影响面为准。</p>
          <div className={styles.modalBtns}>
            <button
              type="button"
              className={styles.dangerBtn}
              disabled={deleting}
              onClick={() => void doDelete()}
            >
              {deleting && <Loader2 size={13} className={styles.spin} aria-hidden />}
              确认删除
            </button>
            <button
              type="button"
              className={styles.ghostBtn}
              onClick={() => setDeleteOpen(false)}
            >
              取消
            </button>
          </div>
        </ModalShell>
      )}
    </div>
  )
}
