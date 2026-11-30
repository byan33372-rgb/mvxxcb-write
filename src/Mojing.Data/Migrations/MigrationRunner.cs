using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Data.Database;

namespace Mojing.Data.Migrations;

/// <summary>
/// user_version 迁移管线（Database/05）。
/// 主要职责：读取库 user_version → 版本支持性裁决（过高拒绝）→ 迁移前强制 PreMigration 备份钩子 →
/// 逐迁移单事务执行（DDL + user_version 同事务）→ 失败回滚并抛 MojingException(MigrationFailed)。
/// 所属 Mojing.Data；由 ProjectService 在建库/打开时调用；单向升级永不降级。
/// </summary>
public sealed class MigrationRunner
{
    /// <summary>当前软件支持的最新库版本（新增迁移时递增并注册到 <see cref="Migrations"/>）。</summary>
    public const int LatestVersion = 1;

    /// <summary>迁移注册表：按版本号升序排列；正式发布后历史迁移文件冻结禁止修改（Database/05 §2）。</summary>
    private static readonly IMigration[] Migrations = { new Migrate_0001__Init() };

    /// <summary>读取库当前 user_version（PRAGMA user_version 返回单值行）。</summary>
    public static async Task<int> GetUserVersionAsync(SqliteConnection conn)
    {
        // user_version 为库头持久化整数（Database/05 §1：随库文件持久化，零额外表开销）
        var result = await conn.ExecuteScalarAsync("PRAGMA user_version");
        return Convert.ToInt32(result ?? 0);
    }

    /// <summary>
    /// 版本支持性裁决：user_version 高于软件支持版本 → 抛 DbVersionTooNew（Database/05 §5 固定话术）。
    /// </summary>
    /// <param name="version">库当前版本。</param>
    /// <exception cref="MojingException">version &gt; <see cref="LatestVersion"/> 时抛出；文件不会被修改。</exception>
    public static void EnsureVersionSupported(int version)
    {
        if (version > LatestVersion)
        {
            // 拒绝打开：降级可能造成数据截断/语义丢失，v1 起明确不支持（Database/05 §5）
            throw new MojingException(ErrorCode.DbVersionTooNew,
                "此项目由更新版本的茶间创建，请升级软件后打开。文件未损坏，且不会被修改。");
        }
    }

    /// <summary>
    /// 执行待执行的迁移管线（从库当前版本升到 <see cref="LatestVersion"/>）。
    /// </summary>
    /// <param name="conn">写连接（须来自 ProjectDatabase.WriteAsync 注入，保证与业务写互斥）。</param>
    /// <param name="preMigrationBackup">迁移前强制备份钩子（AD-036）；仅当确有迁移待执行时才调用。
    /// 传 null 表示当前库无可备份数据（仅限 tmp/ 内暂建的新库，Security/02 §1 机制② 已用暂存保护）。</param>
    /// <param name="ct">取消令牌（检查点粒度：语句间）。</param>
    /// <returns>迁移完成后的库版本号。</returns>
    /// <exception cref="MojingException">备份钩子失败（BackupFailed）；迁移失败已回滚（MigrationFailed）；版本过高（DbVersionTooNew）。</exception>
    public async Task<int> RunPendingAsync(
        SqliteConnection conn,
        Func<CancellationToken, Task>? preMigrationBackup,
        CancellationToken ct)
    {
        var current = await GetUserVersionAsync(conn); // 迁移起点：读库头版本号
        EnsureVersionSupported(current);               // 高于支持版本拒绝（不做任何写入）

        if (current >= LatestVersion)
        {
            return current; // 已是最新：正常进入，无迁移动作
        }

        // ---- 迁移前强制备份（Database/05 §3 第 2 步）：失败则中止迁移 ----
        if (preMigrationBackup is not null)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // PreMigration 备份失败即中止迁移（Database/06 §4：强制，失败中止迁移）
                await preMigrationBackup(ct);
            }
            catch (MojingException)
            {
                throw; // 钩子内部已转译为业务异常，直接上抛
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.BackupFailed,
                    "升级前的自动备份失败，为保护数据已中止结构升级。请稍后重试或先手动备份数据。", ex);
            }
        }

        // ---- 逐迁移执行：每迁移单事务（DDL + 数据 + user_version 同事务，Database/05 §3 第 4 步）----
        foreach (var migration in Migrations.Where(m => m.Version > current).OrderBy(m => m.Version))
        {
            ct.ThrowIfCancellationRequested();
            await ExecuteOneAsync(conn, migration, ct); // 失败时内部回滚并抛 MigrationFailed
        }

        return await GetUserVersionAsync(conn); // 管线完成后的实际版本（应为 LatestVersion）
    }

    /// <summary>
    /// 执行单个迁移：BEGIN IMMEDIATE → 逐条语句 → PRAGMA user_version=n → COMMIT；
    /// 任意失败 ROLLBACK（SQLite DDL 可回滚，不留残留表）并抛 MigrationFailed。
    /// </summary>
    /// <param name="conn">写连接。</param>
    /// <param name="migration">迁移单元。</param>
    /// <param name="ct">取消令牌。</param>
    private static async Task ExecuteOneAsync(SqliteConnection conn, IMigration migration, CancellationToken ct)
    {
        // 单迁移单事务：立即事务防中途锁升级（Security/02 §1 事务纪律：写一律 BEGIN IMMEDIATE）
        await using var tx = MigrationRunner.BeginImmediateTx(conn);
        try
        {
            foreach (var statement in migration.Statements)
            {
                ct.ThrowIfCancellationRequested();
                // 逐条执行顺序脚本；语句为常量 DDL，不含用户输入，无拼接注入面
                await conn.ExecuteAsync(statement);
            }

            // user_version 与结构变更同事务提交（Database/05 §8：作为迁移最后一步）
            await conn.ExecuteAsync($"PRAGMA user_version = {migration.Version};");

            tx.Commit(); // 全部语句成功才提交；此前任何异常都回滚
        }
        catch (MojingException)
        {
            throw; // 已是业务异常（含取消转译场景），不重复包装
        }
        catch (Exception ex)
        {
            throw new MojingException(ErrorCode.MigrationFailed,
                $"项目数据结构升级失败：已自动回滚，数据保持原状。请通过『数据管理 → 备份与恢复』使用升级前备份，或将日志目录提供给支持人员。（迁移：{migration.Name}）",
                ex);
        }
    }

    /// <summary>BeginImmediate 的事务获取（复用 ProjectDatabase 辅助：Serializable ⇒ BEGIN IMMEDIATE）。</summary>
    private static SqliteTransaction BeginImmediateTx(SqliteConnection conn)
        => ProjectDatabase.BeginImmediate(conn); // Microsoft.Data.Sqlite：Serializable 映射为 BEGIN IMMEDIATE
}
