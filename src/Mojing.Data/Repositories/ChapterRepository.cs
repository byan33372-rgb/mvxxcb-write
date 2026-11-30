using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;

namespace Mojing.Data.Repositories;

/// <summary>
/// 章节原始行（Chapter 表直映射；SQL 列别名与属性名对齐）。
/// 整型列统一 long（SQLite INTEGER 原生宽度，Dapper 具名构造物化不做窄化转换）；转 DTO 时显式取整。
/// </summary>
public sealed record ChapterRow(
    long Id,
    long? VolumeId,
    string Title,
    long SortOrder,
    string BodyText,
    long WordCount,
    string Status,
    string Outline,
    string? DeletedAt,
    string CreatedAt,
    string UpdatedAt);

/// <summary>
/// 卷/章数据访问仓库（Chapter/Volume 全部 SQL 的唯一出口；Database/02 §1 + Database/04 §2 索引约定）。
/// 主要职责：卷章树查询、卷/章增删改、排序移动、回收站软删除（deleted_at，AD-055）、物理删除。
/// 所属 Mojing.Data.Repositories；被 ChapterTreeService / ChapterDocumentService 复用。
/// </summary>
/// <remarks>
/// 事务纪律：写方法接收调用方已开启的 <see cref="SqliteTransaction"/>（可空=Dapper 不绑定事务，用于自管理单语句场景），
/// 由服务层统一经 ProjectDatabase.WriteAsync + BeginImmediate 收口（Architecture/05 §10）；
/// 全部 SQL 参数化，禁止字符串拼接用户输入（Security/02 注入防护）。
/// </remarks>
public sealed class ChapterRepository
{
    /// <summary>章节行查询列集（别名与 ChapterRow 属性名对齐；deleted_at 一并取出供回收站语义判定）。</summary>
    private const string ChapterColumns =
        "id AS Id, volume_id AS VolumeId, title AS Title, sort_order AS SortOrder, body_text AS BodyText, " +
        "word_count AS WordCount, status AS Status, outline AS Outline, deleted_at AS DeletedAt, " +
        "created_at AS CreatedAt, updated_at AS UpdatedAt";

    /// <summary>
    /// 取单章原始行（读/写连接均可调用；含回收站章——调用方按 DeletedAt 自行裁决语义）。
    /// </summary>
    /// <param name="conn">SQLite 连接（来自 ProjectDatabase 读/写入口）。</param>
    /// <param name="chapterId">章节主键。</param>
    /// <returns>章节行；不存在为 null。</returns>
    public Task<ChapterRow?> GetChapterAsync(SqliteConnection conn, int chapterId)
        => conn.QuerySingleOrDefaultAsync<ChapterRow?>(
            $"SELECT {ChapterColumns} FROM Chapter WHERE id = @chapterId", // 参数化点查（主键索引）
            new { chapterId });

    /// <summary>
    /// 装载卷章树（排除回收站章；卷排序 → 卷内/未分卷区章排序 → id 稳定序，idx_chapter_volume_sort 覆盖）。
    /// </summary>
    /// <param name="conn">读连接。</param>
    /// <returns>扁平有序节点列表（卷在前、章随其后，UI 直接按序渲染树）。</returns>
    public async Task<IReadOnlyList<ChapterNodeDto>> GetTreeAsync(SqliteConnection conn)
    {
        var result = new List<ChapterNodeDto>();

        // 卷列表：sort_order 升序、同序按 id 稳定（Database/02 Volume.sort_order 注释）
        var volumes = (await conn.QueryAsync<(long Id, string Title, long SortOrder, string CreatedAt, string UpdatedAt)>(
            "SELECT id, title, sort_order, created_at, updated_at FROM Volume ORDER BY sort_order, id")).ToList();
        foreach (var v in volumes)
        {
            result.Add(new ChapterNodeDto((int)v.Id, ChapterNodeKind.Volume, null, v.Title, (int)v.SortOrder,
                0, null, ParseUtc(v.CreatedAt), ParseUtc(v.UpdatedAt)));
        }

        // 章列表：仅未回收章（deleted_at IS NULL，AD-055）；volume_id, sort_order 复合索引覆盖主查询
        var chapters = (await conn.QueryAsync<ChapterRow>(
            $"SELECT {ChapterColumns} FROM Chapter " +
            "WHERE deleted_at IS NULL ORDER BY volume_id IS NULL, volume_id, sort_order, id")).ToList();
        // 排序说明：volume_id IS NULL 使未分卷章整体排在已分卷章之后（SQLite 布尔 0/1），组内按卷 id 与区内 sort_order 稳定
        foreach (var c in chapters)
        {
            result.Add(new ChapterNodeDto((int)c.Id, ChapterNodeKind.Chapter, (int?)c.VolumeId, c.Title, (int)c.SortOrder,
                (int)c.WordCount, ParseStatus(c.Status), ParseUtc(c.CreatedAt), ParseUtc(c.UpdatedAt)));
        }
        return result;
    }

