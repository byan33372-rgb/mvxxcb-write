namespace Mojing.Core.Services;

/// <summary>单次备份结果。</summary>
public sealed record BackupResult(
    /// <summary>是否成功（失败时 FilePath/Sha256 为 null 且 Message 含中文原因）。</summary>
    bool Success,
    /// <summary>备份包落位路径（项目目录 backups/ 内）。</summary>
    string? FilePath,
    /// <summary>备份包 SHA-256（十六进制小写）。</summary>
    string? Sha256,
    /// <summary>备份包字节数。</summary>
    long SizeBytes,
    /// <summary>中文结果说明（成功含耗时；失败含原因与建议）。</summary>
    string Message);

/// <summary>备份历史条目（BackupRecord 表行 + 磁盘存在性）。</summary>
public sealed record BackupRecordDto(
    /// <summary>BackupRecord 主键。</summary>
    long Id,
    /// <summary>备份类型（Manual/AutoExit/PreMigration/PreRestore）。</summary>
    Enums.BackupType Type,
    /// <summary>备份包相对项目目录的路径（AD-064 相对化）。</summary>
    string FilePath,
    /// <summary>备份创建时间。</summary>
    DateTime CreatedAtUtc,
    /// <summary>备份包字节数。</summary>
    long SizeBytes,
    /// <summary>备份包 SHA-256（十六进制小写，双保险校验用）。</summary>
    string Sha256,
    /// <summary>磁盘文件是否存在（false 时 UI 标"文件缺失"）。</summary>
    bool FileExists);

/// <summary>完整性检查报告（quick_check/integrity_check/foreign_key_check 汇总）。</summary>
public sealed record IntegrityReport(
    /// <summary>全部通过为 true。</summary>
    bool Ok,
    /// <summary>问题明细（中文，每项一行；为空即全部通过）。</summary>
    IReadOnlyList<string> Issues,
    /// <summary>检查完成时间。</summary>
    DateTime CheckedAtUtc);

/// <summary>
/// 备份与恢复服务（阶段 1 核心契约，实现在 Mojing.Data）。
/// 硬红线（AD-051）：备份必须用 SQLite 官方一致性方式（VACUUM INTO / backup API），
/// 禁止直接复制正在写入的库文件；备份包 = 库快照 + attachments/ + manifest.json（逐文件 SHA-256）。
/// </summary>
public interface IBackupService
{
    /// <summary>
    /// 立即执行一次备份（Manual/AutoExit/PreMigration/PreRestore 四类共用入口）。
    /// 流程：VACUUM INTO 临时库 → 收集 attachments → 写 manifest.json（逐文件 SHA-256）→ 原子落位 backups/ → 写 BackupRecord → 滚动清理超限旧份。
    /// </summary>
    /// <param name="type">备份类型（决定 BackupRecord.type 与清理策略）。</param>
    Task<BackupResult> BackupNowAsync(Enums.BackupType type, CancellationToken ct);

    /// <summary>列出备份历史（BackupRecord 表 + 磁盘存在性标记，按 CreatedAtUtc 倒序）。</summary>
    Task<IReadOnlyList<BackupRecordDto>> ListAsync(CancellationToken ct);

    /// <summary>
    /// 从备份恢复：解压暂存 → 验 manifest → 逐文件 SHA-256 → integrity_check → 两阶段还原（库+附件）→ foreign_key_check。
    /// <paramref name="targetDir"/> 为 null 时恢复到当前项目目录（调用方必须先完成模态确认，Architecture/06 §5）。
    /// 失败时当前项目不受影响（RestoreFailed）。
    /// </summary>
    Task RestoreAsync(string backupPath, string? targetDir, CancellationToken ct);

    /// <summary>完整性检查：full=false 走 quick_check+foreign_key_check（毫秒级，启动用）；full=true 追加 integrity_check 全量。</summary>
    Task<IntegrityReport> RunIntegrityCheckAsync(bool full, CancellationToken ct);
}
