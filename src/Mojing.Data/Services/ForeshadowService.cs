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
/// 伏笔台账服务（IForeshadowService 实现）：五态状态机流转、台账 CRUD、词条关联、未回收盘点。
/// 主要职责：状态机唯一入口校验（AD-046 五态；Planned→Planted→PendingPayoff→PaidOff 单向，
/// 违规跳级抛 InvalidArgument；PaidOff 必须 payoff_chapter_id、Abandoned 必须 note、回退/救回在 note 追加审计）；
/// 状态与章节字段同事务落库；提交后广播 ForeshadowChangedMessage。
/// 所属 Mojing.Data；全部写经 ProjectDatabase.WriteAsync 收口，多语句操作用 BeginImmediate 单事务（Architecture/05 §10）。
/// </summary>
public sealed class ForeshadowService : IForeshadowService
{
    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;  // 操作日志（剧情规划类操作审计）
    private readonly ILogWriter _log;              // 应用日志

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器。</param>
    public ForeshadowService(IProjectDbProvider provider, IOperationLogService opLog, ILogWriter log)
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

    /// <summary>审计行时间戳（本地时间，作者可读口径；追加写不覆盖，Modules/07 §5.1）。</summary>
    private static string AuditStamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    // ==================== 台账查询 ====================

    /// <summary>列出伏笔（status 过滤可空；按 id 升序）；埋设/回收章标题联表读现值。</summary>
    public async Task<IReadOnlyList<ForeshadowDto>> GetListAsync(ForeshadowStatus? status, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(
                long Id, string Title, string Description, string Status, long? PlantChapterId, string? PlantTitle,
                long? PayoffChapterId, string? PayoffTitle, long? ExpectedPayoffChapterId, string Note,
                string CreatedAt, string UpdatedAt)>(
            """
            SELECT f.id, f.title, f.description, f.status, f.plant_chapter_id, pc.title AS PlantTitle,
                   f.payoff_chapter_id, yc.title AS PayoffTitle, f.expected_payoff_chapter_id, f.note,
                   f.created_at, f.updated_at
            FROM Foreshadow f
            LEFT JOIN Chapter pc ON pc.id = f.plant_chapter_id
            LEFT JOIN Chapter yc ON yc.id = f.payoff_chapter_id
            """ + (status is not null ? " WHERE f.status = @status" : string.Empty) + " ORDER BY f.id",
            new { status = status?.ToString() }));

