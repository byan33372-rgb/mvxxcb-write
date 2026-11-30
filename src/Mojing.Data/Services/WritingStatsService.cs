using Dapper;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 写作统计服务（IWritingStatsService 实现）：写作目标单行 upsert、每日统计、章节统计、目标进度聚合。
/// 主要职责：WritingGoal 恒一行（id=1，缺失时惰性初始化）；GetDaily 按 AD-041 三分口径读 DailyWritingStat
/// + AD-062 连续写作天数（chapters_touched&gt;0 即写作日）；GetChapterStats 各章/卷字数与四态分布；
/// GetProgress 净口径进度与计划完成日期倒推每日应写目标。
/// 所属 Mojing.Data；DailyWritingStat 行由编辑器保存事务原子写入（A04 承载），本服务只读该表不写。
/// </summary>
public sealed class WritingStatsService : IWritingStatsService
{
    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时抛 InvalidArgument）
    private readonly ILogWriter _log;              // 应用日志

    /// <summary>目标字段上限（Modules/08 §3：全书目标 &lt;10^9 防误输入；每日目标同限）。</summary>
    private const long TargetWordsCeiling = 1_000_000_000L;

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="log">应用日志器。</param>
    public WritingStatsService(IProjectDbProvider provider, ILogWriter log)
    {
        _provider = provider;
        _log = log;
    }

    /// <summary>未打开项目时的统一前置校验。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    // ==================== 写作目标 ====================

