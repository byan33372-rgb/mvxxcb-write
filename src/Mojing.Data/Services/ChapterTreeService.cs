using Dapper;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories;
using Mojing.Data.Search;
using Mojing.Data.Storage;

namespace Mojing.Data.Services;

/// <summary>
/// 卷章树服务（IChapterTreeService 实现）：写作台左侧章节树的全部数据操作。
/// 主要职责：树装载（排除回收站）、卷/章创建、重命名、移动排序、章软删除/卷物理删除、
/// 回收站恢复与彻底删除（含 Modules/09 §7.1 快照兜底）。
/// 所属 Mojing.Data；全部写经 ProjectDatabase.WriteAsync + BeginImmediate 单事务收口（Architecture/05 §10）。
/// </summary>
public sealed class ChapterTreeService : IChapterTreeService
{
    private readonly IProjectDbProvider _provider;  // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;   // 操作日志（删除/恢复/彻底删除审计）
    private readonly ILogWriter _log;               // 应用日志
    private readonly ChapterRepository _repo = new(); // 卷章 SQL 仓库（无状态）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器。</param>
    public ChapterTreeService(IProjectDbProvider provider, IOperationLogService opLog, ILogWriter log)
    {
        _provider = provider;
        _opLog = opLog;
        _log = log;
    }

