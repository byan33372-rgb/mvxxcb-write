using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 剧情规划服务（IPlotBoardService 实现）：故事线/剧情卡 CRUD、看板流转、章节/事件挂载、三级进度聚合。
/// 主要职责：MoveCardAsync 单事务改 status+sort_order（拖入已定稿校验 CardLink，P-03）；
/// 卡片↔章节（CardLink）与卡片↔时间轴事件（PlotCardEventLink，AD-061）挂载；GetProgress 全书/卷/故事线三级聚合
/// （字数读 Chapter.word_count 缓存不重算，故事线经 CardLink 折算去重）；流转提交后广播 CardStatusChangedMessage。
/// 所属 Mojing.Data；全部写经 ProjectDatabase.WriteAsync 收口，多语句操作用 BeginImmediate 单事务（Architecture/05 §10）。
/// </summary>
public sealed class PlotBoardService : IPlotBoardService
{
    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;  // 操作日志（剧情规划类操作审计）
    private readonly ILogWriter _log;              // 应用日志

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器。</param>
    public PlotBoardService(IProjectDbProvider provider, IOperationLogService opLog, ILogWriter log)
    {
        _provider = provider;
        _opLog = opLog;
        _log = log;
    }

    /// <summary>未打开项目时的统一前置校验。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>UTC 时间戳的库内文本格式（与既有服务同口径）。</summary>
    private static string UtcIso() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>故事线种类预设色板（Modules/07 §3：主线 #718477 / 支线 #B77B4C，其余中性变体；kind 不落库仅预填）。</summary>
    private static string PresetColor(StoryArcKind kind) => kind switch
    {
        StoryArcKind.Main => "#718477",
        StoryArcKind.Sub => "#B77B4C",
        StoryArcKind.Growth => "#7A8B99",
        StoryArcKind.Romance => "#A97B8F",
        StoryArcKind.Conflict => "#99675C",
        _ => "#808080", // Custom 及未列值用默认中性灰
    };

    // ==================== 故事线 ====================

