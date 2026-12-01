/**
 * 数据管理页 —— 批次 2 真数据接入
 *
 * 数据来源（全部经 Bridge 白名单方法，无 Mock 假数据，空数据渲染空态）：
 * - 备份列表：Backup.List → 表格（类型 / 时间 / 大小 / SHA-256 / 磁盘存在态）
 * - 立即备份：Backup.BackupNow(type=Manual) → 结果反馈条 + 刷新列表
 * - 恢复备份：Backup.Restore（模态确认弹窗——对齐 Architecture/06 危险操作矩阵，
 *   宿主侧 Restore 前会自动做 PreRestore 备份）
 * - 完整性检查：Backup.RunIntegrityCheck(full=false 快速 / full=true 全量) → 报告面板
 */
import { useCallback, useEffect, useState } from 'react'
import {
  CheckCircle2,
  DatabaseBackup,
  HardDriveDownload,
  ShieldCheck,
  XCircle,
} from 'lucide-react'
import { bridge, BACKUP_TYPE_LABELS } from '@/bridge'
import type {
  BackupRecordDto,
  BackupResultDto,
  IntegrityReportDto,
} from '@/bridge'
import styles from './DataManagementPage.module.css'

/** 字节数友好显示 */
function fmtSize(bytes: number): string {
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${bytes} B`
}

/** 时间显示格式化（本地时区） */
function formatTime(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  return d.toLocaleString('zh-CN', { hour12: false })
}

export function DataManagementPage() {
  /* ---- 备份列表 ---- */
  const [backups, setBackups] = useState<BackupRecordDto[] | null>(null)
  const [listError, setListError] = useState<string | null>(null)

  /* ---- 操作反馈 ---- */
  const [busy, setBusy] = useState<string | null>(null)
  const [notice, setNotice] = useState<{ ok: boolean; text: string } | null>(null)

  /* ---- 恢复确认弹窗 ---- */
  const [restoreTarget, setRestoreTarget] = useState<BackupRecordDto | null>(null)
  const [restoreError, setRestoreError] = useState<string | null>(null)

  /* ---- 完整性报告 ---- */
  const [report, setReport] = useState<IntegrityReportDto | null>(null)

  /** 拉取备份列表（宿主不可用时 bridge 返回空数组 → 渲染空态） */
  const loadBackups = useCallback(async () => {
    try {
      const list = await bridge.call('Backup.List')
      setBackups(list ?? [])
      setListError(null)
    } catch (err) {
      // 未打开项目等宿主业务错误：列表置空并展示话术
      setBackups([])
      setListError(err instanceof Error ? err.message : '备份列表读取失败')
    }
  }, [])

  useEffect(() => {
    void loadBackups()
  }, [loadBackups])

  /** 立即备份（Manual 类型，走宿主 VACUUM INTO 官方一致性方式） */
  const handleBackupNow = useCallback(async () => {
    if (busy !== null) return
    setBusy('backup')
    setNotice(null)
    try {
      const result: BackupResultDto = await bridge.call('Backup.BackupNow', {
        type: 'Manual',
      })
      setNotice({
        ok: result.success,
        text: result.message + (result.success && result.filePath ? `（${result.filePath}）` : ''),
      })
      await loadBackups()
    } catch (err) {
      setNotice({
        ok: false,
        text: err instanceof Error ? err.message : '备份执行失败',
      })
    } finally {
      setBusy(null)
    }
  }, [busy, loadBackups])

  /** 恢复备份（确认弹窗内调用；宿主两阶段还原，失败不影响当前项目） */
  const handleRestore = useCallback(async () => {
    const target = restoreTarget
    if (!target || busy !== null) return
    setBusy('restore')
    setRestoreError(null)
    try {
      await bridge.call('Backup.Restore', { backupPath: target.filePath, targetDir: null })
      setRestoreTarget(null)
      setNotice({ ok: true, text: `已从备份恢复：${target.filePath}。建议重新打开项目后继续创作。` })
      await loadBackups()
    } catch (err) {
      setRestoreError(err instanceof Error ? err.message : '恢复失败')
    } finally {
      setBusy(null)
    }
  }, [busy, loadBackups, restoreTarget])

  /** 完整性检查（full=false 快速 quick_check；full=true 全量 integrity_check） */
  const handleIntegrity = useCallback(
    async (full: boolean) => {
      if (busy !== null) return
      setBusy(full ? 'integrityFull' : 'integrityQuick')
      setNotice(null)
      try {
        const rep = await bridge.call('Backup.RunIntegrityCheck', { full })
        setReport(rep)
      } catch (err) {
        setNotice({
          ok: false,
          text: err instanceof Error ? err.message : '完整性检查失败',
        })
      } finally {
        setBusy(null)
      }
    },
    [busy],
  )

  const listLoading = backups === null
  const showEmpty = backups !== null && backups.length === 0 && listError === null

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>数据管理</h1>
      <p className={styles.description}>
        本地数据自主可控：备份历史、一键备份与恢复、数据库完整性检查。
      </p>

      {/* 操作区 */}
      <div className={styles.actions}>
        <button
          type="button"
          className={styles.primaryBtn}
          disabled={busy !== null}
          onClick={() => void handleBackupNow()}
        >
          <DatabaseBackup size={16} aria-hidden />
          {busy === 'backup' ? '备份中…' : '立即备份'}
        </button>
        <button
          type="button"
          className={styles.ghostBtn}
          disabled={busy !== null}
          onClick={() => void handleIntegrity(false)}
        >
          <ShieldCheck size={14} aria-hidden />
          {busy === 'integrityQuick' ? '检查中…' : '快速完整性检查'}
        </button>
        <button
          type="button"
          className={styles.ghostBtn}
          disabled={busy !== null}
          onClick={() => void handleIntegrity(true)}
        >
          <ShieldCheck size={14} aria-hidden />
          {busy === 'integrityFull' ? '检查中…' : '全量完整性检查'}
        </button>
      </div>

      {/* 操作反馈条 */}
      {notice !== null && (
        <div className={`${styles.notice} ${notice.ok ? styles.noticeOk : styles.noticeErr}`}>
          {notice.text}
        </div>
      )}

      {/* 完整性报告 */}
      {report !== null && (
        <div className={styles.report}>
          <h2 className={styles.reportTitle}>
            {report.ok ? (
              <span style={{ color: 'var(--color-success)', display: 'inline-flex', alignItems: 'center', gap: 6 }}>
                <CheckCircle2 size={16} aria-hidden /> 完整性检查通过
              </span>
            ) : (
              <span style={{ color: 'var(--color-error)', display: 'inline-flex', alignItems: 'center', gap: 6 }}>
                <XCircle size={16} aria-hidden /> 发现问题
              </span>
            )}
          </h2>
          <p className={styles.reportMeta}>检查完成时间：{formatTime(report.checkedAtUtc)}</p>
          {report.issues.map((issue, i) => (
            <p className={styles.reportIssue} key={i}>
              {issue}
            </p>
          ))}
        </div>
      )}

      {/* 备份列表 */}
      <div className={styles.listPanel}>
        <h2 className={styles.listTitle}>备份历史</h2>
        {listError !== null && (
          <p className={styles.errorText}>备份列表读取失败：{listError}</p>
        )}
        {listLoading && <p className={styles.modalText}>正在读取备份历史…</p>}

        {/* 空态：没有任何备份 */}
        {showEmpty && (
          <div className={styles.empty}>
            <DatabaseBackup size={40} className={styles.emptyIcon} aria-hidden />
            <div className={styles.emptyTitle}>暂无备份记录</div>
            <span>点击"立即备份"为当前项目创建第一份快照（备份包 = 库快照 + 附件 + manifest）。</span>
          </div>
        )}

        {!listLoading && backups!.length > 0 && (
          <div className={styles.tableCard}>
            <table className={styles.table}>
              <thead>
                <tr>
                  <th>类型</th>
                  <th>创建时间</th>
                  <th>大小</th>
                  <th>SHA-256</th>
                  <th>状态</th>
                  <th>操作</th>
                </tr>
              </thead>
              <tbody>
                {backups!.map((item) => (
                  <tr key={item.id}>
                    <td>{BACKUP_TYPE_LABELS[item.type] ?? item.type}</td>
                    <td>{formatTime(item.createdAtUtc)}</td>
                    <td>{fmtSize(item.sizeBytes)}</td>
                    <td title={item.sha256}>{item.sha256.slice(0, 12)}…</td>
                    <td>
                      {item.fileExists ? (
                        '在位'
                      ) : (
                        <span className={styles.missingBadge}>文件缺失</span>
                      )}
                    </td>
                    <td>
                      <div className={styles.rowActions}>
                        <button
                          type="button"
                          className={styles.ghostBtn}
                          disabled={!item.fileExists || busy !== null}
                          onClick={() => {
                            setRestoreError(null)
                            setRestoreTarget(item)
                          }}
                        >
                          <HardDriveDownload size={13} aria-hidden />
                          恢复
                        </button>
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {/* 恢复确认弹窗（危险操作，模态确认后才调 Backup.Restore） */}
      {restoreTarget !== null && (
        <div className={styles.overlay}>
          <div className={styles.modal}>
            <h2 className={styles.modalTitle}>从备份恢复</h2>
            <p className={styles.modalText}>
              将用该备份包覆盖当前项目（库文件与附件两阶段还原）。宿主会在覆盖前自动执行一次恢复前备份作为最后保险。
            </p>
            <p className={styles.modalText}>
              备份：{restoreTarget.filePath}
              <br />
              创建于 {formatTime(restoreTarget.createdAtUtc)}
            </p>
            {restoreError !== null && (
              <p className={styles.errorText} style={{ marginTop: 8 }}>
                {restoreError}
              </p>
            )}
            <div className={styles.modalActions}>
              <button
                type="button"
                className={styles.ghostBtn}
                disabled={busy === 'restore'}
                onClick={() => setRestoreTarget(null)}
              >
                取消
              </button>
              <button
                type="button"
                className={styles.primaryBtn}
                style={busy === 'restore' ? undefined : { background: 'var(--color-error)' }}
                disabled={busy === 'restore'}
                onClick={() => void handleRestore()}
              >
                {busy === 'restore' ? '恢复中…' : '确认恢复'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