    /// <summary>未打开项目时的统一前置校验。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>
    /// 装载卷章树（读连接；排除回收站章，卷序 → 区内章序 → id 稳定排序）。
    /// </summary>
    public async Task<IReadOnlyList<ChapterNodeDto>> GetTreeAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(_repo.GetTreeAsync); // idx_chapter_volume_sort 覆盖主查询（Database/04 §2）
    }

    /// <summary>
    /// 新建卷（sort_order 追加到末尾 = 当前最大值 + 1）。
    /// </summary>
    public async Task<int> CreateVolumeAsync(string title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "卷名不能为空。");
        }

        var db = RequireOpenProject();
        // 排序值取现有最大 +1（读在写事务前，并发写由写信号量串行化，个人场景足够）
        var nextOrder = await db.ReadAsync(conn => conn.ExecuteScalarAsync<int?>(
            "SELECT MAX(sort_order) FROM Volume")) ?? 0;
        var id = await db.WriteAsync(conn => _repo.InsertVolumeAsync(conn, null, title, nextOrder + 1));

        // 新建卷登记操作日志（创建动作审计；不涉正文内容）
        await _opLog.LogAsync(OpCategory.Chapter, "Volume", id, "Create", $"新建卷「{title}」", ct);
        return id;
    }

    /// <summary>
    /// 新建章（区内 sort_order 追加到末尾；volumeId 校验存在，null=未分卷）。
    /// </summary>
    public async Task<int> CreateChapterAsync(int? volumeId, string title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "章节名不能为空。");
        }

        var db = RequireOpenProject();
        if (volumeId is not null)
        {
            // 目标卷必须存在（外键在表上也兜底，这里前置给出可读话术）
            var volumeExists = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM Volume WHERE id = @volumeId", new { volumeId }));
            if (volumeExists == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"目标卷 #{volumeId} 不存在，无法创建章节。");
            }
        }

        // 区内最大排序值 +1（分卷区/未分卷区分别取）
        var nextOrder = await db.ReadAsync(conn => conn.ExecuteScalarAsync<int?>(
            "SELECT MAX(sort_order) FROM Chapter WHERE volume_id IS @volumeId AND deleted_at IS NULL", new { volumeId })) ?? 0;
        var id = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            var newId = await _repo.InsertChapterAsync(conn, tx, volumeId, title, nextOrder + 1);
            await ChapterFtsSync.UpsertAsync(conn, tx, newId); // 批次 5（B6）：新章入 FTS（空正文，标题可搜）
            tx.Commit();
            return newId;
        });

        await _opLog.LogAsync(OpCategory.Chapter, "Chapter", id, "Create", $"新建章节「{title}」", ct);
        return id;
    }

    /// <summary>
    /// 重命名卷或章（单事务 UPDATE title + updated_at）。
    /// </summary>
    public async Task RenameAsync(ChapterNodeKind kind, int id, string newTitle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newTitle))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "标题不能为空。");
        }

        var db = RequireOpenProject();
        var moved = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            var affected = await _repo.RenameAsync(conn, tx, kind, id, newTitle);
            if (affected > 0 && kind == ChapterNodeKind.Chapter)
            {
                await ChapterFtsSync.UpsertAsync(conn, tx, id); // 批次 5（B6）：标题变更同步 FTS
            }
            tx.Commit();
            return affected;
        });
        if (moved == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"{Describe(kind)} #{id} 不存在，无法重命名。");
        }
    }

    /// <summary>
    /// 移动/排序：章跨卷 + 区内排序值；卷仅排序值（单事务逐项 UPDATE）。
    /// </summary>
    public async Task MoveReorderAsync(ChapterNodeKind kind, int id, int? newVolumeId, int newSortOrder, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var moved = await db.WriteAsync(async conn =>
        {
            var rows = kind == ChapterNodeKind.Volume
                ? await _repo.MoveVolumeAsync(conn, null, id, newSortOrder) // 卷：只改 sort_order（newVolumeId 忽略）
                : await _repo.MoveChapterAsync(conn, null, id, newVolumeId, newSortOrder); // 章：卷归属 + 排序值
            return rows;
        });
        if (moved == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"{Describe(kind)} #{id} 不存在，无法移动。");
        }
    }

    /// <summary>
    /// 删除到回收站：章=软删除（deleted_at=now，AD-055）；卷=物理删除（旗下章经 SET NULL 转未分卷）。
    /// </summary>
    public async Task DeleteToRecycleAsync(ChapterNodeKind kind, int id, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (kind == ChapterNodeKind.Volume)
        {
            // 卷删除前取卷名供日志（删除后无处查名）；确认弹窗由 UI 层保证
            var volumeTitle = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<string>(
                "SELECT title FROM Volume WHERE id = @id", new { id }));
            var deleted = await db.WriteAsync(conn => _repo.DeleteVolumeAsync(conn, null, id));
            if (deleted == 0)
            {
                throw new MojingException(ErrorCode.ChapterNotFound, $"卷 #{id} 不存在，无法删除。");
            }
            // 卷删除审计：旗下章转未分卷（外键 SET NULL 行为，Database/02）
            await _opLog.LogAsync(OpCategory.Chapter, "Volume", id, "Delete",
                $"删除卷「{volumeTitle ?? $"#{id}"}」，旗下章节转为未分卷", ct);
            return;
        }

        // 章：软删除到回收站（版本/批注行保留，恢复后原样可见，AD-055）
        var nowIso = ChapterRepository.UtcNowIso();
        var moved = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            var affected = await _repo.SoftDeleteChapterAsync(conn, tx, id, nowIso);
            if (affected > 0)
            {
                await ChapterFtsSync.RemoveAsync(conn, tx, id); // 批次 5（B6）：回收站章移出搜索索引
            }
            tx.Commit();
            return affected;
        });
        if (moved == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{id} 不存在或已在回收站。");
        }
        await _opLog.LogAsync(OpCategory.Chapter, "Chapter", id, "Recycle", "章节移入回收站", ct);
        _log.Info("ChapterTree", $"章节 #{id} 已移入回收站");
    }

    /// <summary>
    /// 从回收站恢复章节（deleted_at 置 NULL；与回收站服务恢复同语义）。
    /// </summary>
    public async Task RestoreFromRecycleAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var restored = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            var affected = await _repo.RestoreChapterAsync(conn, tx, chapterId);
            if (affected > 0)
            {
                await ChapterFtsSync.UpsertAsync(conn, tx, chapterId); // 批次 5（B6）：恢复后重新入索引
            }
            tx.Commit();
            return affected;
        });
        if (restored == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不在回收站中。");
        }
        await _opLog.LogAsync(OpCategory.Chapter, "Chapter", chapterId, "Restore", "章节从回收站恢复", ct);
    }

    /// <summary>
    /// 彻底删除回收站内的指定章（物理删除，版本/批注随级联清除）。
    /// 删除前若该章尚无任何快照，先落 Manual 快照兜底（Modules/09 §7.1 版本兜底语义）。
    /// </summary>
    public async Task PurgeRecycledAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();
        var snapshotId = 0; // 兜底快照 id（0=该章已有快照，无需兜底）

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 兜底快照 + 物理删除单事务
            try
            {
                var chapter = await _repo.GetRecycledChapterAsync(conn, chapterId)
                              ?? throw new MojingException(ErrorCode.InvalidArgument, $"章节 #{chapterId} 不在回收站中，无法彻底删除。");

                // 版本兜底（Modules/09 §7.1）：该章无任何快照时先落 Manual 快照，物理删除前留最后可寻回内容
                var hasSnapshot = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM ManuscriptVersion WHERE chapter_id = @chapterId", new { chapterId }, tx);
                if (hasSnapshot == 0)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO ManuscriptVersion (chapter_id, body_blob, compression, word_count, reason, name, note, created_at) " +
                        "VALUES (@chapterId, @blob, 'GZip', @wordCount, 'Manual', '', '彻底删除前兜底快照', @nowIso)",
                        new { chapterId, blob = GZipBlob.Compress(chapter.BodyText), wordCount = chapter.WordCount, nowIso }, tx);
                    snapshotId = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读（同事务内）
                }

                // 物理删除：ManuscriptVersion/Annotation/Mention/CardLink 等随外键级联清除（Database/02）
                await _repo.PurgeChapterAsync(conn, tx, chapterId);
                await ChapterFtsSync.RemoveAsync(conn, tx, chapterId); // 批次 5（B6）：索引行同步清除
                tx.Commit();
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "彻底删除失败：数据库未修改，请稍后重试。", ex);
            }
        });

        // 删除审计（兜底快照已随章级联清除，日志只留 id 事实）
        var summary = snapshotId > 0 ? $"彻底删除章节 #{chapterId}（兜底快照 #{snapshotId} 已随章清除）" : $"彻底删除章节 #{chapterId}";
        await _opLog.LogAsync(OpCategory.Chapter, "Chapter", chapterId, "Purge", summary, ct);
        _log.Info("ChapterTree", summary);
    }

    /// <summary>节点种类的中文描述（错误话术用）。</summary>
    private static string Describe(ChapterNodeKind kind) => kind == ChapterNodeKind.Volume ? "卷" : "章节";
}