    /// <summary>读取项目写作目标（WritingGoal 恒一行 id=1；行缺失时惰性初始化默认行——Modules/08 §9 惰性初始化口径）。</summary>
    public async Task<WritingGoalDto> GetGoalAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        var row = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<(
            long TotalTargetWords, long DailyTargetWords, string? PlanDueDate, string UpdatedAt)>(
            "SELECT total_target_words, daily_target_words, plan_due_date, updated_at FROM WritingGoal WHERE id = 1"));
        if (row != default)
        {
            return MapGoal(row.TotalTargetWords, row.DailyTargetWords, row.PlanDueDate, row.UpdatedAt);
        }

        // 种子行缺失（异常库）时惰性补建默认行（0=未设置目标）
        var nowIso = UtcIso();
        await db.WriteAsync(conn => conn.ExecuteAsync(
            "INSERT INTO WritingGoal (id, total_target_words, daily_target_words, plan_due_date, created_at, updated_at) " +
            "VALUES (1, 0, 0, NULL, @nowIso, @nowIso) ON CONFLICT(id) DO NOTHING", new { nowIso }));
        _log.Info("WritingStats", "WritingGoal 种子行缺失，已惰性初始化默认行");
        return new WritingGoalDto(0, 0, null, ParseUtc(nowIso));
    }

    /// <summary>
    /// 保存写作目标（单行 upsert）：三字段非负、目标 &lt;10^9 防误输入；同事务刷新 updated_at；
    /// 目标变更不回算历史统计（历史恒为当时真实记录，Modules/08 §3）。
    /// </summary>
    public async Task<WritingGoalDto> SaveGoalAsync(WritingGoalDto goal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(goal);
        if (goal.TotalTargetWords < 0 || goal.DailyTargetWords < 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "写作目标字数不能为负数。");
        }
        if (goal.TotalTargetWords >= TargetWordsCeiling || goal.DailyTargetWords >= TargetWordsCeiling)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "目标字数超出上限（10 亿），请检查是否误输入。");
        }

        var db = RequireOpenProject();
        var dueIso = goal.PlanDueDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); // 计划日期文本化
        var nowIso = UtcIso();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 单行 upsert 事务（恒一行约束由 CHECK(id=1) 兜底）
            try
            {
                // upsert：项目创建已写种子行，常规路径走 UPDATE；异常缺失库走 INSERT
                var updated = await conn.ExecuteAsync(
                    "UPDATE WritingGoal SET total_target_words = @total, daily_target_words = @daily, " +
                    "plan_due_date = @due, updated_at = @nowIso WHERE id = 1",
                    new { total = goal.TotalTargetWords, daily = goal.DailyTargetWords, due = dueIso, nowIso }, tx);
                if (updated == 0)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO WritingGoal (id, total_target_words, daily_target_words, plan_due_date, created_at, updated_at) " +
                        "VALUES (1, @total, @daily, @due, @nowIso, @nowIso)",
                        new { total = goal.TotalTargetWords, daily = goal.DailyTargetWords, due = dueIso, nowIso }, tx);
                }
                tx.Commit(); // 目标保存原子提交
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "写作目标保存失败：数据库未修改，请稍后重试。", ex);
            }
        });

        _log.Info("WritingStats", $"写作目标已保存：全书 {goal.TotalTargetWords} / 每日 {goal.DailyTargetWords} / 计划 {dueIso ?? "未设置"}");
        return new WritingGoalDto(goal.TotalTargetWords, goal.DailyTargetWords, goal.PlanDueDate, ParseUtc(nowIso));
    }

    // ==================== 每日统计 ====================

    /// <summary>
    /// 每日统计（S-02/S-04）：区间行集（升序、不补零行）+ 连续写作天数
    /// （chapters_touched&gt;0 即写作日，AD-062；截至今天、今天未写作则截至昨天，中断归零重计）。
    /// </summary>
    public async Task<DailyStatsDto> GetDailyAsync(DateRange range, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (range.From > range.To)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "统计日期范围非法：起始日期晚于结束日期。");
        }

        var db = RequireOpenProject();
        var fromIso = range.From.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var toIso = range.To.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var days = await db.ReadAsync(conn => conn.QueryAsync<(
                string StatDate, long Added, long Deleted, long Net, long Touched)>(
            "SELECT stat_date, words_added, words_deleted, words_net, chapters_touched FROM DailyWritingStat " +
            "WHERE stat_date >= @fromIso AND stat_date <= @toIso ORDER BY stat_date",
            new { fromIso, toIso }));

        var stats = days.Select(r => new DailyStatDto(
            ParseDate(r.StatDate), r.Added, r.Deleted, r.Net, (int)r.Touched)).ToList();

        // 连续写作天数按全表口径计算（不受查询区间截断，M8 §5"截至今天"语义）
        var writingDates = (await db.ReadAsync(conn => conn.QueryAsync<string>(
                "SELECT stat_date FROM DailyWritingStat WHERE chapters_touched > 0")))
            .Select(ParseDate).ToHashSet();

        return new DailyStatsDto(stats, ComputeStreak(writingDates, DateOnly.FromDateTime(DateTime.Now)));
    }

    /// <summary>
    /// 连续写作天数：从今天起倒推（今天未写作则从昨天起），连续命中写作日集合，首次断档归零（AD-062）。
    /// </summary>
    /// <param name="writingDates">全部写作日集合（chapters_touched&gt;0 的统计日）。</param>
    /// <param name="today">本地今天。</param>
    private static int ComputeStreak(HashSet<DateOnly> writingDates, DateOnly today)
    {
        var cursor = writingDates.Contains(today) ? today : today.AddDays(-1); // 今天未写作不立即归零，从昨天续算
        var streak = 0;
        while (writingDates.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1); // 逐日回溯，断档即止
        }
        return streak;
    }

    // ==================== 章节统计 ====================

    /// <summary>
    /// 章节统计（S-03）：各章/各卷字数、平均章长（分母=非空章节 word_count&gt;0）、已完成章平均、
    /// 四态完成分布；章节行默认按 updated_at 倒序（M8 §6）；全部排除回收站章。
    /// </summary>
    public async Task<ChapterStatsDto> GetChapterStatsAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            // 章节行（联卷名；一次性取数，其他模块复用同一接口禁止自算，M8 §6）
            var chapters = (await conn.QueryAsync<(
                    long Id, long? VolumeId, string? VolumeTitle, string Title, int WordCount, string Status, string UpdatedAt)>(
                """
                SELECT c.id, c.volume_id, v.title AS VolumeTitle, c.title, c.word_count, c.status, c.updated_at
                FROM Chapter c
                LEFT JOIN Volume v ON v.id = c.volume_id
                WHERE c.deleted_at IS NULL
                ORDER BY c.updated_at DESC, c.id DESC
                """)).ToList();
            var chapterDtos = chapters.Select(r => new ChapterStatDto(
                r.Id, r.VolumeId, r.VolumeTitle, r.Title, r.WordCount, ParseEnum<ChapterStatus>(r.Status),
                ParseUtc(r.UpdatedAt))).ToList();

            // 各卷汇总（LEFT JOIN 保空卷；"未分卷"章独立成组）
            var volumeRows = await conn.QueryAsync<(long? VolumeId, string Title, long Words, long Chapters)>(
                """
                SELECT v.id, v.title, COALESCE(SUM(c.word_count), 0), COUNT(c.id)
                FROM Volume v
                LEFT JOIN Chapter c ON c.volume_id = v.id AND c.deleted_at IS NULL
                GROUP BY v.id, v.title ORDER BY v.sort_order, v.id
                """);
            var unassigned = await conn.QuerySingleAsync<(long Words, long Chapters)>(
                "SELECT COALESCE(SUM(word_count), 0), COUNT(*) FROM Chapter WHERE volume_id IS NULL AND deleted_at IS NULL");
            var volumes = volumeRows.Select(r => new VolumeStatDto(r.VolumeId, r.Title, r.Words, (int)r.Chapters)).ToList();
            if (unassigned.Chapters > 0)
            {
                volumes.Add(new VolumeStatDto(null, "未分卷", unassigned.Words, (int)unassigned.Chapters));
            }

            // 聚合指标：总字数 / 平均章长（分母=非空章节）/ 已完成章平均 / 四态分布
            var totalWords = chapterDtos.Sum(c => (long)c.WordCount);
            var nonEmpty = chapterDtos.Where(c => c.WordCount > 0).ToList();
            var completed = chapterDtos.Where(c => c.Status == ChapterStatus.Completed).ToList();
            var completedNonEmpty = completed.Where(c => c.WordCount > 0).ToList();
            var statusCounts = Enum.GetValues<ChapterStatus>()
                .Select(s => new StatusCountDto(s, chapterDtos.Count(c => c.Status == s)))
                .ToList();

            return new ChapterStatsDto(
                chapterDtos, volumes, totalWords,
                nonEmpty.Count > 0 ? (double)totalWords / nonEmpty.Count : 0, // 平均章长（M8 §6 口径）
                completedNonEmpty.Count > 0 ? (double)completedNonEmpty.Sum(c => (long)c.WordCount) / completedNonEmpty.Count : 0,
                statusCounts);
        });
    }

    // ==================== 目标进度 ====================

    /// <summary>
    /// 目标进度（S-01）：目标/当前（Σ word_count 非删除章）/剩余/进度百分比（净口径，Product §4 注 4）/
    /// 计划完成日期倒推每日应写目标（ceil(剩余 ÷ 剩余天数)；逾期不倒推）/ 今日每日目标达成
    /// （当日 words_net ≥ daily_target_words）。
    /// </summary>
    public async Task<WritingProgressDto> GetProgressAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            var goal = await conn.QuerySingleOrDefaultAsync<(long Total, long Daily, string? Due)>(
                "SELECT total_target_words, daily_target_words, plan_due_date FROM WritingGoal WHERE id = 1");
            var current = await conn.QuerySingleAsync<long>(
                "SELECT COALESCE(SUM(word_count), 0) FROM Chapter WHERE deleted_at IS NULL"); // 字数口径 AD-007 直读缓存

            // 当日净变化（今日达成判定用；无当日行视为 0）
            var todayIso = DateOnly.FromDateTime(DateTime.Now)
                .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var todayNet = await conn.ExecuteScalarAsync<long?>(
                "SELECT words_net FROM DailyWritingStat WHERE stat_date = @todayIso", new { todayIso }) ?? 0;

            var remaining = Math.Max(0, goal.Total - current);                                  // 剩余字数下限 0（M8 §3）
            var percent = goal.Total > 0 ? Math.Min(100.0, current * 100.0 / goal.Total) : 0;   // 进度条按净口径累计
            // 计划日：v0.6.2 修正——此前 out var due 为 DateOnly（解析失败落 0001-01-01），
            // 隐式转 DateOnly? 后永远非 null，前端会把「未设置」显示成公元 1 年。
            DateOnly? planDue = DateOnly.TryParseExact(goal.Due, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsedDue)
                ? parsedDue
                : null; // 计划日未设置 → null
            int? daysRemaining = planDue is DateOnly due
                ? due.DayNumber - DateOnly.FromDateTime(DateTime.Now).DayNumber
                : null; // 计划日未设置 → null；已设置 → 剩余天数（逾期为负）

            // 倒推每日目标：剩余天数 >0 按 ceil 均摊；恰逢到期日按剩余额一次性；逾期不倒推（UI 提醒色呈现）
            long? suggested = daysRemaining switch
            {
                null => null,
                > 0 => (long)Math.Ceiling((double)remaining / daysRemaining.Value),
                0 => remaining,
                _ => null,
            };

            return new WritingProgressDto(
                goal.Total, current, remaining, percent, planDue,
                daysRemaining, suggested,
                goal.Daily > 0 && todayNet >= goal.Daily); // 今日达成=净口径 ≥ 每日目标（M8 §5）
        });
    }

    // ==================== 私有辅助 ====================

    /// <summary>目标行 → DTO（计划日期文本解析失败容错为 null）。</summary>
    private static WritingGoalDto MapGoal(long total, long daily, string? due, string updatedAt)
    {
        DateOnly.TryParseExact(due, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var parsedDue);
        return new WritingGoalDto(total, daily, parsedDue, ParseUtc(updatedAt));
    }

    /// <summary>库内日期文本 → DateOnly（解析失败回退 Unix 纪元日，防御脏数据不抛异常）。</summary>
    private static DateOnly ParseDate(string iso)
        => DateOnly.TryParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var value) ? value : DateOnly.MinValue;

    /// <summary>UTC 时间戳的库内文本格式（与既有服务同口径）。</summary>
    private static string UtcIso() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>库内 UTC 文本 → DateTime（与既有服务同口径；解析失败回退 Unix 纪元）。</summary>
    private static DateTime ParseUtc(string iso)
        => DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var value) ? value : DateTime.UnixEpoch;

    /// <summary>枚举文本容错解析（非法值回退默认成员；status 由 DB CHECK 锁定，容错仅为防御）。</summary>
    private static T ParseEnum<T>(string value) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : default;
}
