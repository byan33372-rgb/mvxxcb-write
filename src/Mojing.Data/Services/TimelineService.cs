using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 时间线服务（ITimelineService 实现）：纪元/事件 CRUD、排序键解析落库、事件↔词条联动。
/// 主要职责：story_time_raw 原样保留（永不改写，AD-013）+ story_sort_key 十六位分段键（M0 §1.1）+
/// time_precision 精度归类（相对时间继承锚点精度，M0 §3.1 第 3 类）；ReorderEras 单事务批量重算；
/// 变更事务提交后广播 TimelineChangedMessage（Architecture/05 §2）。
/// 所属 Mojing.Data；全部写经 ProjectDatabase.WriteAsync 收口，多语句操作用 BeginImmediate 单事务（Architecture/05 §10）。
/// </summary>
public sealed class TimelineService : ITimelineService
{
    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;  // 操作日志（时间线类操作审计）
    private readonly ILogWriter _log;              // 应用日志
    private readonly TimeKeyResolver _resolver = new(); // 排序键解析器（纯算法零 IO；锚点键/纪元序由本服务查库传入）

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器。</param>
    public TimelineService(IProjectDbProvider provider, IOperationLogService opLog, ILogWriter log)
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

    // ==================== 纪元 ====================

    /// <summary>列出全部纪元（sort_order → id 稳定排序；读连接查询，无事务）。</summary>
    public async Task<IReadOnlyList<StoryEraDto>> GetErasAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Name, int SortOrder, string CreatedAt, string UpdatedAt)>(
            "SELECT id, name, sort_order, created_at, updated_at FROM StoryEra ORDER BY sort_order, id"));
        return rows.Select(r => new StoryEraDto(r.Id, r.Name, r.SortOrder, ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>
    /// 新建纪元：名称必填；sortOrder ≤ 0 自动取现有最大值 +1 追加到末尾。
    /// 单事务 INSERT（created_at/updated_at 同值写入）；提交后写操作日志（Timeline 类目）。
    /// </summary>
    public async Task<StoryEraDto> CreateEraAsync(string name, int sortOrder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "纪元名称不能为空。");
        }

        var db = RequireOpenProject();
        var trimmed = name.Trim();
        var duplicated = await db.ReadAsync(conn => conn.ExecuteScalarAsync<int?>(
            "SELECT id FROM StoryEra WHERE name = @name", new { name = trimmed }));
        if (duplicated is not null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"已存在同名纪元「{trimmed}」，请换一个名称。");
        }
        var dto = await db.WriteAsync(async conn =>
        {
            // 排序值缺省取现有最大 +1（与 ChapterTreeService 同策略；写信号量已串行化并发写）
            var effectiveOrder = sortOrder;
            if (effectiveOrder <= 0)
            {
                effectiveOrder = ((await conn.ExecuteScalarAsync<int?>("SELECT MAX(sort_order) FROM StoryEra")) ?? 0) + 1;
            }

            var nowIso = UtcIso();
            // 新建纪元：单语句自动事务即可（无多表一致性诉求）
            await conn.ExecuteAsync(
                "INSERT INTO StoryEra (name, sort_order, created_at, updated_at) VALUES (@name, @order, @nowIso, @nowIso)",
                new { name = trimmed, order = effectiveOrder, nowIso });
            var id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 主键回读（同连接内）
            return new StoryEraDto(id, trimmed, effectiveOrder, ParseUtc(nowIso), ParseUtc(nowIso));
        });

        await _opLog.LogAsync(OpCategory.Timeline, "StoryEra", dto.Id, "Create", $"新建纪元「{dto.Name}」", ct);
        _log.Info("Timeline", $"纪元 #{dto.Id}「{dto.Name}」已创建，序 {dto.SortOrder}");
        return dto;
    }

    /// <summary>
    /// 重命名纪元（v1.0.16）：同名校验（排除自身）；仅更新 name/updated_at，事件 story_sort_key 与引用不动。
    /// </summary>
    public async Task<StoryEraDto> RenameEraAsync(long eraId, string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "纪元名称不能为空。");
        }
        var trimmed = name.Trim();
        var db = RequireOpenProject();
        var dto = await db.WriteAsync(async conn =>
        {
            var row = await conn.QuerySingleOrDefaultAsync<(long Id, int SortOrder, string CreatedAt)>(
                "SELECT id, sort_order, created_at FROM StoryEra WHERE id = @eraId", new { eraId });
            if (row.Id == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, "纪元不存在（可能已被删除），请刷新后重试。");
            }
            var dup = await conn.ExecuteScalarAsync<int?>(
                "SELECT id FROM StoryEra WHERE name = @name AND id <> @eraId", new { name = trimmed, eraId });
            if (dup is not null)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"已存在同名纪元「{trimmed}」，请换一个名称。");
            }
            var nowIso = UtcIso();
            await conn.ExecuteAsync(
                "UPDATE StoryEra SET name = @name, updated_at = @nowIso WHERE id = @eraId",
                new { name = trimmed, nowIso, eraId });
            return new StoryEraDto(row.Id, trimmed, row.SortOrder, ParseUtc(row.CreatedAt), ParseUtc(nowIso));
        });
        await _opLog.LogAsync(OpCategory.Timeline, "StoryEra", dto.Id, "Update", $"重命名纪元「{dto.Name}」", ct);
        _log.Info("Timeline", $"纪元 #{dto.Id} 重命名为「{dto.Name}」");
        return dto;
    }

    /// <summary>
    /// 删除纪元（v1.0.16）：纪元下仍有事件时拒绝（era_id NOT NULL + ON DELETE RESTRICT 语义，
    /// 话术引导先删/迁移事件）；空纪元单语句删除。
    /// </summary>
    public async Task DeleteEraAsync(long eraId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var name = await db.WriteAsync(async conn =>
        {
            var row = await conn.QuerySingleOrDefaultAsync<(long Id, string Name)>(
                "SELECT id, name FROM StoryEra WHERE id = @eraId", new { eraId });
            if (row.Id == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, "纪元不存在（可能已被删除），请刷新后重试。");
            }
            var eventCount = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM TimelineEvent WHERE era_id = @eraId", new { eraId });
            if (eventCount > 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument,
                    $"纪元「{row.Name}」下仍有 {eventCount} 个事件，请先删除或迁移这些事件后再删纪元。");
            }
            await conn.ExecuteAsync("DELETE FROM StoryEra WHERE id = @eraId", new { eraId });
            return row.Name;
        });
        await _opLog.LogAsync(OpCategory.Timeline, "StoryEra", eraId, "Delete", $"删除纪元「{name}」", ct);
        _log.Info("Timeline", $"纪元 #{eraId}「{name}」已删除");
    }

    /// <summary>
    /// 重排纪元（单事务）：清单内纪元按传入顺序重编 sort_order=1..N，未列入者按旧序追加在后；
    /// 逐纪元批量重算旗下全部事件的 story_sort_key 纪元段（新 key = 新序×10^12 + 旧 key 去旧纪元段，
    /// 只改 key 不改 raw、不产生新时间语义，M6 §3.3）；key=0（待定区）事件保持哨兵不动（AD-026）。
    /// </summary>
    public async Task ReorderErasAsync(IReadOnlyList<long> eraIdsInOrder, CancellationToken ct)
    {
        if (eraIdsInOrder is null || eraIdsInOrder.Count == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "纪元排序清单不能为空。");
        }
        if (eraIdsInOrder.Distinct().Count() != eraIdsInOrder.Count)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "纪元排序清单中存在重复纪元。");
        }

        var db = RequireOpenProject();
        var movedEvents = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 全部纪元序 + 事件 key 重算必须原子（半途失败回滚旧序）
            try
            {
                // 读旧序快照：重算纪元段需旧值参与算术（旧 key − 旧纪元段 + 新纪元段）
                var existing = (await conn.QueryAsync<(long Id, int SortOrder)>(
                    "SELECT id, sort_order FROM StoryEra ORDER BY sort_order, id", null, tx)).ToList();
                var oldOrder = existing.ToDictionary(e => e.Id, e => (long)e.SortOrder);
                foreach (var eraId in eraIdsInOrder)
                {
                    if (!oldOrder.ContainsKey(eraId))
                    {
                        throw new MojingException(ErrorCode.InvalidArgument, $"纪元 #{eraId} 不存在，无法重排。");
                    }
                }

                // 新顺序 = 清单内按传入序 + 清单外按旧序追加在后（保证全部纪元拿到唯一 sort_order）
                var ordered = eraIdsInOrder
                    .Concat(existing.Select(e => e.Id).Where(id => !eraIdsInOrder.Contains(id)))
                    .ToList();

                var nowIso = UtcIso();
                var totalMoved = 0;
                for (var i = 0; i < ordered.Count; i++)
                {
                    var eraId = ordered[i];
                    var newSeq = i + 1; // 纪元序 1..N（M0 §1.1：era_seq 取 StoryEra.sort_order）
                    var oldSeq = oldOrder[eraId];

                    // 更新纪元行 sort_order（同事务）
                    await conn.ExecuteAsync(
                        "UPDATE StoryEra SET sort_order = @newSeq, updated_at = @nowIso WHERE id = @eraId",
                        new { newSeq, nowIso, eraId }, tx);

                    // 批量重算该纪元全部事件的纪元段（防御条件：旧 key 低于旧纪元段或为 0 的事件不动）
                    var moved = await conn.ExecuteAsync(
                        """
                        UPDATE TimelineEvent
                        SET story_sort_key = @newSeq * 1000000000000 + (story_sort_key - @oldSeq * 1000000000000),
                            updated_at = @nowIso
                        WHERE era_id = @eraId
                          AND story_sort_key >= @oldSeq * 1000000000000
                          AND story_sort_key > 0
                        """,
                        new { newSeq, oldSeq, nowIso, eraId }, tx);
                    totalMoved += moved;
                }

                tx.Commit(); // 纪元序与事件 key 同事务提交（任一步失败整体回滚）
                return totalMoved;
            }
            catch (MojingException)
            {
                throw; // 业务异常直接上抛，事务由 using 回滚
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "纪元重排失败：数据库未修改，请稍后重试。", ex);
            }
        });

        await _opLog.LogAsync(OpCategory.Timeline, "StoryEra", null, "Reorder",
            $"纪元重排完成，重算 {movedEvents} 个事件排序键", ct);
        _log.Info("Timeline", $"纪元重排完成，重算 {movedEvents} 个事件 key");
    }

    // ==================== 事件 ====================

    /// <summary>
    /// 按过滤条件查询事件：eraIds/arcIds/entryIds/排序键区间全部下推 SQL（M6 §2 禁止内存过滤），
    /// 按 story_sort_key → id 升序（三视图统一口径）；左联故事线/章节补展示名。
    /// </summary>
    public async Task<IReadOnlyList<TimelineEventDto>> GetEventsAsync(TimelineFilter filter, CancellationToken ct)
    {
        var db = RequireOpenProject();
        filter ??= new TimelineFilter(); // null 过滤 = 全量（按 key 升序）

        // 动态拼 WHERE（全部参数化 IN，无字符串插值注入面）
        var conditions = new List<string>();
        var param = new DynamicParameters();
        if (filter.EraIds is { Count: > 0 })
        {
            conditions.Add("e.era_id IN @EraIds");
            param.Add("EraIds", filter.EraIds);
        }
        if (filter.ArcIds is { Count: > 0 })
        {
            conditions.Add("e.arc_id IN @ArcIds");
            param.Add("ArcIds", filter.ArcIds);
        }
        if (filter.EntryIds is { Count: > 0 })
        {
            // 词条过滤经 TimelineEventLink 联表下推（任意 role 命中即算，M6 §5.1 人物/地点筛选）
            conditions.Add("EXISTS (SELECT 1 FROM TimelineEventLink l WHERE l.event_id = e.id AND l.entry_id IN @EntryIds)");
            param.Add("EntryIds", filter.EntryIds);
        }
        if (filter.MinSortKey is not null)
        {
            conditions.Add("e.story_sort_key >= @MinKey");
            param.Add("MinKey", filter.MinSortKey.Value);
        }
        if (filter.MaxSortKey is not null)
        {
            conditions.Add("e.story_sort_key <= @MaxKey");
            param.Add("MaxKey", filter.MaxSortKey.Value);
        }
        var where = conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : string.Empty;

        var rows = await db.ReadAsync(conn => conn.QueryAsync<(
                long Id, long EraId, string Title, string Description, long SortKey, string TimeRaw, string Precision,
                long? ArcId, string? ArcName, long? ChapterId, string? ChapterTitle, string CreatedAt, string UpdatedAt)>(
            """
            SELECT e.id, e.era_id, e.title, e.description, e.story_sort_key, e.story_time_raw, e.time_precision,
                   e.arc_id, sa.name AS ArcName, e.narrative_chapter_id, c.title AS ChapterTitle, e.created_at, e.updated_at
            FROM TimelineEvent e
            LEFT JOIN StoryArc sa ON sa.id = e.arc_id
            LEFT JOIN Chapter c ON c.id = e.narrative_chapter_id
            """ + where + " ORDER BY e.story_sort_key, e.id",
            param));

        return rows.Select(r => new TimelineEventDto(
            r.Id, r.EraId, r.Title, r.Description, r.SortKey, r.TimeRaw,
            ParsePrecision(r.Precision), r.ArcId, r.ArcName, r.ChapterId, r.ChapterTitle,
            ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>
    /// 新建事件：era_seq=纪元当前 sort_order；相对时间=锚点键+偏移（锚点缺失→待定区，强制锚点 AD-026）；
    /// 相对时间精度继承锚点事件；原文原样落库永不改写。提交后广播 TimelineChangedMessage。
    /// </summary>
    public async Task<TimelineEventDto> CreateEventAsync(TimelineEventEditDto edit, CancellationToken ct)
    {
        ValidateEventEdit(edit);
        var db = RequireOpenProject();

        var dto = await db.WriteAsync(async conn =>
        {
            // 纪元必须存在（era_seq 参与分段键；前置校验给出可读话术，外键兜底）
            var era = await conn.QuerySingleOrDefaultAsync<(long Id, int SortOrder)>(
                "SELECT id, sort_order FROM StoryEra WHERE id = @eraId", new { eraId = edit.EraId });
            if (era == default)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"纪元 #{edit.EraId} 不存在，无法创建事件。");
            }
            await ValidateReferencesAsync(conn, edit.ArcId, edit.NarrativeChapterId); // 泳道/挂载章可空列校验

            // 锚点事件键+精度由服务查库传入（相对时间强制锚点，AD-026）；锚点不存在/待定区视为未锚定
            var anchor = await GetAnchorAsync(conn, edit.AnchorEventId);

            // 解析排序键（失败→哨兵 0 待定区）与精度（相对时间继承锚点精度，M0 §3.1 第 3 类）
            var sortKey = _resolver.Resolve(edit.StoryTimeRaw, anchor.Key, era.SortOrder);
            var precision = ResolvePrecision(edit.StoryTimeRaw, anchor.Key, anchor.Precision);

            var nowIso = UtcIso();
            // 单事务 INSERT：原文原样存、key/precision 由解析器产出（永不回写原文，AD-013）
            await conn.ExecuteAsync(
                """
                INSERT INTO TimelineEvent
                    (era_id, title, description, story_sort_key, story_time_raw, time_precision, arc_id, narrative_chapter_id, created_at, updated_at)
                VALUES (@eraId, @title, @description, @sortKey, @timeRaw, @precision, @arcId, @chapterId, @nowIso, @nowIso)
                """,
                new
                {
                    eraId = edit.EraId,
                    title = edit.Title.Trim(),
                    description = edit.Description ?? string.Empty,
                    sortKey,
                    timeRaw = edit.StoryTimeRaw ?? string.Empty, // raw 原样保留，永不改写
                    precision = ToDbPrecision(precision),        // OrderOnly → Fuzzy（DB CHECK 锁三值）
                    arcId = edit.ArcId,
                    chapterId = edit.NarrativeChapterId,
                    nowIso,
                });
            var id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 主键回读（同连接内）
            return new TimelineEventDto(id, edit.EraId, edit.Title.Trim(), edit.Description ?? string.Empty,
                sortKey, edit.StoryTimeRaw ?? string.Empty, ToEnumPrecision(precision),
                edit.ArcId, null, edit.NarrativeChapterId, null, ParseUtc(nowIso), ParseUtc(nowIso));
        });

        await BroadcastTimelineChangedAsync(new[] { dto.Id }, $"新建事件「{dto.Title}」", ct);
        return dto;
    }

    /// <summary>
    /// 更新事件：标题/描述/泳道/挂载章直更；排序键规则——原文变更即重解析（相对时间按新锚点）；
    /// 原文未变仅换纪元时只重算纪元段（保留年内语义，不重推时间语义）；key=0 事件保持待定区。
    /// 读-改-写在 BeginImmediate 单事务内完成。
    /// </summary>
    public async Task UpdateEventAsync(long eventId, TimelineEventEditDto edit, CancellationToken ct)
    {
        ValidateEventEdit(edit);
        var db = RequireOpenProject();

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 行读-改-写原子（并发更新不产生半成品行）
            try
            {
                var current = await conn.QuerySingleOrDefaultAsync<(
                    long Id, long EraId, string Title, string Description, long SortKey, string TimeRaw,
                    string Precision, long? ArcId, long? ChapterId)>(
                    "SELECT id, era_id, title, description, story_sort_key, story_time_raw, time_precision, arc_id, narrative_chapter_id " +
                    "FROM TimelineEvent WHERE id = @eventId", new { eventId }, tx);
                if (current == default)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"时间线事件 #{eventId} 不存在，无法更新。");
                }

                // 纪元存在性（era_seq 取新纪元当前 sort_order）
                var era = await conn.QuerySingleOrDefaultAsync<(long Id, int SortOrder)>(
                    "SELECT id, sort_order FROM StoryEra WHERE id = @eraId", new { eraId = edit.EraId }, tx);
                if (era == default)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"纪元 #{edit.EraId} 不存在，无法更新事件。");
                }
                await ValidateReferencesAsync(conn, edit.ArcId, edit.NarrativeChapterId);

                // ---- 排序键重算策略：原文变了 → 全量重解析；原文未变 → 仅纪元段随新纪元序重算 ----
                var newRaw = edit.StoryTimeRaw ?? string.Empty;
                var rawChanged = !string.Equals(newRaw, current.TimeRaw, StringComparison.Ordinal);
                long newKey;
                TimePrecision precision;
                if (rawChanged)
                {
                    var anchor = await GetAnchorAsync(conn, edit.AnchorEventId, tx); // 事务内读锚点保证一致性
                    newKey = _resolver.Resolve(newRaw, anchor.Key, era.SortOrder);
                    precision = ResolvePrecision(newRaw, anchor.Key, anchor.Precision);
                }
                else
                {
                    precision = ParsePrecision(current.Precision);
                    if (current.SortKey > 0)
                    {
                        // 原 key 去掉旧纪元段后换挂新纪元段（年内各段原样保留，与重排口径一致）
                        var oldEraSeq = (await conn.ExecuteScalarAsync<int?>(
                            "SELECT sort_order FROM StoryEra WHERE id = @oldEraId",
                            new { oldEraId = current.EraId }, tx)) ?? 0;
                        newKey = current.SortKey - oldEraSeq * TimeKeyResolver.EraScale + era.SortOrder * TimeKeyResolver.EraScale;
                    }
                    else
                    {
                        newKey = 0; // 待定区事件换纪元保持哨兵（作者补全原文后重新解析）
                    }
                }

                await conn.ExecuteAsync(
                    """
                    UPDATE TimelineEvent
                    SET era_id = @eraId, title = @title, description = @description,
                        story_sort_key = @newKey, story_time_raw = @timeRaw, time_precision = @precision,
                        arc_id = @arcId, narrative_chapter_id = @chapterId, updated_at = @nowIso
                    WHERE id = @eventId
                    """,
                    new
                    {
                        eraId = edit.EraId,
                        title = edit.Title.Trim(),
                        description = edit.Description ?? string.Empty,
                        newKey,
                        timeRaw = newRaw, // raw 原样写入（未变时与旧值逐字相同）
                        precision = ToDbPrecision(precision),
                        arcId = edit.ArcId,
                        chapterId = edit.NarrativeChapterId,
                        nowIso = UtcIso(),
                        eventId,
                    }, tx);
                tx.Commit(); // 单行更新原子提交
            }
            catch (MojingException)
            {
                throw; // 业务异常直接上抛，事务由 using 回滚
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "事件更新失败：数据库未修改，请稍后重试。", ex);
            }
        });

        await BroadcastTimelineChangedAsync(new[] { eventId }, $"更新事件 #{eventId}", ct);
    }

    /// <summary>删除事件（TimelineEventLink 级联清除；挂载章保留仅解除挂载，M6 §5.1）。提交后广播变更。</summary>
    public async Task DeleteEventAsync(long eventId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var deleted = await db.WriteAsync(conn => conn.ExecuteAsync(
            "DELETE FROM TimelineEvent WHERE id = @eventId", new { eventId })); // 关联行随外键级联清除
        if (deleted == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"时间线事件 #{eventId} 不存在，无法删除。");
        }

        await BroadcastTimelineChangedAsync(new[] { eventId }, $"删除事件 #{eventId}", ct);
    }

    /// <summary>
    /// 解析预览（不落库）：锚点键由服务查库传入；锚点缺失时按"无锚点"解析（相对表达 → 0 待定区）；
    /// 非相对原文以 era_seq=0 预览（正式落库走 Create/Update 的纪元感知路径，预览只看档位是否可解析）。
    /// </summary>
    public async Task<long> ResolveSortKeyAsync(string? storyTimeRaw, long? anchorEventId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var anchor = await db.ReadAsync(conn => GetAnchorAsync(conn, anchorEventId));
        return _resolver.Resolve(storyTimeRaw, anchor.Key);
    }

    // ==================== 事件↔词条联动（AD-012） ====================

    /// <summary>关联词条（UNIQUE(event_id, entry_id, role)；重复关联幂等跳过不报错）。</summary>
    public async Task LinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureEventExistsAsync(conn, eventId);
            await EnsureEntryExistsAsync(conn, entryId);
            // 幂等插入：唯一键命中即跳过（重复点"关联"不产生脏数据也不打断作者）
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO TimelineEventLink (event_id, entry_id, role) VALUES (@eventId, @entryId, @role)",
                new { eventId, entryId, role = role.ToString() });
        });
        await _opLog.LogAsync(OpCategory.Timeline, "TimelineEventLink", eventId, "Link",
            $"事件 #{eventId} 关联词条 #{entryId}（{role}）", ct);
    }

    /// <summary>解除词条关联（未关联时幂等跳过；删词条的级联清除由外键承担，AD-025 Q4）。</summary>
    public async Task UnlinkEntryAsync(long eventId, long entryId, TimelineRole role, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureEventExistsAsync(conn, eventId);
            await EnsureEntryExistsAsync(conn, entryId);
            await conn.ExecuteAsync(
                "DELETE FROM TimelineEventLink WHERE event_id = @eventId AND entry_id = @entryId AND role = @role",
                new { eventId, entryId, role = role.ToString() }); // 0 行删除视为幂等成功
        });
        await _opLog.LogAsync(OpCategory.Timeline, "TimelineEventLink", eventId, "Unlink",
            $"事件 #{eventId} 解除词条 #{entryId}（{role}）", ct);
    }

    /// <summary>列出事件关联的全部词条（词条名联表读 Entry 现值，不冗余副本，M6 §6）。</summary>
    public async Task<IReadOnlyList<EntryBriefDto>> GetLinkedEntriesAsync(long eventId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            await EnsureEventExistsAsync(conn, eventId);
            var rows = await conn.QueryAsync<(long EntryId, string Name, string Role)>(
                "SELECT l.entry_id, e.name, l.role FROM TimelineEventLink l " +
                "JOIN Entry e ON e.id = l.entry_id WHERE l.event_id = @eventId " +
                "ORDER BY l.role, e.name", new { eventId });
            return rows.Select(r => new EntryBriefDto(r.EntryId, r.Name, ParseEnum<TimelineRole>(r.Role))).ToList();
        });
    }

    // ==================== 私有辅助 ====================

    /// <summary>锚点查询结果（键 + 精度；精度供相对时间继承，M0 §3.1 第 3 类）。</summary>
    private readonly record struct AnchorInfo(long? Key, TimePrecision? Precision);

    /// <summary>查锚点事件键与精度；事件不存在/待定区（key=0）返回未锚定（相对时间随之落待定区）。</summary>
    private static async Task<AnchorInfo> GetAnchorAsync(SqliteConnection conn, long? eventId,
        SqliteTransaction? tx = null)
    {
        if (eventId is null or <= 0)
        {
            return default;
        }
        var row = await conn.QuerySingleOrDefaultAsync<(long SortKey, string Precision)>(
            "SELECT story_sort_key, time_precision FROM TimelineEvent WHERE id = @eventId", new { eventId }, tx);
        if (row == default || row.SortKey <= 0)
        {
            return default; // 锚点自身在待定区时不可锚定（避免 0+偏移的伪排序键）
        }
        return new AnchorInfo(row.SortKey, ParsePrecision(row.Precision));
    }

    /// <summary>
    /// 精度归类：相对时间（且已锚定）继承锚点事件精度（M0 §3.1 第 3 类"继承锚点"）；
    /// 其余按静态原文归类（空白 → OrderOnly，落库前由 ToDbPrecision 映射 Fuzzy）。
    /// </summary>
    private static TimePrecision ResolvePrecision(string? raw, long? anchorKey, TimePrecision? anchorPrecision)
        => TimeKeyResolver.IsRelative(raw) && anchorKey is > 0
            ? (anchorPrecision ?? TimePrecision.Fuzzy)
            : TimeKeyResolver.ClassifyPrecision(raw);

    /// <summary>事件编辑公共校验：标题必填（其余存在性在事务内按 id 校验）。</summary>
    private static void ValidateEventEdit(TimelineEventEditDto edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(edit.Title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "事件标题不能为空。");
        }
    }

    /// <summary>泳道/挂载章存在性校验（可空；填了就必须指向有效行，给出可读话术）。</summary>
    private static async Task ValidateReferencesAsync(SqliteConnection conn, long? arcId, long? chapterId)
    {
        if (arcId is not null)
        {
            var arcExists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM StoryArc WHERE id = @arcId", new { arcId });
            if (arcExists == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"泳道故事线 #{arcId} 不存在，无法保存事件。");
            }
        }
        if (chapterId is not null)
        {
            var chapterExists = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM Chapter WHERE id = @chapterId", new { chapterId });
            if (chapterExists == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"挂载章节 #{chapterId} 不存在，无法保存事件。");
            }
        }
    }

    /// <summary>校验事件存在（不存在抛 InvalidArgument——错误码清单未设时间线专用码，统归参数非法）。</summary>
    private static async Task EnsureEventExistsAsync(SqliteConnection conn, long eventId)
    {
        var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM TimelineEvent WHERE id = @eventId", new { eventId });
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"时间线事件 #{eventId} 不存在。");
        }
    }

    /// <summary>校验词条存在（词条缺失走专用错误码 EntryNotFound）。</summary>
    private static async Task EnsureEntryExistsAsync(SqliteConnection conn, long entryId)
    {
        var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Entry WHERE id = @entryId", new { entryId });
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在或已被删除。");
        }
    }

    /// <summary>广播时间线变更（事务提交后调用，Architecture/05 §2；只传 id 集不带内容）。</summary>
    private async Task BroadcastTimelineChangedAsync(IReadOnlyList<long> eventIds, string summary, CancellationToken ct)
    {
        WeakReferenceMessenger.Default.Send(new TimelineChangedMessage(eventIds)); // 事务外广播（失败不回滚业务）
        await _opLog.LogAsync(OpCategory.Timeline, "TimelineEvent", eventIds.Count == 1 ? eventIds[0] : null,
            "Change", summary, ct);
    }

    /// <summary>精度枚举 → DB 三值文本（OrderOnly 无 DB 值，映射 Fuzzy + UI 徽标，M6 §9-Q1 现状）。</summary>
    private static string ToDbPrecision(TimePrecision precision) => precision switch
    {
        TimePrecision.Exact => "Exact",
        TimePrecision.Month => "Month",
        _ => "Fuzzy",
    };

    /// <summary>精度枚举 → DTO 用枚举（与 DB 值同形；OrderOnly 落库即 Fuzzy，读回恒三值）。</summary>
    private static TimePrecision ToEnumPrecision(TimePrecision precision) => ToDbPrecision(precision) switch
    {
        "Exact" => TimePrecision.Exact,
        "Month" => TimePrecision.Month,
        _ => TimePrecision.Fuzzy,
    };

    /// <summary>DB 精度文本 → 枚举（CHECK 锁定值外容错为 Fuzzy）。</summary>
    private static TimePrecision ParsePrecision(string value) => value switch
    {
        "Exact" => TimePrecision.Exact,
        "Month" => TimePrecision.Month,
        _ => TimePrecision.Fuzzy,
    };

    /// <summary>枚举文本容错解析（非法值回退默认成员；role 等开放词表容错）。</summary>
    private static T ParseEnum<T>(string value) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : default;

    /// <summary>库内 UTC 文本 → DateTime（与既有服务同口径；解析失败回退 Unix 纪元）。</summary>
    private static DateTime ParseUtc(string iso)
        => DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var value) ? value : DateTime.UnixEpoch;
}
