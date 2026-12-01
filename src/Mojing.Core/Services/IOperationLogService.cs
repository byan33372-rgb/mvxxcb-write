namespace Mojing.Core.Services;

/// <summary>
/// 操作日志服务（OperationLog 表：审计可追溯性，Database/02）。
/// 红线：summary 禁止包含正文内容；引用对象名 ≤50 字符；正文引用一律截断 ≤20 字符加 […]（Security/02 脱敏）。
/// 记录范围（写路径关键操作）：项目增删、章节增删/回收、版本创建与恢复、备份与恢复、迁移、词条删除、素材删除、数据目录变更、完整性检查。
/// </summary>
public interface IOperationLogService
{
    /// <summary>追加一条操作日志（单事务插入；失败仅写应用日志告警，不阻断业务主流程）。</summary>
    /// <param name="category">操作类别（OpCategory 开放集合）。</param>
    /// <param name="objectType">对象类型名（如 "Chapter"/"Backup"）。</param>
    /// <param name="objectId">对象主键；项目级操作可为 null。</param>
    /// <param name="action">动作短词（如 Create/Delete/Restore/Migrate）。</param>
    /// <param name="summary">中文摘要（脱敏后）。</param>
    Task LogAsync(Enums.OpCategory category, string objectType, long? objectId, string action, string summary, CancellationToken ct);
}
