using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Dtos;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories;
using Mojing.Data.Search;
using Mojing.Data.Storage;

namespace Mojing.Data.Services;

/// <summary>
/// 章节文档服务（IChapterDocumentService 实现）：编辑器侧正文/版本/批注/搜索/回收站的全部数据操作。
/// 主要职责：自动保存单事务（正文 + 日统计 + 快照判定 + 保留清理，Architecture/05 §2）、
/// 版本快照创建/读取/对比/恢复（GZip BLOB，AD-037；恢复七步 Modules/09 §5）、
/// 批注全列读写（AD-048/056）、全书 LIKE 搜索（v1，chapter_fts 属 M3）、回收站三操作（AD-055）。
/// 所属 Mojing.Data；保存/恢复提交后经 WeakReferenceMessenger 广播 ChapterSavedMessage。
/// </summary>
public sealed class ChapterDocumentService : IChapterDocumentService
{
    /// <summary>版本快照默认每章保留条数（AD-037；可经 Preference version.retention_per_chapter 配置，5~100）。</summary>
    private const int DefaultRetention = 20;

    /// <summary>自动快照时间阈值：距上次 Manual/Auto 快照 ≥30 分钟（AD-009）。</summary>
    private static readonly TimeSpan AutoSnapshotInterval = TimeSpan.FromMinutes(30);

    /// <summary>自动快照字数阈值：距上次快照字数净增 ≥1000 字（AD-009；数据侧近似口径见 SaveBodyAsync 注释）。</summary>
    private const int AutoSnapshotWordThreshold = 1000;

    /// <summary>保留数配置项的 Preference 键（Modules/09 §2.2：version.retention_per_chapter，5~100 可配）。</summary>
    private const string RetentionPrefKey = "version.retention_per_chapter";

    /// <summary>搜索片段的上下文半径（命中前后各取的字符数；仅展示用，非定位依据）。</summary>
    private const int SnippetContextRadius = 20;

