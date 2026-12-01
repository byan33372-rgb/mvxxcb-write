using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Mojing.Data.Search;

/// <summary>
/// chapter_fts 同步器（批次 5，B6 收口）。
/// 背景：chapter_fts 虚表在 Migrate_0001 中已建，但历史实现只走 LIKE，索引长期为空；
/// 本类把"正文/标题/回收站"写路径与 FTS 行保持同事务同步，并提供旧库首次打开时的回填。
/// 事务纪律：全部方法接收调用方已开启的事务（可空=调用方自管理），不自行提交。
/// 检索语义：trigram 分词要求查询词 ≥3 字符，短词由 LIKE 路径兜底（见 ChapterDocumentService.SearchBookAsync）。
/// </summary>
internal static class ChapterFtsSync
{
    /// <summary>按章节 id 重建 FTS 行（先删后插；章已删除/在回收站时只删不插）。</summary>
    public static async Task UpsertAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId)
    {
        await conn.ExecuteAsync(
            "DELETE FROM chapter_fts WHERE chapter_id = @chapterId", new { chapterId }, tx);
        await conn.ExecuteAsync(
            """
            INSERT INTO chapter_fts (chapter_id, title, body, synced_updated_at)
            SELECT id, title, body_text, updated_at FROM Chapter
            WHERE id = @chapterId AND deleted_at IS NULL
            """,
            new { chapterId }, tx);
    }

    /// <summary>移除章节的 FTS 行（章移入回收站或物理删除时调用）。</summary>
    public static Task RemoveAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId)
        => conn.ExecuteAsync("DELETE FROM chapter_fts WHERE chapter_id = @chapterId", new { chapterId }, tx);

    /// <summary>
    /// 旧库首次打开时的回填/自愈：比较 FTS 行数与未删除章节数，不一致则整体重建。
    /// 复杂度 O(章节数)，仅在数量不一致时发生（正常项目第二次打开即跳过）。
    /// </summary>
    public static async Task EnsureBackfilledAsync(SqliteConnection conn)
    {
        var ftsCount = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM chapter_fts");
        var liveCount = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Chapter WHERE deleted_at IS NULL");
        if (ftsCount == liveCount)
        {
            return;
        }
        await conn.ExecuteAsync("DELETE FROM chapter_fts");
        await conn.ExecuteAsync(
            """
            INSERT INTO chapter_fts (chapter_id, title, body, synced_updated_at)
            SELECT id, title, body_text, updated_at FROM Chapter WHERE deleted_at IS NULL
            """);
    }

    /// <summary>FTS 候选章节 id（按 rank 排序；查询词由调用方保证 ≥3 字符）。</summary>
    public static async Task<IReadOnlyList<int>> SearchChapterIdsAsync(SqliteConnection conn, string keyword)
    {
        // fts5 短语查询：引号包裹 + 内部引号转义，防 MATCH 语法注入
        var match = "\"" + keyword.Replace("\"", "\"\"") + "\"";
        var ids = await conn.QueryAsync<long>(
            "SELECT chapter_id FROM chapter_fts WHERE chapter_fts MATCH @match ORDER BY rank",
            new { match });
        return ids.Select(id => (int)id).ToList();
    }
}
