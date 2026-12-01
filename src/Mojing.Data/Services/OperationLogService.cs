using Dapper;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 操作日志服务（OperationLog 表插入；Database/02 §7 + Security/02 §5/§6）。
/// 主要职责：把项目/章节/备份/恢复/迁移等关键动作写入库内审计表；失败仅写应用日志告警，不阻断业务主流程。
/// 所属 Mojing.Data；供全部服务与上层模块注入使用。
/// </summary>
/// <remarks>
/// 脱敏分工（Security/02 §5）：summary 由调用方脱敏后传入——本服务不截断、不改写文本，
/// 但契约禁止把正文/素材/批注内容作为 summary 传入（引用一律 ≤20 字符加 […]，路径记相对数据根路径）。
/// </remarks>
public sealed class OperationLogService : IOperationLogService
{
    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时记录告警并放弃）
    private readonly ILogWriter _log;              // 应用日志（写库失败时的告警出口）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="log">应用日志器（数据根 logs/）。</param>
    public OperationLogService(IProjectDbProvider provider, ILogWriter log)
    {
        _provider = provider;
        _log = log;
    }

    /// <summary>
    /// 追加一条操作日志（单事务插入 OperationLog 表）。
    /// </summary>
    /// <param name="category">操作类别（OpCategory 开放集合，落库为枚举名文本）。</param>
    /// <param name="objectType">对象类型名（如 "Chapter"/"Backup"）。</param>
    /// <param name="objectId">对象主键；项目级操作可传 null。</param>
    /// <param name="action">动作短词（如 Create/Delete/Restore/Migrate）。</param>
    /// <param name="summary">中文摘要（调用方已脱敏；本服务不截断，禁止传入正文内容）。</param>
    public async Task LogAsync(OpCategory category, string objectType, long? objectId, string action, string summary, CancellationToken ct)
    {
        var db = _provider.Current;
        if (db is null)
        {
            // 未打开项目时无处落库：仅写应用日志告警，不抛错（契约：不阻断业务主流程）
            _log.Warn("OperationLog", $"操作日志无处落库（未打开项目），动作={category}/{action}，摘要={summary}");
            return;
        }

        try
        {
            // 写库经 ProjectDatabase 写串行化；单行插入自成事务（AD-008 粒度），失败走 catch 告警
            await db.WriteAsync(async conn =>
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO OperationLog (logged_at, category, object_type, object_id, action, summary)
                    VALUES (@logged_at, @category, @object_type, @object_id, @action, @summary)
                    """,
                    new
                    {
                        logged_at = DateTime.UtcNow.ToString("O"),                       // ISO-8601 UTC（AD-004）
                        category = category.ToString(),                                  // 枚举名文本，开放集合无 CHECK（AD-064）
                        object_type = objectType ?? string.Empty,                        // 对象类型；空串=项目级无单体对象
                        object_id = objectId,                                            // 对象 id；NULL 允许
                        action = action ?? string.Empty,                                 // 动作短词
                        summary = summary ?? string.Empty,                               // 脱敏摘要（调用方责任）
                    });
            });
        }
        catch (Exception ex)
        {
            // 日志插入失败不阻断业务：写应用日志告警后静默返回（IOperationLogService 契约）
            _log.Error("OperationLog", $"操作日志写入失败，动作={category}/{action}", ex);
        }
    }
}