        // 关联词条 id 集分组查询（ForeshadowEntryLink，AD-061）
        var entryLinks = await db.ReadAsync(conn => conn.QueryAsync<(long ForeshadowId, long EntryId)>(
            "SELECT foreshadow_id, entry_id FROM ForeshadowEntryLink ORDER BY id"));
        var entriesByForeshadow = entryLinks.GroupBy(r => r.ForeshadowId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.EntryId).ToList());

        return rows.Select(r => new ForeshadowDto(
            r.Id, r.Title, r.Description, ParseEnum<ForeshadowStatus>(r.Status),
            r.PlantChapterId, r.PlantTitle, r.PayoffChapterId, r.PayoffTitle, r.ExpectedPayoffChapterId, r.Note,
            entriesByForeshadow.GetValueOrDefault(r.Id, new List<long>()),
            ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
    }

    /// <summary>
    /// 新建伏笔：起步 Planned（契约定稿）；plant_chapter_id 必填（指令红线——登记"埋在哪一章"），
    /// 章节存在性前置校验。提交后广播 ForeshadowChangedMessage。
    /// </summary>
    public async Task<ForeshadowDto> CreateAsync(ForeshadowEditDto edit, CancellationToken ct)
    {
        ValidateEdit(edit);
        if (edit.PlantChapterId is null or <= 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "新建伏笔必须指定首次埋设章节。");
        }

        var db = RequireOpenProject();
        var dto = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 校验 + 插入同事务（避免校验后章被并发删除）
            try
            {
                await EnsureChapterExistsAsync(conn, edit.PlantChapterId.Value, tx);
                if (edit.ExpectedPayoffChapterId is not null)
                {
                    await EnsureChapterExistsAsync(conn, edit.ExpectedPayoffChapterId.Value, tx);
                }

                var nowIso = UtcIso();
                await conn.ExecuteAsync(
                    "INSERT INTO Foreshadow (title, description, plant_chapter_id, payoff_chapter_id, " +
                    "expected_payoff_chapter_id, status, note, created_at, updated_at) " +
                    "VALUES (@title, @description, @plantChapterId, NULL, @expectedId, 'Planned', @note, @nowIso, @nowIso)",
                    new
                    {
                        title = edit.Title.Trim(),
                        description = edit.Description ?? string.Empty,
                        plantChapterId = edit.PlantChapterId,
                        expectedId = edit.ExpectedPayoffChapterId,
                        note = edit.Note ?? string.Empty,
                        nowIso,
                    }, tx);
                var id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读
                tx.Commit(); // 台账新建原子提交（status='Planned' 起步，契约 AD-046）
                return id;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "伏笔新建失败：数据库未修改，请稍后重试。", ex);
            }
        });

        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(dto)); // 事务外广播
        await _opLog.LogAsync(OpCategory.Plot, "Foreshadow", dto, "Create", $"新建伏笔「{edit.Title.Trim()}」", ct);
        return (await GetSingleAsync(dto, ct))!;
    }

    /// <summary>
    /// 编辑伏笔基础信息（IForeshadowService.UpdateAsync 实现）：仅 Planned/Planted/PendingPayoff 三态允许改写；
    /// PaidOff/Abandoned 已定案（终态）拒绝改写（InvalidArgument），与状态机"回退后才能再动"的红线一致。
    /// 仅更新标题/描述/预计回收章三列与 updated_at；状态、note 审计历史、埋设章不在更新列清单中，天然不被触碰。
    /// 预计回收章非空时前置校验章节存在（与 CreateAsync 同口径）；提交后广播 ForeshadowChangedMessage 并写 OperationLog。
    /// </summary>
    public async Task UpdateAsync(long foreshadowId, string title, string description, long? expectedPayoffChapterId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "伏笔名称不能为空。");
        }

        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 状态校验 + 三列更新同事务（校验后不被并发流转穿透）
            try
            {
                var current = await ReadStatusAsync(conn, foreshadowId, tx);
                // 终态拒绝改写：PaidOff/Abandoned 必须先经回退/救回流转回活动态才可编辑（任务契约）
                if (current is ForeshadowStatus.PaidOff or ForeshadowStatus.Abandoned)
                {
                    throw new MojingException(ErrorCode.InvalidArgument,
                        $"伏笔当前为「{ChineseStatus(current)}」，已定案不允许再编辑（如需修改请先回退或救回）。");
                }

                if (expectedPayoffChapterId is not null)
                {
                    await EnsureChapterExistsAsync(conn, expectedPayoffChapterId.Value, tx); // 预计回收章必须存在（话术优先于外键报错）
                }

                await conn.ExecuteAsync(
                    "UPDATE Foreshadow SET title = @title, description = @description, " +
                    "expected_payoff_chapter_id = @expectedId, updated_at = @nowIso WHERE id = @id",
                    new
                    {
                        title = title.Trim(),
                        description = description ?? string.Empty, // null 入参防御性清空（列非空约束）
                        expectedId = expectedPayoffChapterId,
                        nowIso = UtcIso(),
                        id = foreshadowId,
                    }, tx);
                tx.Commit(); // 编辑原子提交（状态/note/埋设章未被触碰）
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "伏笔编辑失败：数据库未修改，请稍后重试。", ex);
            }
        });

        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(foreshadowId)); // 事务外广播
        await _opLog.LogAsync(OpCategory.Plot, "Foreshadow", foreshadowId, "Update",
            $"编辑伏笔 #{foreshadowId}「{title.Trim()}」", ct); // 编辑动作写操作日志（任务契约）
        _log.Info("Foreshadow", $"伏笔 #{foreshadowId} 基础信息已编辑");
    }

    // ==================== 五态流转（状态机唯一入口族） ====================

    /// <summary>
    /// 标记已埋设：Planned→Planted（正向）；PendingPayoff→Planted（回退，审计）；Abandoned→Planted（救回，审计）。
    /// plant_chapter_id 已在 Create 登记（指令"Create 必填 plant_chapter_id"），此处不再改章。
    /// </summary>
    public Task MarkPlantedAsync(long id, string? auditNote, CancellationToken ct)
        => TransitionAsync(id, ForeshadowStatus.Planted, auditNote, ct);

    /// <summary>
    /// 标记待回收：Planted→PendingPayoff（正向）；PaidOff→PendingPayoff（回退，强制留审计）；
    /// Abandoned→PendingPayoff（救回，审计）；Planned 直接标记为跳级违规拒绝。
    /// </summary>
    public Task MarkPendingPayoffAsync(long id, string? auditNote, CancellationToken ct)
        => TransitionAsync(id, ForeshadowStatus.PendingPayoff, auditNote, ct);

    /// <summary>
    /// 标记已回收：Planted/PendingPayoff→PaidOff；payoff_chapter_id 必填且与状态同事务落库
    /// （DB CHECK 兜底 status='PaidOff' OR payoff_chapter_id IS NOT NULL，服务层先行给出可读话术）。
    /// </summary>
    public async Task MarkPaidAsync(long id, long payoffChapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 状态 + 回收章同事务（CHECK 耦合字段必同写）
            try
            {
                var current = await ReadStatusAsync(conn, id, tx);
                // 单向校验：仅 Planted/PendingPayoff 允许进入 PaidOff（Modules/07 §5.2 红线 1/2）
                if (current is not (ForeshadowStatus.Planted or ForeshadowStatus.PendingPayoff))
                {
                    throw new MojingException(ErrorCode.InvalidArgument,
                        $"伏笔当前为「{ChineseStatus(current)}」，不能标记为已回收（仅已埋设/待回收态可回收，禁止跳级）。");
                }

                await EnsureChapterExistsAsync(conn, payoffChapterId, tx); // 回收章必须存在（话术优先于 CHECK 报错）
                await conn.ExecuteAsync(
                    "UPDATE Foreshadow SET status = 'PaidOff', payoff_chapter_id = @payoffId, updated_at = @nowIso WHERE id = @id",
                    new { payoffId = payoffChapterId, nowIso = UtcIso(), id }, tx);
                tx.Commit(); // 状态 + 回收章原子提交（任一失败整体回滚）
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "伏笔回收失败：数据库未修改，请稍后重试。", ex);
            }
        });

        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(id)); // 事务外广播
        await _opLog.LogAsync(OpCategory.Plot, "Foreshadow", id, "Payoff", $"伏笔 #{id} 已回收（章 #{payoffChapterId}）", ct);
        _log.Info("Foreshadow", $"伏笔 #{id} → PaidOff");
    }

    /// <summary>
    /// 废弃：Planted/PendingPayoff→Abandoned；note 必填说明原因（空串拒绝，AD-046 语义），
    /// 原因与时间戳追加写不覆盖。
    /// </summary>
    public async Task MarkDroppedAsync(long id, string note, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "废弃伏笔必须填写原因说明。");
        }

        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 状态 + 审计 note 同事务
            try
            {
                var current = await ReadStatusAsync(conn, id, tx);
                // 单向校验：仅 Planted/PendingPayoff 允许废弃（Modules/07 §5.2 状态表出边）
                if (current is not (ForeshadowStatus.Planted or ForeshadowStatus.PendingPayoff))
                {
                    throw new MojingException(ErrorCode.InvalidArgument,
                        $"伏笔当前为「{ChineseStatus(current)}」，不能废弃（仅已埋设/待回收态可废弃）。");
                }

                // 废弃原因追加写（历史审计行原样保留，Modules/07 §5.1 note 追加写不覆盖）
                var existingNote = await conn.ExecuteScalarAsync<string>(
                    "SELECT note FROM Foreshadow WHERE id = @id", new { id }, tx) ?? string.Empty;
                await conn.ExecuteAsync(
                    "UPDATE Foreshadow SET status = 'Abandoned', note = @note, updated_at = @nowIso WHERE id = @id",
                    new { note = AppendAudit(existingNote, $"废弃：{note.Trim()}"), nowIso = UtcIso(), id }, tx);
                tx.Commit(); // 废弃原子提交
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "伏笔废弃失败：数据库未修改，请稍后重试。", ex);
            }
        });

        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(id)); // 事务外广播
        await _opLog.LogAsync(OpCategory.Plot, "Foreshadow", id, "Drop", $"伏笔 #{id} 已废弃", ct);
    }

    /// <summary>
    /// 未回收伏笔盘点（P-05，被动检查不弹窗）：status=Planted/PendingPayoff 且埋设章之后叙事已推进 ≥ minGapChapters 章
    /// （推进量 = 章序末位 − 埋设章序位；埋设章在回收站/缺位时不计）。阈值默认 10（指令定稿）。
    /// </summary>
    public async Task<IReadOnlyList<ForeshadowDto>> GetUnpaidRemindersAsync(int minGapChapters, CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            // 叙事推进位次：卷序 → 区内章序 → id（与章节树同口径；仅非删除章参与）
            var chapters = (await conn.QueryAsync<long>(
                """
                SELECT c.id
                FROM Chapter c
                LEFT JOIN Volume v ON v.id = c.volume_id
                WHERE c.deleted_at IS NULL
                ORDER BY v.sort_order, c.sort_order, c.id
                """)).ToList();
            var positionOf = new Dictionary<long, int>(chapters.Count);
            for (var i = 0; i < chapters.Count; i++)
            {
                positionOf[chapters[i]] = i + 1; // 1 基序位
            }
            var maxPosition = chapters.Count;

            // 未回收台账 + 埋设章序位（内存折算推进量；章数百级规模无性能压力）
            var rows = (await conn.QueryAsync<(long Id, long? PlantChapterId)>(
                "SELECT id, plant_chapter_id FROM Foreshadow WHERE status IN ('Planted','PendingPayoff') ORDER BY id")).ToList();
            var reminders = new List<long>();
            foreach (var row in rows)
            {
                if (row.PlantChapterId is not null && positionOf.TryGetValue(row.PlantChapterId.Value, out var plantPos))
                {
                    // 推进量 = 末章序位 − 埋设章序位；≥ 阈值才列入盘点
                    if (maxPosition - plantPos >= Math.Max(0, minGapChapters))
                    {
                        reminders.Add(row.Id);
                    }
                }
            }
            if (reminders.Count == 0)
            {
                return new List<ForeshadowDto>(); // 与尾部分支同型（List），保证异步 lambda 返回类型可推断
            }

            // 命中项取完整 DTO（复用联表查询；id 集过滤下推 SQL）
            var full = await conn.QueryAsync<(
                    long Id, string Title, string Description, string Status, long? PlantChapterId, string? PlantTitle,
                    long? PayoffChapterId, string? PayoffTitle, long? ExpectedPayoffChapterId, string Note,
                    string CreatedAt, string UpdatedAt)>(
                """
                SELECT f.id, f.title, f.description, f.status, f.plant_chapter_id, pc.title AS PlantTitle,
                       f.payoff_chapter_id, yc.title AS PayoffTitle, f.expected_payoff_chapter_id, f.note,
                       f.created_at, f.updated_at
                FROM Foreshadow f
                LEFT JOIN Chapter pc ON pc.id = f.plant_chapter_id
                LEFT JOIN Chapter yc ON yc.id = f.payoff_chapter_id
                WHERE f.id IN @ids ORDER BY f.id
                """,
                new { ids = reminders });
            return full.Select(r => new ForeshadowDto(
                r.Id, r.Title, r.Description, ParseEnum<ForeshadowStatus>(r.Status),
                r.PlantChapterId, r.PlantTitle, r.PayoffChapterId, r.PayoffTitle, r.ExpectedPayoffChapterId, r.Note,
                Array.Empty<long>(), ParseUtc(r.CreatedAt), ParseUtc(r.UpdatedAt))).ToList();
        });
    }

    // ==================== 伏笔↔词条关联（AD-061） ====================

    /// <summary>关联词条（ForeshadowEntryLink 唯一键幂等；多为人物/物品词条）。</summary>
    public async Task LinkEntryAsync(long id, long entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureForeshadowExistsAsync(conn, id);
            await EnsureEntryExistsAsync(conn, entryId);
            await conn.ExecuteAsync(
                "INSERT OR IGNORE INTO ForeshadowEntryLink (foreshadow_id, entry_id) VALUES (@id, @entryId)",
                new { id, entryId }); // 重复关联幂等跳过
        });
        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(id)); // 关联变更同样广播
        await _opLog.LogAsync(OpCategory.Plot, "ForeshadowEntryLink", id, "Link", $"伏笔 #{id} 关联词条 #{entryId}", ct);
    }

    /// <summary>解除词条关联（未关联幂等跳过）。</summary>
    public async Task UnlinkEntryAsync(long id, long entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await EnsureForeshadowExistsAsync(conn, id);
            await EnsureEntryExistsAsync(conn, entryId);
            await conn.ExecuteAsync(
                "DELETE FROM ForeshadowEntryLink WHERE foreshadow_id = @id AND entry_id = @entryId",
                new { id, entryId }); // 0 行删除视为幂等成功
        });
        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(id)); // 关联变更同样广播
        await _opLog.LogAsync(OpCategory.Plot, "ForeshadowEntryLink", id, "Unlink", $"伏笔 #{id} 解除词条 #{entryId}", ct);
    }

    // ==================== 私有辅助 ====================

    /// <summary>编辑公共校验：标题必填。</summary>
    private static void ValidateEdit(ForeshadowEditDto edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(edit.Title))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "伏笔名称不能为空。");
        }
    }

    /// <summary>
    /// 通用流转（Planted / PendingPayoff 两入口共用）：按目标态判定合法源态；回退与救回在 note 追加审计行
    /// （时间戳 + 动作 + 说明，追加写不覆盖，Modules/07 §5.2 红线 2）。
    /// </summary>
    private async Task TransitionAsync(long id, ForeshadowStatus target, string? auditNote, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 状态机校验 + 状态/审计同事务（Modules/07 §5.2 红线 4）
            try
            {
                var current = await ReadStatusAsync(conn, id, tx);

                // 出边白名单（Modules/07 §5.2 状态表；未列出的源态一律拒绝）
                var allowed = target switch
                {
                    ForeshadowStatus.Planted => new[]
                        { ForeshadowStatus.Planned, ForeshadowStatus.PendingPayoff, ForeshadowStatus.Abandoned },
                    ForeshadowStatus.PendingPayoff => new[]
                        { ForeshadowStatus.Planted, ForeshadowStatus.PaidOff, ForeshadowStatus.Abandoned },
                    _ => Array.Empty<ForeshadowStatus>(), // PaidOff/Abandoned 走专用入口（MarkPaid/MarkDropped）
                };
                if (!allowed.Contains(current))
                {
                    throw new MojingException(ErrorCode.InvalidArgument,
                        $"伏笔当前为「{ChineseStatus(current)}」，不能变更为「{ChineseStatus(target)}」（{DescribeEdge(current, target)}）。");
                }

                // 回退（PaidOff→PendingPayoff、PendingPayoff→Planted）与救回（Abandoned→*）强制追加审计
                var needAudit = current is ForeshadowStatus.PaidOff or ForeshadowStatus.Abandoned
                                || (current == ForeshadowStatus.PendingPayoff && target == ForeshadowStatus.Planted);
                string newNote;
                if (needAudit)
                {
                    var existing = await conn.ExecuteScalarAsync<string>(
                        "SELECT note FROM Foreshadow WHERE id = @id", new { id }, tx) ?? string.Empty;
                    var detail = string.IsNullOrWhiteSpace(auditNote) ? "（未填写说明）" : auditNote.Trim();
                    newNote = AppendAudit(existing, $"{(current == ForeshadowStatus.PaidOff ? "回退" : "救回")}：由 {ChineseStatus(current)} → {ChineseStatus(target)}，说明：{detail}");
                }
                else
                {
                    newNote = auditNote is null
                        ? (await conn.ExecuteScalarAsync<string>("SELECT note FROM Foreshadow WHERE id = @id", new { id }, tx) ?? string.Empty)
                        : AppendAudit(string.Empty, $"标记：{auditNote.Trim()}"); // 正向流转可选说明，同样追加不覆盖
                }

                // 目标态非 PaidOff 时清空回收章（回退/救回后残留旧值会造成"待回收却带回收章"的伪状态）
                var clearPayoff = target != ForeshadowStatus.PaidOff;
                await conn.ExecuteAsync(
                    "UPDATE Foreshadow SET status = @target, note = @note, " +
                    "payoff_chapter_id = CASE WHEN @clearPayoff THEN NULL ELSE payoff_chapter_id END, " +
                    "updated_at = @nowIso WHERE id = @id",
                    new { target = target.ToString(), note = newNote, clearPayoff, nowIso = UtcIso(), id }, tx);
                tx.Commit(); // 状态流转原子提交
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "伏笔流转失败：数据库未修改，请稍后重试。", ex);
            }
        });

        WeakReferenceMessenger.Default.Send(new ForeshadowChangedMessage(id)); // 事务外广播
        await _opLog.LogAsync(OpCategory.Plot, "Foreshadow", id, "Transition", $"伏笔 #{id} 流转至 {target}", ct);
    }

    /// <summary>读当前状态（不存在抛 InvalidArgument）。</summary>
    private static async Task<ForeshadowStatus> ReadStatusAsync(SqliteConnection conn, long id, SqliteTransaction tx)
    {
        var status = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT status FROM Foreshadow WHERE id = @id", new { id }, tx);
        if (status is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"伏笔 #{id} 不存在，无法操作。");
        }
        return ParseEnum<ForeshadowStatus>(status);
    }

    /// <summary>审计行追加（换行分隔，历史行原样保留）。</summary>
    private static string AppendAudit(string existing, string line)
        => string.IsNullOrEmpty(existing) ? $"[{AuditStamp()}] {line}" : $"{existing}{Environment.NewLine}[{AuditStamp()}] {line}";

    /// <summary>违规话术：按源态给"为什么不能走"的中文说明（跳级/重复/终态）。</summary>
    private static string DescribeEdge(ForeshadowStatus current, ForeshadowStatus target) => current switch
    {
        ForeshadowStatus.Planned => "未埋设的伏笔必须先标记为已埋设，禁止跳级",
        ForeshadowStatus.Planted when target == ForeshadowStatus.Planted => "伏笔已是已埋设态",
        ForeshadowStatus.PendingPayoff when target == ForeshadowStatus.PendingPayoff => "伏笔已是待回收态",
        ForeshadowStatus.PaidOff => "已回收的伏笔只能回退到待回收态",
        ForeshadowStatus.Abandoned => "已废弃的伏笔只能救回到已埋设或待回收态",
        _ => "当前状态不允许该流转",
    };

    /// <summary>五态中文名（Modules/07 §5.2，话术用）。</summary>
    private static string ChineseStatus(ForeshadowStatus status) => status switch
    {
        ForeshadowStatus.Planned => "未埋设",
        ForeshadowStatus.Planted => "已埋设",
        ForeshadowStatus.PendingPayoff => "待回收",
        ForeshadowStatus.PaidOff => "已回收",
        ForeshadowStatus.Abandoned => "已废弃",
        _ => status.ToString(),
    };

    /// <summary>读取单条伏笔（流转后回读用；不存在返回 null）。</summary>
    private async Task<ForeshadowDto?> GetSingleAsync(long id, CancellationToken ct)
    {
        var list = await GetListAsync(null, ct); // 台账量级小（百级），复用列表查询足够
        return list.FirstOrDefault(f => f.Id == id);
    }

    /// <summary>校验伏笔存在。</summary>
    private static async Task EnsureForeshadowExistsAsync(SqliteConnection conn, long id)
    {
        var exists = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Foreshadow WHERE id = @id", new { id });
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"伏笔 #{id} 不存在。");
        }
    }

    /// <summary>校验章节存在（回收站章行仍存在，允许引用——埋设章删除受 RESTRICT 保护）。</summary>
    private static async Task EnsureChapterExistsAsync(SqliteConnection conn, long chapterId, SqliteTransaction tx)
    {
        var exists = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Chapter WHERE id = @chapterId", new { chapterId }, tx);
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在，无法完成操作。");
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

    /// <summary>枚举文本容错解析（非法值回退默认成员；status 由 DB CHECK 锁定，容错仅为防御）。</summary>
    private static T ParseEnum<T>(string value) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : default;

    /// <summary>库内 UTC 文本 → DateTime（与既有服务同口径；解析失败回退 Unix 纪元）。</summary>
    private static DateTime ParseUtc(string iso)
        => DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var value) ? value : DateTime.UnixEpoch;
}