    /// <summary>列出全部故事线（含旗下卡片数子查询；按 id 升序）。</summary>
    public async Task<IReadOnlyList<StoryArcDto>> GetArcsAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(
                long Id, string Name, string Color, string Description, int CardCount, string CreatedAt, string UpdatedAt)>(
            """
            SELECT sa.id, sa.name, sa.color, sa.description,
                   (SELECT COUNT(*) FROM PlotCard p WHERE p.arc_id = sa.id) AS CardCount,
                   sa.created_at, sa.updated_at
            FROM StoryArc sa ORDER BY sa.id
            """));
        return rows.Select(r => new StoryArcDto(r.Id, r.Name, r.Color, r.Description, r.CardCount,
            ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>
    /// 新建故事线：color 为空按 kind 取预设色板；kind 本身不落库（AD-035 实体清单无 kind 列，
    /// "类型"仅是新建预设模板 + 操作日志留痕，Modules/07 §3）。
    /// </summary>
    public async Task<StoryArcDto> CreateArcAsync(string name, string? color, StoryArcKind kind, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "故事线名称不能为空。");
        }

        var db = RequireOpenProject();
        var trimmed = name.Trim();
        var effectiveColor = string.IsNullOrWhiteSpace(color) ? PresetColor(kind) : color!.Trim(); // 色板缺省按种类预填
        var dto = await db.WriteAsync(async conn =>
        {
            var nowIso = UtcIso();
            // 新建故事线：单语句自动事务即可（无多表一致性诉求）
            await conn.ExecuteAsync(
                "INSERT INTO StoryArc (name, color, description, created_at, updated_at) VALUES (@name, @color, '', @nowIso, @nowIso)",
                new { name = trimmed, color = effectiveColor, nowIso });
            var id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 主键回读
            return new StoryArcDto(id, trimmed, effectiveColor, string.Empty, 0, ParseUtc(nowIso), ParseUtc(nowIso));
        });

        // kind 仅写日志不落库（Modules/07 §3 定稿；预设色板已在上一行生效）
        await _opLog.LogAsync(OpCategory.Plot, "StoryArc", dto.Id, "Create",
            $"新建故事线「{dto.Name}」（预设类型 {kind}，推荐色 {dto.Color}）", ct);
        return dto;
    }

    // ==================== 剧情卡 ====================

    /// <summary>
    /// 列出剧情卡（arcId 为 null 查全书）：卡行联故事线名；关联章节/事件 id 集分两次分组查询后内存拼装
    /// （仅 id 集轻量拼装，不属于全量载入内存过滤红线——过滤条件已下推 SQL）。
    /// </summary>
    public async Task<IReadOnlyList<PlotCardDto>> GetCardsAsync(long? arcId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // 卡片主查询（arc 过滤下推；看板列序 Idea→Drafted→Final→Discarded）
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(
                long Id, long ArcId, string ArcName, string Title, string Content, string Status, int SortOrder,
                string CreatedAt, string UpdatedAt)>(
            """
            SELECT p.id, p.arc_id, sa.name AS ArcName, p.title, p.content, p.status, p.sort_order, p.created_at, p.updated_at
            FROM PlotCard p
            JOIN StoryArc sa ON sa.id = p.arc_id
            """ + (arcId is not null ? " WHERE p.arc_id = @arcId" : string.Empty) +
            """
             ORDER BY p.arc_id,
                     CASE p.status WHEN 'Idea' THEN 0 WHEN 'Drafted' THEN 1 WHEN 'Final' THEN 2 ELSE 3 END,
                     p.sort_order, p.id
            """,
            new { arcId }));

        // 挂载关系分查询（CardLink / PlotCardEventLink），按卡分组后拼进 DTO
        var chapterIds = await db.ReadAsync(conn => conn.QueryAsync<(long CardId, long ChapterId)>(
            "SELECT cl.card_id, cl.chapter_id FROM CardLink cl " +
            (arcId is not null
                ? "JOIN PlotCard p ON p.id = cl.card_id WHERE p.arc_id = @arcId "
                : string.Empty) + "ORDER BY cl.id", new { arcId }));
        var eventIds = await db.ReadAsync(conn => conn.QueryAsync<(long CardId, long EventId)>(
            "SELECT l.card_id, l.event_id FROM PlotCardEventLink l " +
            (arcId is not null
                ? "JOIN PlotCard p ON p.id = l.card_id WHERE p.arc_id = @arcId "
                : string.Empty) + "ORDER BY l.id", new { arcId }));

        var chaptersByCard = chapterIds.GroupBy(r => r.CardId).ToDictionary(g => g.Key, g => g.Select(r => r.ChapterId).ToList());
        var eventsByCard = eventIds.GroupBy(r => r.CardId).ToDictionary(g => g.Key, g => g.Select(r => r.EventId).ToList());

        return rows.Select(r => new PlotCardDto(
            r.Id, r.ArcId, r.ArcName, r.Title, r.Content, ParseEnum<PlotCardStatus>(r.Status), r.SortOrder,
            chaptersByCard.GetValueOrDefault(r.Id, new List<long>()),
            eventsByCard.GetValueOrDefault(r.Id, new List<long>()),
            ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>新建剧情卡：默认 Idea 态；sort_order 缺省追加到同故事线末尾（当前最大 +1）。</summary>
    public async Task<PlotCardDto> CreateCardAsync(PlotCardEditDto edit, CancellationToken ct)
    {
        ValidateEdit(edit);
        var db = RequireOpenProject();

        var dto = await db.WriteAsync(async conn =>
        {
            await EnsureArcExistsAsync(conn, edit.ArcId);
            // 列内顺序缺省追加到末尾（同线最大 +1；写信号量已串行化并发）
            var sortOrder = edit.SortOrder
                            ?? ((await conn.ExecuteScalarAsync<int?>(
                                "SELECT MAX(sort_order) FROM PlotCard WHERE arc_id = @arcId", new { arcId = edit.ArcId })) ?? 0) + 1;
            var arcName = await conn.ExecuteScalarAsync<string>("SELECT name FROM StoryArc WHERE id = @arcId", new { arcId = edit.ArcId });
            var nowIso = UtcIso();
            await conn.ExecuteAsync(
                "INSERT INTO PlotCard (arc_id, title, content, status, sort_order, created_at, updated_at) " +
                "VALUES (@arcId, @title, @content, 'Idea', @sortOrder, @nowIso, @nowIso)",
                new { arcId = edit.ArcId, title = edit.Title.Trim(), content = edit.Content ?? string.Empty, sortOrder, nowIso });
            var id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 主键回读
            return new PlotCardDto(id, edit.ArcId, arcName ?? string.Empty, edit.Title.Trim(), edit.Content ?? string.Empty,
                PlotCardStatus.Idea, sortOrder, Array.Empty<long>(), Array.Empty<long>(), ParseUtc(nowIso), ParseUtc(nowIso));
        });

        await _opLog.LogAsync(OpCategory.Plot, "PlotCard", dto.Id, "Create", $"新建剧情卡「{dto.Title}」", ct);
        return dto;
    }

    /// <summary>更新卡片标题/梗概/所属故事线/列内顺序（status 不经本方法变更，流转只走 MoveCardAsync 单事务）。</summary>
    public async Task UpdateCardAsync(long cardId, PlotCardEditDto edit, CancellationToken ct)
    {
        ValidateEdit(edit);
        var db = RequireOpenProject();

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 读-改-写原子（卡片行存在性校验与更新同事务）
            try
            {
                var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM PlotCard WHERE id = @cardId", new { cardId }, tx);
                if (exists == 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"剧情卡 #{cardId} 不存在，无法更新。");
                }
                await EnsureArcExistsAsync(conn, edit.ArcId);

                await conn.ExecuteAsync(
                    "UPDATE PlotCard SET arc_id = @arcId, title = @title, content = @content, " +
                    "sort_order = COALESCE(@sortOrder, sort_order), updated_at = @nowIso WHERE id = @cardId",
                    new { arcId = edit.ArcId, title = edit.Title.Trim(), content = edit.Content ?? string.Empty,
                          sortOrder = edit.SortOrder, nowIso = UtcIso(), cardId }, tx);
                tx.Commit(); // 卡片元信息更新原子提交
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "剧情卡更新失败：数据库未修改，请稍后重试。", ex);
            }
        });

        await _opLog.LogAsync(OpCategory.Plot, "PlotCard", cardId, "Update", $"更新剧情卡 #{cardId}", ct);
    }

    /// <summary>
    /// 拖拽流转（单事务）：改 status + sort_order + updated_at；拖入 Final 必须已关联至少 1 章（P-03，
    /// 未满足抛 InvalidArgument 中文话术由 UI Toast 回弹）；状态实际变化时广播 CardStatusChangedMessage。
    /// </summary>
    public async Task MoveCardAsync(long cardId, PlotCardStatus newStatus, int newSortOrder, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var oldStatus = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 状态 + 列序同事务（看板拖拽落库红线，Modules/07 §6.2）
            try
            {
                var current = await conn.QuerySingleOrDefaultAsync<string>(
                    "SELECT status FROM PlotCard WHERE id = @cardId", new { cardId }, tx);
                if (current is null)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"剧情卡 #{cardId} 不存在，无法移动。");
                }

                // P-03 校验：未关联章节的卡禁止进入"已定稿"列（与 UI 弹窗校验双保险，本层为权威）
                if (newStatus == PlotCardStatus.Final)
                {
                    var linked = await conn.ExecuteScalarAsync<long>(
                        "SELECT COUNT(*) FROM CardLink WHERE card_id = @cardId", new { cardId }, tx);
                    if (linked == 0)
                    {
                        throw new MojingException(ErrorCode.InvalidArgument,
                            "该剧情卡还没有关联任何章节，不能移入「已定稿」列。请先在卡片详情中挂载至少一章。");
                    }
                }

                await conn.ExecuteAsync(
                    "UPDATE PlotCard SET status = @status, sort_order = @sortOrder, updated_at = @nowIso WHERE id = @cardId",
                    new { status = newStatus.ToString(), sortOrder = newSortOrder, nowIso = UtcIso(), cardId }, tx);
                tx.Commit(); // 看板流转原子提交（失败整体回滚，UI 回弹原位）
                return ParseEnum<PlotCardStatus>(current);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "看板移动失败：数据库未修改，请稍后重试。", ex);
            }
        });

        // 状态实际变化才广播（同列重排只改 sort_order，不触发看板联动）
        if (oldStatus != newStatus)
        {
            WeakReferenceMessenger.Default.Send(new CardStatusChangedMessage(cardId, oldStatus, newStatus)); // 事务外广播
        }
        await _opLog.LogAsync(OpCategory.Plot, "PlotCard", cardId, "Move",
            $"剧情卡 #{cardId} 流转：{oldStatus} → {newStatus}", ct);
        _log.Info("PlotBoard", $"剧情卡 #{cardId} 流转 {oldStatus} → {newStatus}");
    }

    // ==================== 卡片↔章节 / 卡片↔事件 挂载 ====================

    /// <summary>挂载章节（CardLink 唯一键幂等；目标章须存在且未进回收站）。</summary>
    public async Task LinkChapterAsync(long cardId, long chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureCardExistsAsync(conn, cardId);
            // 回收站章不可挂载（deleted_at 非空视为已删，M6/M7 语义一致）
            var chapterExists = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM Chapter WHERE id = @chapterId AND deleted_at IS NULL", new { chapterId });
            if (chapterExists == 0)
            {
                throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在或已在回收站，无法挂载。");
            }
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO CardLink (card_id, chapter_id) VALUES (@cardId, @chapterId)",
                new { cardId, chapterId }); // 重复挂载幂等跳过
        });
        await _opLog.LogAsync(OpCategory.Plot, "CardLink", cardId, "Link", $"剧情卡 #{cardId} 挂载章节 #{chapterId}", ct);
    }

    /// <summary>解除章节挂载（未挂载幂等跳过；删章级联清理由外键承担）。</summary>
    public async Task UnlinkChapterAsync(long cardId, long chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureCardExistsAsync(conn, cardId);
            await conn.ExecuteAsync(
                "DELETE FROM CardLink WHERE card_id = @cardId AND chapter_id = @chapterId",
                new { cardId, chapterId }); // 0 行删除视为幂等成功
        });
        await _opLog.LogAsync(OpCategory.Plot, "CardLink", cardId, "Unlink", $"剧情卡 #{cardId} 解除章节 #{chapterId}", ct);
    }

    /// <summary>关联时间轴事件（PlotCardEventLink，AD-061；唯一键幂等）。</summary>
    public async Task LinkEventAsync(long cardId, long eventId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureCardExistsAsync(conn, cardId);
            var eventExists = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM TimelineEvent WHERE id = @eventId", new { eventId });
            if (eventExists == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"时间线事件 #{eventId} 不存在，无法关联。");
            }
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO PlotCardEventLink (card_id, event_id) VALUES (@cardId, @eventId)",
                new { cardId, eventId }); // 重复关联幂等跳过
        });
        await _opLog.LogAsync(OpCategory.Plot, "PlotCardEventLink", cardId, "Link", $"剧情卡 #{cardId} 关联事件 #{eventId}", ct);
    }

    /// <summary>解除事件关联（未关联幂等跳过）。</summary>
    public async Task UnlinkEventAsync(long cardId, long eventId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureCardExistsAsync(conn, cardId);
            await conn.ExecuteAsync(
                "DELETE FROM PlotCardEventLink WHERE card_id = @cardId AND event_id = @eventId",
                new { cardId, eventId }); // 0 行删除视为幂等成功
        });
        await _opLog.LogAsync(OpCategory.Plot, "PlotCardEventLink", cardId, "Unlink", $"剧情卡 #{cardId} 解除事件 #{eventId}", ct);
    }

    // ==================== 进度聚合 ====================

    /// <summary>
    /// 进度聚合（全书/卷/故事线三级）：字数一律读 Chapter.word_count 缓存（AD-007 不重算），
    /// 完成章数 = status='Completed'，全部排除回收站章；故事线字数经 CardLink 折算去重
    /// （同章被同线多卡关联只计一次，DISTINCT chapter_id 后联章求和）。
    /// </summary>
    public async Task<PlotProgressDto> GetProgressAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            // 全书口径（一次聚合；AD-042 百万字聚合走索引 ≤100ms 目标）
            var total = await conn.QuerySingleAsync<(long Words, long Chapters, long Completed)>(
                """
                SELECT COALESCE(SUM(word_count), 0), COUNT(*),
                       COALESCE(SUM(CASE WHEN status = 'Completed' THEN 1 ELSE 0 END), 0)
                FROM Chapter WHERE deleted_at IS NULL
                """);

            // 各卷（LEFT JOIN 保空卷；"未分卷"章独立成组）
            var volumeRows = await conn.QueryAsync<(long? VolumeId, string Title, long Words, long Chapters, long Completed)>(
                """
                SELECT v.id, v.title, COALESCE(SUM(c.word_count), 0), COUNT(c.id),
                       COALESCE(SUM(CASE WHEN c.status = 'Completed' THEN 1 ELSE 0 END), 0)
                FROM Volume v
                LEFT JOIN Chapter c ON c.volume_id = v.id AND c.deleted_at IS NULL
                GROUP BY v.id, v.title ORDER BY v.sort_order, v.id
                """);
            var unassigned = await conn.QuerySingleAsync<(long Words, long Chapters, long Completed)>(
                """
                SELECT COALESCE(SUM(word_count), 0), COUNT(*),
                       COALESCE(SUM(CASE WHEN status = 'Completed' THEN 1 ELSE 0 END), 0)
                FROM Chapter WHERE volume_id IS NULL AND deleted_at IS NULL
                """);
            var volumes = volumeRows
                .Select(r => new VolumeProgressDto(r.VolumeId, r.Title, r.Words, (int)r.Chapters, (int)r.Completed))
                .ToList();
            if (unassigned.Chapters > 0) // 无未分卷章时不输出空组
            {
                volumes.Add(new VolumeProgressDto(null, "未分卷", unassigned.Words, (int)unassigned.Chapters, (int)unassigned.Completed));
            }

            // 各故事线：卡片数/已定稿数 + CardLink 折算去重字数（DISTINCT 章去重后求和）
            var arcRows = await conn.QueryAsync<(long Id, string Name, string Color, long CardCount, long FinalCount, long Words)>(
                """
                SELECT sa.id, sa.name, sa.color,
                       (SELECT COUNT(*) FROM PlotCard p WHERE p.arc_id = sa.id) AS CardCount,
                       (SELECT COUNT(*) FROM PlotCard p WHERE p.arc_id = sa.id AND p.status = 'Final') AS FinalCount,
                       (SELECT COALESCE(SUM(ch.word_count), 0)
                          FROM (SELECT DISTINCT cl.chapter_id
                                  FROM CardLink cl JOIN PlotCard p ON p.id = cl.card_id
                                 WHERE p.arc_id = sa.id) d
                          JOIN Chapter ch ON ch.id = d.chapter_id AND ch.deleted_at IS NULL) AS Words
                FROM StoryArc sa ORDER BY sa.id
                """);
            var arcs = arcRows.Select(r => new ArcProgressDto(r.Id, r.Name, r.Color, r.Words,
                (int)r.CardCount, (int)r.FinalCount)).ToList();

            return new PlotProgressDto(total.Words, (int)total.Chapters, (int)total.Completed, volumes, arcs);
        });
    }

    // ==================== 私有辅助 ====================

    /// <summary>卡片编辑公共校验（标题必填、故事线必选）。</summary>
    private static void ValidateEdit(PlotCardEditDto edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(edit.Title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "剧情卡标题不能为空。");
        }
        if (edit.ArcId <= 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "剧情卡必须选择所属故事线。");
        }
    }

    /// <summary>校验故事线存在（不存在抛 InvalidArgument）。</summary>
    private static async Task EnsureArcExistsAsync(SqliteConnection conn, long arcId)
    {
        var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM StoryArc WHERE id = @arcId", new { arcId });
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"故事线 #{arcId} 不存在。");
        }
    }

    /// <summary>校验剧情卡存在（不存在抛 InvalidArgument——错误码清单未设剧情卡专用码，统归参数非法）。</summary>
    private static async Task EnsureCardExistsAsync(SqliteConnection conn, long cardId)
    {
        var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM PlotCard WHERE id = @cardId", new { cardId });
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"剧情卡 #{cardId} 不存在。");
        }
    }

    /// <summary>枚举文本容错解析（非法值回退默认成员；status 由 DB CHECK 锁定，容错仅为防御）。</summary>
    private static T ParseEnum<T>(string value) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : default;

    /// <summary>库内 UTC 文本 → DateTime（与既有服务同口径；解析失败回退 Unix 纪元）。</summary>
    private static DateTime ParseUtc(string iso)
        => DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var value) ? value : DateTime.UnixEpoch;
}