    /// <summary>
    /// 新建卷（调用方负责排序值与服务层事务）。
    /// </summary>
    /// <param name="conn">写连接。</param>
    /// <param name="tx">当前写事务（可空）。</param>
    /// <param name="title">卷名（服务层已校验非空）。</param>
    /// <param name="sortOrder">排序值（服务层取 max+1）。</param>
    /// <returns>新卷主键（last_insert_rowid）。</returns>
    public async Task<int> InsertVolumeAsync(SqliteConnection conn, SqliteTransaction? tx, string title, int sortOrder)
    {
        var now = UtcNowIso();
        // 卷插入：created_at/updated_at 同语句写入（AD-004 UTC）
        await conn.ExecuteAsync(
            "INSERT INTO Volume (title, sort_order, created_at, updated_at) VALUES (@title, @sortOrder, @now, @now)",
            new { title, sortOrder, now }, tx);
        return await GetLastRowIdAsync(conn, tx); // AUTOINCREMENT 主键回读（同事务内立即读取安全）
    }

    /// <summary>
    /// 新建章（空正文空大纲，status='Draft' 默认值；调用方负责排序值与事务）。
    /// </summary>
    /// <param name="conn">写连接。</param>
    /// <param name="tx">当前写事务（可空）。</param>
    /// <param name="volumeId">所属卷；null=未分卷。</param>
    /// <param name="title">章名（服务层已校验非空）。</param>
    /// <param name="sortOrder">区内排序值（服务层取区内 max+1）。</param>
    /// <returns>新章主键。</returns>
    public async Task<int> InsertChapterAsync(SqliteConnection conn, SqliteTransaction? tx, int? volumeId, string title, int sortOrder)
    {
        var now = UtcNowIso();
        // 章插入：body_text/word_count 用表默认空值；volume_id 为 NULL 即未分卷（Database/02）
        await conn.ExecuteAsync(
            "INSERT INTO Chapter (volume_id, title, sort_order, created_at, updated_at) VALUES (@volumeId, @title, @sortOrder, @now, @now)",
            new { volumeId, title, sortOrder, now }, tx);
        return await GetLastRowIdAsync(conn, tx);
    }

    /// <summary>回读最近插入行主键（last_insert_rowid 与 INSERT 同连接同事务内读取，Microsoft.Data.Sqlite 无独立属性）。</summary>
    private static async Task<int> GetLastRowIdAsync(SqliteConnection conn, SqliteTransaction? tx)
        => (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);

    /// <summary>
    /// 重命名卷或章（仅 title 列；返回受影响行数，0=目标不存在）。
    /// </summary>
    public async Task<int> RenameAsync(SqliteConnection conn, SqliteTransaction? tx, ChapterNodeKind kind, int id, string newTitle)
    {
        var now = UtcNowIso();
        return kind switch
        {
            // 卷改名：updated_at 同步刷新（AD-013 全表 updated_at 语义）
            ChapterNodeKind.Volume => await conn.ExecuteAsync(
                "UPDATE Volume SET title = @newTitle, updated_at = @now WHERE id = @id",
                new { newTitle, now, id }, tx),
            // 章改名：updated_at 刷新；自动保存节流/快照阈值以保存动作为准，改名不触发快照
            ChapterNodeKind.Chapter => await conn.ExecuteAsync(
                "UPDATE Chapter SET title = @newTitle, updated_at = @now WHERE id = @id",
                new { newTitle, now, id }, tx),
            _ => 0,
        };
    }