    private readonly IProjectDbProvider _provider;  // 当前项目库（未打开时方法抛 InvalidArgument）
    private readonly IOperationLogService _opLog;   // 操作日志（恢复/回收等关键动作审计）
    private readonly ILogWriter _log;               // 应用日志
    private readonly ChapterRepository _repo = new(); // 卷章行 SQL 仓库（无状态可复用）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器（数据根 logs/）。</param>
    public ChapterDocumentService(IProjectDbProvider provider, IOperationLogService opLog, ILogWriter log)
    {
        _provider = provider;
        _opLog = opLog;
        _log = log;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    // ============ 正文装载 ============

    /// <summary>
    /// 装载一章完整文档（读连接点查；正文原文返回，不含批注——批注经 GetAnnotationsAsync 读取）。
    /// </summary>
    public async Task<ChapterDocumentDto> LoadAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject(); // 前置校验：已打开项目
        var row = await db.ReadAsync(conn => _repo.GetChapterAsync(conn, chapterId))
                   ?? throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在，可能已被删除。");

        // 回收站章禁止装载编辑（软删除语义，AD-055）；恢复后原样可读
        if (row.DeletedAt is not null)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, "该章节已移入回收站，恢复后才能继续编辑。");
        }

        return new ChapterDocumentDto((int)row.Id, (int?)row.VolumeId, row.Title, row.BodyText, (int)row.WordCount,
            ChapterRepository.ParseStatus(row.Status), row.Outline, ChapterRepository.ParseUtc(row.CreatedAt), ChapterRepository.ParseUtc(row.UpdatedAt));
    }

    // ============ 自动保存（写作核心环，Architecture/05 §2）============

    /// <summary>自动保存（无增量简化重载）：内部按空增量集走完整保存事务。</summary>
    public Task SaveBodyAsync(int chapterId, string bodyText, int wordCount, CancellationToken ct)
        => SaveBodyAsync(chapterId, bodyText, wordCount, Array.Empty<OffsetDelta>(), ct);

    /// <summary>
    /// 自动保存正文（带增量重载）：单事务完成正文写入、日统计累加、快照判定与保留清理；提交后广播。
    /// </summary>
    /// <remarks>
    /// AD-041 口径：added = 本次保存相对上一保存正文的净正增量，deleted = 净负增量（两者恒 ≥0）。
    /// chapters_touched 去重口径（实现说明）：保存前 Chapter.updated_at 已是"今天（本地日）"且 ≠created_at，
    /// 视为该章今天已计入；否则 chapters_touched +1（首存当天 created_at==updated_at 防误判）。
    /// 快照判定（数据侧近似，偏差登记）：编辑器的"累计新增 ≥1000 字"内存口径不落库，此处以
    /// 「本次 word_count − 最近 Manual/Auto 快照 word_count ≥ 1000」近似；时间阈值按快照 created_at 原样判定。
    /// </remarks>
    public async Task SaveBodyAsync(int chapterId, string bodyText, int wordCount, IReadOnlyList<OffsetDelta> deltas, CancellationToken ct)
    {
        if (bodyText is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "正文内容不能为空引用。");
        }

        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();          // 本次保存时间戳（ISO-8601 UTC，AD-004）
        var statDate = DateTime.Now.ToString("yyyy-MM-dd");  // 统计日 = 本地日（DailyWritingStat.stat_date 口径，AD-041）
        string snapshotNote;                                 // 自动快照的触发依据摘要（不含正文内容）

        // ---- 单事务写作核心环：BEGIN IMMEDIATE（写串行化入口）----
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 立即事务：防多语句中途锁升级（Security/02 §1）
            try
            {
                var row = await _repo.GetChapterAsync(conn, chapterId)
                          ?? throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在，可能已被删除。");
                if (row.DeletedAt is not null)
                {
                    throw new MojingException(ErrorCode.ChapterNotFound, "该章节已移入回收站，恢复后才能继续编辑。");
                }

                // ---- ① 日统计增量（AD-041）：净变化相对上一保存正文字数 ----
                var netDelta = wordCount - row.WordCount;                       // 字数净变化（可为负）
                var wordsAdded = Math.Max(netDelta, 0);                         // 净正增量（AD-041 added）
                var wordsDeleted = Math.Max(-netDelta, 0);                      // 净负增量（AD-041 deleted）
                var touchedInc = CountTouchedIncrement(row);                    // chapters_touched 去重判定（见方法注释）

                // ---- ② 更新章节三列：body_text/word_count/updated_at 同事务（AD-008）----
                await conn.ExecuteAsync(
                    "UPDATE Chapter SET body_text = @bodyText, word_count = @wordCount, updated_at = @nowIso WHERE id = @chapterId",
                    new { bodyText, wordCount, nowIso, chapterId }, tx);

                // ---- ③ DailyWritingStat 当日行原子 upsert（AD-041：随保存事务同写）----
                await conn.ExecuteAsync(
                    """
                    INSERT INTO DailyWritingStat (stat_date, words_added, words_deleted, words_net, chapters_touched, updated_at)
                    VALUES (@statDate, @wordsAdded, @wordsDeleted, @netDelta, @touchedInc, @nowIso)
                    ON CONFLICT(stat_date) DO UPDATE SET
                        words_added = words_added + @wordsAdded,            -- 当日新增累加（恒 ≥0，CHECK 安全）
                        words_deleted = words_deleted + @wordsDeleted,      -- 当日删除累加
                        words_net = words_net + @netDelta,                  -- 净变化累加（可为负，AD-041）
                        chapters_touched = chapters_touched + @touchedInc,  -- 当日去重章节计数
                        updated_at = @nowIso
                    """,
                    new { statDate, wordsAdded, wordsDeleted, netDelta, touchedInc, nowIso }, tx);

                // ---- ④ 快照判定（≥30min 或 ≥1000 字；Manual/Auto 查重防挤占保留额度，Modules/09 §6.1）----
                var latest = await conn.QuerySingleOrDefaultAsync<(long Id, byte[] BodyBlob, string Compression, long WordCount, string CreatedAt)>(
                    "SELECT id, body_blob, compression, word_count, created_at FROM ManuscriptVersion " +
                    "WHERE chapter_id = @chapterId AND reason IN ('Manual','Auto') " +
                    "ORDER BY created_at DESC, id DESC LIMIT 1", new { chapterId }, tx); // 最近 Manual/Auto 快照（idx_version_chapter_time）

                var needSnapshot = false;
                var latestBody = string.Empty;
                if (latest == default((long, byte[], string, long, string)))
                {
                    // 尚无任何快照：首存即建基线快照（内容不为空时），保证后续判定有基准
                    needSnapshot = bodyText.Length > 0;
                    snapshotNote = "首次保存建立基线快照";
                }
                else
                {
                    latestBody = GZipBlob.Decompress(latest.BodyBlob, latest.Compression); // 查重需比对最近快照原文
                    var lastAt = ChapterRepository.ParseUtc(latest.CreatedAt);
                    var timeTrigger = DateTime.UtcNow - lastAt >= AutoSnapshotInterval;    // ≥30 分钟（AD-009）
                    var volumeTrigger = wordCount - latest.WordCount >= AutoSnapshotWordThreshold; // ≥1000 字（近似口径）
                    needSnapshot = (timeTrigger && bodyText != latestBody) || volumeTrigger;
                    snapshotNote = timeTrigger ? "距上次快照 ≥30 分钟" : "距上次快照累计新增 ≥1000 字";
                }

                if (needSnapshot && bodyText != latestBody)
                {
                    // 命中阈值且与最近快照不同：INSERT Auto 快照（GZip BLOB，AD-037）
                    await conn.ExecuteAsync(
                        "INSERT INTO ManuscriptVersion (chapter_id, body_blob, compression, word_count, reason, name, note, created_at) " +
                        "VALUES (@chapterId, @blob, 'GZip', @wordCount, 'Auto', '', @snapshotNote, @nowIso)",
                        new { chapterId, blob = GZipBlob.Compress(bodyText), wordCount, snapshotNote, nowIso }, tx);
                }

                // ---- ⑤ 保留数清理：超每章上限同事务从旧到新删除（AD-037/009）----
                await CleanupVersionOverflowAsync(conn, tx, chapterId);

                // ---- ⑥ chapter_fts 同事务同步（批次 5，B6）：正文/标题/更新时间随保存原子更新 ----
                await ChapterFtsSync.UpsertAsync(conn, tx, chapterId);

                tx.Commit(); // 正文 + 统计 + 快照 + 清理 + FTS 原子提交（任一步失败全部回滚）
            }
            catch (MojingException)
            {
                throw; // 业务异常（含校验失败）直接上抛，事务由 using 回滚
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "保存失败：数据库写入未完成，请稍后重试。", ex); // 第三方异常转译
            }
        });

        // ---- ⑥ 提交后广播（事务外发送，Architecture/05 §2：Editor 状态、重扫、统计、FTS 各自消费）----
        WeakReferenceMessenger.Default.Send(new ChapterSavedMessage(chapterId, DateTime.UtcNow, deltas));
    }

    /// <summary>
    /// chapters_touched 去重判定：保存前 updated_at 已属本地今天且 ≠created_at → 已计入返回 0，否则返回 1。
    /// </summary>
    private static int CountTouchedIncrement(ChapterRow row)
    {
        var preAt = ChapterRepository.ParseUtc(row.UpdatedAt);
        var localToday = DateTime.Now.Date;
        var preLocal = preAt.ToLocalTime().Date;
        // 首存当天：updated_at==created_at 说明尚未保存过，需计数；同日再存则不再计数（去重）
        return preLocal == localToday && preAt != ChapterRepository.ParseUtc(row.CreatedAt) ? 0 : 1;
    }

    // ============ 版本快照 ============

    /// <summary>
    /// 创建版本快照（Manual/PreRestore/Import 恒写；Manual/Auto 与最近快照查重，Modules/09 §6.1）。
    /// </summary>
    public async Task<int> CreateVersionAsync(int chapterId, string body, string name, string note, VersionSource source, CancellationToken ct)
    {
        if (body is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "快照正文不能为空引用。");
        }

        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();
        var wordCount = TextDiff.CountNonWhitespace(body); // 快照字数按权威口径现算（AD-007）
        var safeName = name ?? string.Empty;
        var safeNote = note ?? string.Empty;
        var reason = source.ToString(); // 枚举名即 CHECK 取值（Manual/Auto/PreRestore/Import）

        return await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 快照插入 + 保留清理单事务
            try
            {
                var row = await _repo.GetChapterAsync(conn, chapterId)
                          ?? throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在，可能已被删除。");
                if (row.DeletedAt is not null)
                {
                    throw new MojingException(ErrorCode.ChapterNotFound, "该章节已移入回收站，恢复后才能创建快照。");
                }

                // 查重（仅 Manual/Auto）：与最近一条快照正文相同则跳过，返回既有 id（防重复快照挤占额度）
                var latest = await conn.QuerySingleOrDefaultAsync<(long Id, byte[] BodyBlob, string Compression)>(
                    "SELECT id, body_blob, compression FROM ManuscriptVersion " +
                    "WHERE chapter_id = @chapterId ORDER BY created_at DESC, id DESC LIMIT 1", new { chapterId }, tx);
                if ((source == VersionSource.Manual || source == VersionSource.Auto) &&
                    latest != default((long, byte[], string)) &&
                    body == GZipBlob.Decompress(latest.BodyBlob, latest.Compression))
                {
                    return (int)latest.Id; // 查重命中：返回既有最近快照 id（Modules/09 §6）
                }

                // PreRestore/Import 恒写（表达事件节点本身）；Manual 落新快照
                await conn.ExecuteAsync(
                    "INSERT INTO ManuscriptVersion (chapter_id, body_blob, compression, word_count, reason, name, note, created_at) " +
                    "VALUES (@chapterId, @blob, 'GZip', @wordCount, @reason, @safeName, @safeNote, @nowIso)",
                    new { chapterId, blob = GZipBlob.Compress(body), wordCount, reason, safeName, safeNote, nowIso }, tx);
                var newId = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读（同事务内）

                await CleanupVersionOverflowAsync(conn, tx, chapterId); // 保留数清理与插入同事务
                tx.Commit();
                return newId;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "创建快照失败：数据库写入未完成，请稍后重试。", ex);
            }
        });
    }

    /// <summary>
    /// 清理超出每章保留数的旧快照（同事务调用；从旧到新删除，PreRestore 因最新天然靠后，AD-037）。
    /// </summary>
    private static async Task CleanupVersionOverflowAsync(SqliteConnection conn, SqliteTransaction? tx, int chapterId)
    {
        var retention = await ReadRetentionAsync(conn, tx); // 保留数（Preference 可配，5~100）
        // 子查询保留最近 retention 条（created_at DESC, id DESC），其余从旧到新物理删除；idx_version_chapter_time 支持排序
        await conn.ExecuteAsync(
            "DELETE FROM ManuscriptVersion WHERE chapter_id = @chapterId AND id NOT IN " +
            "(SELECT id FROM ManuscriptVersion WHERE chapter_id = @chapterId ORDER BY created_at DESC, id DESC LIMIT @retention)",
            new { chapterId, retention }, tx);
    }

    /// <summary>
    /// 读取快照保留数配置（Preference version.retention_per_chapter；缺省/非法值回退 20，越界夹取 5~100）。
    /// </summary>
    private static async Task<int> ReadRetentionAsync(SqliteConnection conn, SqliteTransaction? tx)
    {
        var raw = await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT value_text FROM Preference WHERE key = @RetentionPrefKey", new { RetentionPrefKey }, tx); // 参数化点查
        return int.TryParse(raw, out var parsed) && parsed >= 5 && parsed <= 100 ? parsed : DefaultRetention;
    }

    /// <summary>
    /// 列出某章全部快照（created_at 倒序；不含正文，正文按需解压）。
    /// </summary>
    public async Task<IReadOnlyList<VersionDto>> ListVersionsAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string Name, string Note, string Reason, long WordCount, string CreatedAt)>(
            "SELECT id, chapter_id, name, note, reason, word_count, created_at FROM ManuscriptVersion " +
            "WHERE chapter_id = @chapterId ORDER BY created_at DESC, id DESC", new { chapterId })); // idx_version_chapter_time
        return rows.Select(r => new VersionDto((int)r.Id, (int)r.ChapterId, r.Name, r.Note,
            Enum.TryParse<VersionSource>(r.Reason, out var src) ? src : VersionSource.Auto,
            (int)r.WordCount, ChapterRepository.ParseUtc(r.CreatedAt))).ToList();
    }

    /// <summary>
    /// 解压返回快照正文全文（GZip/Raw 按标记列分发，AD-037）。
    /// </summary>
    public async Task<string> GetVersionBodyAsync(int versionId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        // 值元组非可空值类型，缺失行以 default 判定（不可用 ??）
        var row = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<(byte[] BodyBlob, string Compression)>(
            "SELECT body_blob, compression FROM ManuscriptVersion WHERE id = @versionId", new { versionId }));
        if (row == default((byte[], string)))
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"版本 #{versionId} 不存在，可能已被清理。");
        }

        return GZipBlob.Decompress(row.BodyBlob, row.Compression); // 解压失败转译为中文话术异常（GZipBlob 内）
    }

    /// <summary>
    /// 运行时对比两份快照（TextDiff 逐段差异；结果绝不写库，AD-037）。
    /// </summary>
    public async Task<VersionDiffDto> CompareAsync(int versionAId, int versionBId, CancellationToken ct)
    {
        var oldBody = await GetVersionBodyAsync(versionAId, ct); // 左栏（旧）
        var newBody = await GetVersionBodyAsync(versionBId, ct); // 右栏（新）
        return TextDiff.Compare(oldBody, newBody);               // 纯算法零 IO（Mojing.Core/Algorithms）
    }

    /// <summary>
    /// 恢复历史版本（Modules/09 §5 步骤 3~5）：单事务 PreRestore 快照 → 覆盖三列 → 提交；随后 OperationLog + 广播。
    /// 恢复永不删除/改写任何版本行（AD-037/066 红线）。
    /// </summary>
    public async Task RestoreAsync(int versionId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();
        int chapterId;
        int preRestoreId;

        // ---- 单事务：PreRestore 强制快照 + 覆盖当前三列（步骤 3+4 同事务，AD-036 恢复闭环）----
        (chapterId, preRestoreId) = await db.WriteAsync<(int, int)>(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var version = await conn.QuerySingleOrDefaultAsync<(long ChapterId, byte[] BodyBlob, string Compression, long WordCount)>(
                    "SELECT chapter_id, body_blob, compression, word_count FROM ManuscriptVersion WHERE id = @versionId", new { versionId }, tx);
                if (version == default((long, byte[], string, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"版本 #{versionId} 不存在，可能已被清理。"); // 缺失行判定（值元组不可 ??）
                }

                var chapter = await _repo.GetChapterAsync(conn, (int)version.ChapterId)
                              ?? throw new MojingException(ErrorCode.ChapterNotFound, "目标章节不存在，可能已被删除。");
                if (chapter.DeletedAt is not null)
                {
                    throw new MojingException(ErrorCode.ChapterNotFound, "目标章节已移入回收站，恢复后才能执行版本恢复。");
                }

                var restoreBody = GZipBlob.Decompress(version.BodyBlob, version.Compression); // 目标快照解压（损坏即中止，不动库）

                // 步骤 3：PreRestore 快照恒写（查重豁免，保存"当前内容"最后状态，可随时找回）
                await conn.ExecuteAsync(
                    "INSERT INTO ManuscriptVersion (chapter_id, body_blob, compression, word_count, reason, name, note, created_at) " +
                    "VALUES (@chapterId, @blob, 'GZip', @wordCount, 'PreRestore', '', '恢复历史版本前自动保存', @nowIso)",
                    new { chapterId = version.ChapterId, blob = GZipBlob.Compress(chapter.BodyText), wordCount = chapter.WordCount, nowIso }, tx);
                var preId = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读（同事务内）

                // 步骤 4：覆盖当前三列（仅 body_text/word_count/updated_at，不触碰版本行）
                await conn.ExecuteAsync(
                    "UPDATE Chapter SET body_text = @restoreBody, word_count = @wordCount, updated_at = @nowIso WHERE id = @chapterId",
                    new { restoreBody, wordCount = version.WordCount, nowIso, chapterId = version.ChapterId }, tx);

                await CleanupVersionOverflowAsync(conn, tx, (int)version.ChapterId); // PreRestore 加入后仍守保留数上限
                tx.Commit();
                return ((int)version.ChapterId, preId);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "版本恢复失败：数据库未修改，请稍后重试。", ex);
            }
        });

        // ---- 步骤 5：OperationLog 登记（摘要不含正文内容，Security/02 §5 红线）----
        await _opLog.LogAsync(OpCategory.Chapter, "Chapter", chapterId, "Restore",
            $"由版本 #{versionId} 恢复，PreRestore 快照 #{preRestoreId}", ct);

        // ---- 步骤 6：广播整章替换信号（空增量=下游按整章重映射批注，Modules/09 §5 步骤 6）----
        WeakReferenceMessenger.Default.Send(new ChapterSavedMessage(chapterId, DateTime.UtcNow, Array.Empty<OffsetDelta>()));
    }

    // ============ 批注（AD-048/056 全列）============

    /// <summary>
    /// 读取某章全部批注（start_offset 升序；含 selected_text/status/degraded/context_* 全列）。
    /// </summary>
    public async Task<IReadOnlyList<AnnotationDto>> GetAnnotationsAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<AnnotationRow>(
            "SELECT id AS Id, chapter_id AS ChapterId, start_offset AS StartOffset, end_offset AS EndOffset, " +
            "selected_text AS SelectedText, note_text AS NoteText, kind AS Kind, status AS Status, " +
            "degraded AS Degraded, context_before AS ContextBefore, context_after AS ContextAfter, " +
            "created_at AS CreatedAt, updated_at AS UpdatedAt " +
            "FROM Annotation WHERE chapter_id = @chapterId ORDER BY start_offset, id", new { chapterId })); // idx_annotation_chapter
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>
    /// 全量同步某章批注：按 Id upsert + 未列行删除（单事务；锚点修复/编辑器回存的统一入口）。
    /// </summary>
    public async Task<IReadOnlyList<AnnotationDto>> SaveAnnotationsAsync(int chapterId, IReadOnlyList<AnnotationDto> annotations, CancellationToken ct)
    {
        if (annotations is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "批注列表不能为空引用。");
        }
        foreach (var a in annotations)
        {
            // 偏移合法性前置校验（与表 CHECK 同口径，避免写一半失败）
            if (a.StartOffset < 0 || a.EndOffset < a.StartOffset)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"批注偏移非法：[{a.StartOffset},{a.EndOffset}]，起点须 ≥0 且终点 ≥起点。");
            }
        }

        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();
        var keptIds = annotations.Where(a => a.Id > 0).Select(a => a.Id).ToList(); // 本次保留的既有 id（其余删除）

        return await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 批注同步单事务：增/改/删原子
            try
            {
                var chapter = await _repo.GetChapterAsync(conn, chapterId)
                              ?? throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在，可能已被删除。");
                if (chapter.DeletedAt is not null)
                {
                    throw new MojingException(ErrorCode.ChapterNotFound, "该章节已移入回收站，恢复后才能编辑批注。");
                }

                // ① 删除未保留行（keptIds 为空时删除全章批注=清空语义）
                await conn.ExecuteAsync(
                    "DELETE FROM Annotation WHERE chapter_id = @chapterId AND id NOT IN @keptIds",
                    new { chapterId, keptIds }, tx);

                // ② 逐条 upsert：Id>0 更新（保留 created_at），Id=0 插入并回填主键
                var result = new List<AnnotationDto>(annotations.Count);
                foreach (var a in annotations)
                {
                    int id;
                    if (a.Id > 0)
                    {
                        await conn.ExecuteAsync(
                            "UPDATE Annotation SET start_offset = @startOffset, end_offset = @endOffset, selected_text = @selectedText, " +
                            "note_text = @noteText, kind = @kind, status = @status, degraded = @degraded, " +
                            "context_before = @contextBefore, context_after = @contextAfter, updated_at = @nowIso " +
                            "WHERE id = @id AND chapter_id = @chapterId", // 带 chapter_id 条件防越章改写
                            new
                            {
                                startOffset = a.StartOffset, endOffset = a.EndOffset, selectedText = a.SelectedText ?? string.Empty,
                                noteText = a.NoteText ?? string.Empty, kind = a.Kind.ToString(), status = a.Status.ToString(),
                                degraded = a.Degraded ? 1 : 0, contextBefore = a.ContextBefore ?? string.Empty,
                                contextAfter = a.ContextAfter ?? string.Empty, nowIso, id = a.Id, chapterId,
                            }, tx);
                        id = a.Id;
                    }
                    else
                    {
                        await conn.ExecuteAsync(
                            "INSERT INTO Annotation (chapter_id, start_offset, end_offset, selected_text, note_text, kind, status, degraded, " +
                            "context_before, context_after, created_at, updated_at) " +
                            "VALUES (@chapterId, @startOffset, @endOffset, @selectedText, @noteText, @kind, @status, @degraded, " +
                            "@contextBefore, @contextAfter, @nowIso, @nowIso)",
                            new
                            {
                                chapterId, startOffset = a.StartOffset, endOffset = a.EndOffset, selectedText = a.SelectedText ?? string.Empty,
                                noteText = a.NoteText ?? string.Empty, kind = a.Kind.ToString(), status = a.Status.ToString(),
                                degraded = a.Degraded ? 1 : 0, contextBefore = a.ContextBefore ?? string.Empty,
                                contextAfter = a.ContextAfter ?? string.Empty, nowIso,
                            }, tx);
                        id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 新批注主键回填（同事务内）
                    }
                    result.Add(a with { Id = id });
                }

                tx.Commit();
                return (IReadOnlyList<AnnotationDto>)result;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "批注保存失败：数据库写入未完成，请稍后重试。", ex);
            }
        });
    }

    /// <summary>Annotation 表行映射（查询别名与属性对齐；整型列 long 承接 SQLite INTEGER，转 DTO 时取整）。</summary>
    private sealed record AnnotationRow(
        long Id, long ChapterId, long StartOffset, long EndOffset, string SelectedText, string NoteText,
        string Kind, string Status, long Degraded, string ContextBefore, string ContextAfter, string CreatedAt, string UpdatedAt)
    {
        /// <summary>转为公共 DTO（枚举按文本解析；未知值兜底默认，防御损坏数据）。</summary>
        public AnnotationDto ToDto() => new(
            (int)Id, (int)ChapterId, (int)StartOffset, (int)EndOffset, SelectedText, NoteText,
            Enum.TryParse<AnnotationKind>(Kind, out var k) ? k : AnnotationKind.Comment,
            Enum.TryParse<AnchorStatus>(Status, out var s) ? s : AnchorStatus.Open,
            Degraded != 0, ContextBefore, ContextAfter,
            ChapterRepository.ParseUtc(CreatedAt), ChapterRepository.ParseUtc(UpdatedAt));
    }

    // ============ 全书搜索（v1 LIKE，chapter_fts 属 M3）============

    /// <summary>
    /// 全书正文搜索：参数化 LIKE 预筛 + C# 精确扫描定位偏移（UTF-16 char 口径，AD-007）。
    /// </summary>
    public async Task<IReadOnlyList<SearchHitDto>> SearchBookAsync(string keyword, SearchOptions opt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "搜索词不能为空。");
        }
        var options = opt ?? new SearchOptions(); // 选项缺省用默认值（不区分大小写、上限 200）
        var maxHits = options.MaxHits <= 0 ? new SearchOptions().MaxHits : options.MaxHits;

        var db = RequireOpenProject();
        // LIKE 通配符转义：\ % _ 均转义（参数化查询仍需防 LIKE 语法误匹配，ESCAPE 声明转义符）
        var likeKeyword = "%" + keyword.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
        const string LikeSql =
            "SELECT id, title, body_text FROM Chapter WHERE deleted_at IS NULL AND body_text LIKE @likeKeyword ESCAPE '\\' " +
            "ORDER BY volume_id IS NULL, volume_id, sort_order, id";

        // 预筛（批次 5，B6）：查询词 ≥3 字符且区分大小写关闭时走 chapter_fts（trigram）；
        // FTS 无候选（旧库未回填/确实无命中）自动回退 LIKE，保证结果不因索引状态丢失。
        // 短词（<3 字符）与区分大小写查询沿用 LIKE（trigram 分词边界 + 大小写语义一致性）。
        IReadOnlyList<(int Id, string Title, string BodyText)> candidates;
        if (keyword.Length >= 3 && !options.CaseSensitive)
        {
            candidates = await db.ReadAsync(async conn =>
            {
                var ids = await ChapterFtsSync.SearchChapterIdsAsync(conn, keyword);
                if (ids.Count == 0)
                {
                    return (await conn.QueryAsync<(int Id, string Title, string BodyText)>(LikeSql, new { likeKeyword })).ToList();
                }
                return (await conn.QueryAsync<(int Id, string Title, string BodyText)>(
                    "SELECT id, title, body_text FROM Chapter WHERE deleted_at IS NULL AND id IN @ids " +
                    "ORDER BY volume_id IS NULL, volume_id, sort_order, id",
                    new { ids })).ToList();
            });
        }
        else
        {
            candidates = await db.ReadAsync(async conn =>
                (await conn.QueryAsync<(int Id, string Title, string BodyText)>(LikeSql, new { likeKeyword })).ToList());
        }

        var hits = new List<SearchHitDto>();
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var c in candidates)
        {
            // 精确定位：LIKE 预筛后逐章扫描真实偏移（大小写语义与选项一致）
            var start = 0;
            while (start <= c.BodyText.Length - keyword.Length)
            {
                var found = c.BodyText.IndexOf(keyword, start, comparison);
                if (found < 0)
                {
                    break; // 本章无更多命中
                }
                hits.Add(new SearchHitDto(c.Id, c.Title, found, keyword.Length, BuildSnippet(c.BodyText, found, keyword.Length)));
                if (hits.Count >= maxHits)
                {
                    return hits; // 达到命中上限即截断返回
                }
                start = found + Math.Max(keyword.Length, 1); // 下一命中起点（重叠跳过）
            }
        }
        return hits;
    }

    /// <summary>构建命中片段：命中前后各 20 字符 + 省略号标记（仅展示，非定位依据）。</summary>
    private static string BuildSnippet(string body, int hitStart, int hitLength)
    {
        var from = Math.Max(0, hitStart - SnippetContextRadius);
        var to = Math.Min(body.Length, hitStart + hitLength + SnippetContextRadius);
        var core = body[from..to];
        return (from > 0 ? "…" : string.Empty) + core + (to < body.Length ? "…" : string.Empty); // 两侧截断加省略号
    }

    // ============ 回收站（AD-055）============

    /// <summary>章节移入回收站（软删除 deleted_at=now；幂等：已在回收站报错）。</summary>
    public async Task RecycleAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();
        var moved = await db.WriteAsync(conn => _repo.SoftDeleteChapterAsync(conn, null, chapterId, nowIso));
        if (moved == 0)
        {
            // 0 行受影响 = 不存在或已在回收站（两者对外统一口径）
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在或已在回收站。");
        }
        _log.Info("ChapterDocument", $"章节 #{chapterId} 已移入回收站"); // 软删除留痕（库内无内容，无脱敏问题）
    }

    /// <summary>从回收站恢复章节（deleted_at 置 NULL；正文/版本/批注原样还原）。</summary>
    public async Task RestoreRecycledAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var restored = await db.WriteAsync(conn => _repo.RestoreChapterAsync(conn, null, chapterId));
        if (restored == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不在回收站中。");
        }
        _log.Info("ChapterDocument", $"章节 #{chapterId} 已从回收站恢复");
    }

    /// <summary>列出回收站全部章节（deleted_at 倒序）。</summary>
    public async Task<IReadOnlyList<ChapterDto>> ListRecycledAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(_repo.ListRecycledAsync);
    }

    // status 解析复用 ChapterRepository.ParseStatus（internal，单处实现）
}