    /// <summary>
    /// 章移动/排序（跨卷 + 排序值；返回受影响行数）。
    /// </summary>
    /// <param name="newVolumeId">新父卷；null=移入未分卷区。</param>
    public Task<int> MoveChapterAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId, int? newVolumeId, int newSortOrder)
        // 卷内/未分卷区排序复合索引 idx_chapter_volume_sort 覆盖此更新后的查询
        => conn.ExecuteAsync(
            "UPDATE Chapter SET volume_id = @newVolumeId, sort_order = @newSortOrder WHERE id = @chapterId",
            new { newVolumeId, newSortOrder, chapterId }, tx);

    /// <summary>
    /// 卷排序调整（仅 sort_order 列；返回受影响行数）。
    /// </summary>
    public Task<int> MoveVolumeAsync(SqliteConnection conn, SqliteTransaction? tx, int volumeId, int newSortOrder)
        => conn.ExecuteAsync(
            "UPDATE Volume SET sort_order = @newSortOrder WHERE id = @volumeId",
            new { newSortOrder, volumeId }, tx);

    /// <summary>
    /// 章软删除到回收站（deleted_at=now，AD-055）；仅对 deleted_at IS NULL 的章生效，返回受影响行数。
    /// </summary>
    public Task<int> SoftDeleteChapterAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId, string deletedAtIso)
        // 部分索引 idx_chapter_deleted 覆盖回收站扫描；WHERE 含 deleted_at IS NULL 保证幂等（已删不再改时间戳）
        => conn.ExecuteAsync(
            "UPDATE Chapter SET deleted_at = @deletedAtIso WHERE id = @chapterId AND deleted_at IS NULL",
            new { deletedAtIso, chapterId }, tx);

    /// <summary>
    /// 回收站恢复（deleted_at 置 NULL）；仅对已软删除章生效，返回受影响行数。
    /// </summary>
    public Task<int> RestoreChapterAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId)
        => conn.ExecuteAsync(
            "UPDATE Chapter SET deleted_at = NULL WHERE id = @chapterId AND deleted_at IS NOT NULL",
            new { chapterId }, tx);

    /// <summary>
    /// 物理删除卷（旗下章经外键 ON DELETE SET NULL 自动转未分卷，Database/02）；返回受影响行数。
    /// </summary>
    public Task<int> DeleteVolumeAsync(SqliteConnection conn, SqliteTransaction? tx, int volumeId)
        // 无软删除列：卷删除为物理删除，确认责任在 UI 层（Security/02 危险操作矩阵）
        => conn.ExecuteAsync("DELETE FROM Volume WHERE id = @volumeId", new { volumeId }, tx);

    /// <summary>
    /// 物理删除章（版本/批注/提及/挂载随外键级联清除，Database/02）；返回受影响行数。
    /// </summary>
    /// <remarks>
    /// 调用方（PurgeRecycledAsync）须先按 Modules/09 §7.1 保证该章至少有一条快照兜底，再执行本删除。
    /// </remarks>
    public Task<int> PurgeChapterAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId)
        => conn.ExecuteAsync("DELETE FROM Chapter WHERE id = @chapterId", new { chapterId }, tx);

    /// <summary>
    /// 列出回收站全部章（按 deleted_at 倒序，最近删除在前；不含正文列省 IO）。
    /// </summary>
    public async Task<IReadOnlyList<ChapterDto>> ListRecycledAsync(SqliteConnection conn)
    {
        var rows = (await conn.QueryAsync<(long Id, long? VolumeId, string Title, long WordCount, string Status, string? DeletedAt, string UpdatedAt)>(
            "SELECT id, volume_id, title, word_count, status, deleted_at, updated_at " +
            "FROM Chapter WHERE deleted_at IS NOT NULL ORDER BY deleted_at DESC, id DESC")).ToList(); // 部分索引 idx_chapter_deleted 扫描
        return rows.Select(r => new ChapterDto((int)r.Id, (int?)r.VolumeId, r.Title, (int)r.WordCount, ParseStatus(r.Status),
            ParseUtcOrNull(r.DeletedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>
    /// 读取回收站内单章摘要（回收站操作的前置校验用；不含正文）。
    /// </summary>
    public Task<ChapterRow?> GetRecycledChapterAsync(SqliteConnection conn, int chapterId)
        => conn.QuerySingleOrDefaultAsync<ChapterRow?>(
            $"SELECT {ChapterColumns} FROM Chapter WHERE id = @chapterId AND deleted_at IS NOT NULL", // 仅回收站行
            new { chapterId });

    /// <summary>当前时刻的 ISO-8601 UTC 文本（AD-004 全库时间戳口径）。</summary>
    internal static string UtcNowIso() => DateTime.UtcNow.ToString("O");

    /// <summary>ISO-8601 UTC 文本转 DateTime（UTC）；空值返回 null。</summary>
    internal static DateTime? ParseUtcOrNull(string? iso)
        => iso is null ? null : DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind).UtcDateTime;

    /// <summary>ISO-8601 UTC 文本转 DateTime（UTC）；空值视为 Unix 纪元（防御性兜底，正常数据不触发）。</summary>
    internal static DateTime ParseUtc(string? iso) => ParseUtcOrNull(iso) ?? DateTime.UnixEpoch;

    /// <summary>status 文本转 ChapterStatus 枚举（未知值兜底 Draft，防御损坏数据不抛错；ChapterDocumentService 复用）。</summary>
    internal static ChapterStatus ParseStatus(string status)
        => Enum.TryParse<ChapterStatus>(status, ignoreCase: false, out var parsed) ? parsed : ChapterStatus.Draft;
}
