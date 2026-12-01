using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Services;
using Mojing.Tests.Data;
using Xunit;

namespace Mojing.Tests.Story;

/// <summary>
/// 时间线/剧情/伏笔/统计服务层用例（Quality 计划 TC-T02/P01/F01/S02）。
/// 复用 DataLayerTests 的 DataTestHost 临时库基建（每用例独立数据根，互不串扰）；
/// 全部走真实数据库（真实落库禁止内存假状态），不预置内存态。
/// </summary>
public sealed class StoryServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>构造被测服务组（共享 DataTestHost 的项目库会话）。</summary>
    private static (TimelineService Timeline, PlotBoardService Plot, ForeshadowService Foreshadow,
        WritingStatsService Stats, ChapterTreeService Tree, ChapterDocumentService Docs) BuildServices(DataTestHost host)
    {
        var provider = (IProjectDbProvider)host.Projects; // ProjectService 自身即当前库提供方（内部装配契约）
        var log = new FileLogWriter(host.Paths.LogsRoot);
        return (new TimelineService(provider, host.Projects.OpLog, log),
                new PlotBoardService(provider, host.Projects.OpLog, log),
                new ForeshadowService(provider, host.Projects.OpLog, log),
                new WritingStatsService(provider, log),
                new ChapterTreeService(provider, host.Projects.OpLog, log),
                new ChapterDocumentService(provider, host.Projects.OpLog, log));
    }

    /// <summary>打开测试项目并返回库路径（用例公共前置）。</summary>
    private static async Task<string> OpenProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync($"剧情测试{Guid.NewGuid():N}", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后各服务才有当前库
        return info.DbPath;
    }

    /// <summary>直连库执行一条写 SQL（测试辅助：回填章节状态等场景）。</summary>
    private static async Task<int> ExecAsync(string dbPath, string sql, object param)
    {
        await using var db = new ProjectDatabase(dbPath);
        return await db.WriteAsync(conn => conn.ExecuteAsync(sql, param));
    }

    /// <summary>直连库插入测试词条并回读主键（Entry 为设定库权威表，测试只造最小行）。</summary>
    private static async Task<long> InsertEntryAsync(string dbPath, string type, string name)
    {
        await using var db = new ProjectDatabase(dbPath);
        return await db.WriteAsync(async conn =>
        {
            // 最小词条行：type/name/created_at/updated_at 四列必填，其余走默认值
            await conn.ExecuteAsync(
                "INSERT INTO Entry (type, name, summary, created_at, updated_at) VALUES (@type, @name, '', @now, @now)",
                new { type, name, now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") });
            return await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 主键回读（同连接内）
        });
    }

    // ==================== TC-T02 纪元重排与事件落库 ====================

    /// <summary>
    /// TC-T02：建两纪元各落事件后重排（永昌/玄历互换）——纪元段随新序重算、年内语义段原样保留、
    /// 待定区哨兵 0 事件不动；相对时间按锚点键偏移落库且精度继承锚点；词条关联/过滤下推可用。
    /// </summary>
    [Fact]
    public async Task EraReorder_RecomputesEventKeys_PreservingInEraSegments()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (timeline, plot, foreshadow, stats, tree, docs) = BuildServices(host);

        // 两个纪元（sortOrder 0=自动追加：永昌→1、玄历→2）
        var eraYc = await timeline.CreateEraAsync("永昌", 0, Ct);
        var eraXl = await timeline.CreateEraAsync("玄历", 0, Ct);
        Assert.Equal(1, eraYc.SortOrder);
        Assert.Equal(2, eraXl.SortOrder);

        // 永昌纪元事件：仅年「三年」→ key = 1×10^12 + 500003×10^6 + 6×10^4 + 15×10^2
        var evYc = await timeline.CreateEventAsync(new TimelineEventEditDto(
            eraYc.Id, "夜渡议事", "永昌三年冬夜", "三年", null, null, null), Ct);
        Assert.Equal(1_000_000_000_000L + 500_003_061_500L, evYc.StorySortKey);
        Assert.Equal(TimePrecision.Fuzzy, evYc.TimePrecision); // 仅年 → 年中档（模糊）

        // 玄历纪元事件：公历精确日 → key = 2×10^12 + 502026030800
        var evXl = await timeline.CreateEventAsync(new TimelineEventEditDto(
            eraXl.Id, "夺印", "", "2026年3月8日", null, null, null), Ct);
        Assert.Equal(2_000_000_000_000L + 502_026_030_800L, evXl.StorySortKey);
        Assert.Equal(TimePrecision.Exact, evXl.TimePrecision);

        // 解析失败事件 → 哨兵 0 待定区（AD-026）
        var evUnanchored = await timeline.CreateEventAsync(new TimelineEventEditDto(
            eraXl.Id, "待补时间", "", "完全无法解析的闲话", null, null, null), Ct);
        Assert.Equal(0L, evUnanchored.StorySortKey);

        // 相对时间：锚定玄历精确事件「三年后」→ key = 锚点 + 3×10^6，精度继承锚点（Exact）
        var evRelative = await timeline.CreateEventAsync(new TimelineEventEditDto(
            eraXl.Id, "印归旧主", "", "三年后", evXl.Id, null, null), Ct);
        Assert.Equal(evXl.StorySortKey + 3_000_000L, evRelative.StorySortKey);
        Assert.Equal(TimePrecision.Exact, evRelative.TimePrecision);
        Assert.Equal("三年后", evRelative.StoryTimeRaw); // raw 原样保留永不改写（AD-013）

        // 相对时间缺锚点 → 待定区（强制锚点 AD-026）
        var evNoAnchor = await timeline.CreateEventAsync(new TimelineEventEditDto(
            eraXl.Id, "无锚相对", "", "三天后", null, null, null), Ct);
        Assert.Equal(0L, evNoAnchor.StorySortKey);

        // ---- 重排：玄历在前、永昌在后（单事务批量重算） ----
        await timeline.ReorderErasAsync(new[] { eraXl.Id, eraYc.Id }, Ct);

        var eras = await timeline.GetErasAsync(Ct);
        Assert.Equal(1, eras.First(e => e.Id == eraXl.Id).SortOrder);
        Assert.Equal(2, eras.First(e => e.Id == eraYc.Id).SortOrder);

        var events = await timeline.GetEventsAsync(new TimelineFilter(), Ct); // F-5 修复：空过滤用空记录而非 null（CS8625）
        // 永昌事件纪元段 1→2：年内语义段（500003061500）原样保留
        Assert.Equal(2_000_000_000_000L + 500_003_061_500L, events.Single(e => e.Id == evYc.Id).StorySortKey);
        // 玄历事件纪元段 2→1：年内语义段（502026030800）原样保留
        Assert.Equal(1_000_000_000_000L + 502_026_030_800L, events.Single(e => e.Id == evXl.Id).StorySortKey);
        // 相对事件随锚点换算（锚点换段后偏移结果同步换段）
        Assert.Equal(events.Single(e => e.Id == evXl.Id).StorySortKey + 3_000_000L,
            events.Single(e => e.Id == evRelative.Id).StorySortKey);
        // 待定区哨兵保持 0（重排不动未锚定事件，AD-026）
        Assert.Equal(0L, events.Single(e => e.Id == evUnanchored.Id).StorySortKey);

        // ---- 解析预览（不落库）：带锚点继承锚点键（重排后的现值） ----
        Assert.Equal(502_026_030_800L, await timeline.ResolveSortKeyAsync("2026年3月8日", null, Ct)); // 无纪元上下文按 era_seq=0 预览
        Assert.Equal(events.Single(e => e.Id == evXl.Id).StorySortKey + 3_000_000L,
            await timeline.ResolveSortKeyAsync("三年后", evXl.Id, Ct)); // 锚点键由服务查库传入

        // ---- 事件↔词条联动（AD-012） ----
        var entryId = await InsertEntryAsync(dbPath, "Character", "云渡舟");
        await timeline.LinkEntryAsync(evYc.Id, entryId, TimelineRole.Participant, Ct);
        await timeline.LinkEntryAsync(evYc.Id, entryId, TimelineRole.Participant, Ct); // 重复关联幂等
        var links = await timeline.GetLinkedEntriesAsync(evYc.Id, Ct);
        Assert.Single(links); // 唯一键幂等：仍只有一条
        Assert.Equal("云渡舟", links[0].Name);

        // 词条过滤下推（GetEvents entryIds 命中）
        var byEntry = await timeline.GetEventsAsync(new TimelineFilter(EntryIds: new[] { entryId }), Ct);
        Assert.Contains(byEntry, e => e.Id == evYc.Id);

        await timeline.UnlinkEntryAsync(evYc.Id, entryId, TimelineRole.Participant, Ct);
        Assert.Empty(await timeline.GetLinkedEntriesAsync(evYc.Id, Ct));

        // 过滤器其余维度：纪元过滤 + 排序键区间（Min=Max=0 即待定区）
        var eraFilter = await timeline.GetEventsAsync(new TimelineFilter(EraIds: new[] { eraYc.Id }), Ct);
        Assert.Single(eraFilter);
        var pending = await timeline.GetEventsAsync(new TimelineFilter(MinSortKey: 0, MaxSortKey: 0), Ct);
        Assert.Contains(pending, e => e.Id == evUnanchored.Id);
        Assert.DoesNotContain(pending, e => e.Id == evXl.Id);
    }

    // ==================== TC-P01 看板流转（P-03 落库红线） ====================

    /// <summary>
    /// TC-P01：MoveCard 无 CardLink 拒绝入已定稿（InvalidArgument 中文话术）；挂章后成功流转
    /// Idea→Drafted→Final；广播 CardStatusChangedMessage；GetProgress 故事线字数经 CardLink 折算去重。
    /// </summary>
    [Fact]
    public async Task MoveCard_FinalRequiresCardLink_AndProgressDedupsByChapter()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (timeline, plot, foreshadow, stats, tree, docs) = BuildServices(host);

        // 两章：第一章写正文（word_count=字数），第二章空文
        var chapter1 = await tree.CreateChapterAsync(null, "渡口夜话", Ct);
        const string body1 = "夜渡的正文第一稿，渡口灯影摇曳映照两岸人声鼎沸；后续情节尚未落笔。";
        await docs.SaveBodyAsync(chapter1, body1, TextDiff.CountNonWhitespace(body1), Ct);
        var chapter2 = await tree.CreateChapterAsync(null, "夺印", Ct);
        var word1 = (long)TextDiff.CountNonWhitespace(body1);

        // 故事线（kind 预设：主线推荐色 #718477；kind 本身不落库，AD-035）
        var arc = await plot.CreateArcAsync("主线", null, StoryArcKind.Main, Ct);
        Assert.Equal("#718477", arc.Color);
        var card = await plot.CreateCardAsync(new PlotCardEditDto(arc.Id, "夜渡", "一段夜航的波折"), Ct);
        Assert.Equal(PlotCardStatus.Idea, card.Status);

        // ---- P-03：未挂章节拖入已定稿被拒 ----
        var blocked = await Assert.ThrowsAsync<MojingException>(
            () => plot.MoveCardAsync(card.Id, PlotCardStatus.Final, 1, Ct));
        Assert.Equal(ErrorCode.InvalidArgument, blocked.Code);
        Assert.Contains("已定稿", blocked.UserMessage);
        // 拒绝后状态仍是 Idea（未落库半成品，真实落库红线）
        var afterBlock = (await plot.GetCardsAsync(arc.Id, Ct)).Single(c => c.Id == card.Id);
        Assert.Equal(PlotCardStatus.Idea, afterBlock.Status);

        // ---- 成功流转 Idea → Drafted →（挂章）→ Final，广播状态变化 ----
        CardStatusChangedMessage? broadcast = null;
        WeakReferenceMessengerReset.Register(m => broadcast = m);
        try
        {
            await plot.MoveCardAsync(card.Id, PlotCardStatus.Drafted, 1, Ct);
            Assert.Equal(PlotCardStatus.Drafted, broadcast!.NewStatus);
            Assert.Equal(PlotCardStatus.Idea, broadcast!.OldStatus);

            await plot.LinkChapterAsync(card.Id, chapter1, Ct);
            await plot.MoveCardAsync(card.Id, PlotCardStatus.Final, 2, Ct);
            Assert.Equal(PlotCardStatus.Final, broadcast!.NewStatus);
        }
        finally
        {
            WeakReferenceMessengerReset.Unregister(); // 防用例间消息串扰
        }

        var afterMove = (await plot.GetCardsAsync(arc.Id, Ct)).Single(c => c.Id == card.Id);
        Assert.Equal(PlotCardStatus.Final, afterMove.Status);
        Assert.Equal(new[] { (long)chapter1 }, afterMove.ChapterIds);

        // ---- GetProgress 三级聚合：故事线字数经 CardLink 折算去重 ----
        // 第二张卡同线再挂同一章（一章多卡）→ 该线折算字数仍只计一次 word1
        var card2 = await plot.CreateCardAsync(new PlotCardEditDto(arc.Id, "旧账", ""), Ct);
        await plot.LinkChapterAsync(card2.Id, chapter1, Ct);
        await plot.UpdateCardAsync(card2.Id, new PlotCardEditDto(arc.Id, "旧账（改名）", "补充梗概"), Ct);

        // 第二章状态置已完成（直连回填，Completed 计数口径）
        await ExecAsync(dbPath, "UPDATE Chapter SET status = 'Completed' WHERE id = @id", new { id = chapter2 });

        var progress = await plot.GetProgressAsync(Ct);
        Assert.Equal(word1, progress.TotalWords);                    // 全书字数 = 两章 word_count 合计（第二章 0 字）
        Assert.Equal(2, progress.TotalChapters);
        Assert.Equal(1, progress.CompletedChapters);                 // status=Completed 仅第二章
        var arcProgress = progress.Arcs.Single(a => a.ArcId == arc.Id);
        Assert.Equal(2, arcProgress.CardCount);
        Assert.Equal(1, arcProgress.FinalCardCount);                 // card 已 Final
        Assert.Equal(word1, arcProgress.Words);                      // 两卡同挂一章 → 去重后仍只计一次
        Assert.Equal(word1, progress.Volumes.Single(v => v.VolumeId == null).Words); // 未分卷组
    }

    // ==================== TC-F01 伏笔五态流转与违规拒绝 ====================

    /// <summary>
    /// TC-F01：Create（必填埋设章）起步 Planned；Planned→Planted→PendingPayoff→PaidOff 正向全链；
    /// 跳级（Planned→PaidOff/PendingPayoff）、Paid 无回收章、废弃空说明一律拒绝；PaidOff 回退留审计于 note；
    /// 废弃→救回；未回收盘点按推进章数阈值命中。
    /// </summary>
    [Fact]
    public async Task Foreshadow_FiveStateTransitions_EnforcedWithAudit()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (timeline, plot, foreshadow, stats, tree, docs) = BuildServices(host);

        // 建 11 章（叙事位次 1..11）：伏笔 A 埋在第 1 章（推进 10 章命中默认阈值），伏笔 B 埋在末章（推进 0 不命中）
        var chapters = new List<int>();
        for (var i = 1; i <= 11; i++)
        {
            chapters.Add(await tree.CreateChapterAsync(null, $"第{i}章", Ct));
        }

        // Create 必填埋设章（指令红线）
        var missingPlant = await Assert.ThrowsAsync<MojingException>(
            () => foreshadow.CreateAsync(new ForeshadowEditDto("无名伏笔", null, null, null, null), Ct));
        Assert.Equal(ErrorCode.InvalidArgument, missingPlant.Code);

        var foreshadowA = await foreshadow.CreateAsync(new ForeshadowEditDto(
            "铜镜异象", "镜面映出未发生的火光", chapters[0], chapters[9], null), Ct);
        Assert.Equal(ForeshadowStatus.Planned, foreshadowA.Status); // 起步 Planned（契约定稿）

        // ---- 违规拒绝：跳级 / 空说明 ----
        await Assert.ThrowsAsync<MojingException>(() =>
            foreshadow.MarkPaidAsync(foreshadowA.Id, chapters[10], Ct));            // Planned→PaidOff 跳级
        await Assert.ThrowsAsync<MojingException>(() =>
            foreshadow.MarkPendingPayoffAsync(foreshadowA.Id, null, Ct));           // Planned→PendingPayoff 跳级
        await Assert.ThrowsAsync<MojingException>(() =>
            foreshadow.MarkDroppedAsync(foreshadowA.Id, "   ", Ct));                // 废弃必须说明原因

        // ---- 正向全链 Planned → Planted → PendingPayoff → PaidOff ----
        await foreshadow.MarkPlantedAsync(foreshadowA.Id, null, Ct);
        var planted = (await foreshadow.GetListAsync(ForeshadowStatus.Planted, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Equal(ForeshadowStatus.Planted, planted.Status);
        Assert.Equal((long?)chapters[0], planted.PlantChapterId);

        await foreshadow.MarkPendingPayoffAsync(foreshadowA.Id, null, Ct);
        var pending = (await foreshadow.GetListAsync(ForeshadowStatus.PendingPayoff, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Equal(ForeshadowStatus.PendingPayoff, pending.Status);
        Assert.Null(pending.PayoffChapterId); // 未回收章必须为空（CHECK 耦合）

        await foreshadow.MarkPaidAsync(foreshadowA.Id, chapters[10], Ct);
        var paid = (await foreshadow.GetListAsync(null, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Equal(ForeshadowStatus.PaidOff, paid.Status);
        Assert.Equal((long?)chapters[10], paid.PayoffChapterId); // PaidOff 必须 payoff_chapter_id

        // PaidOff 上再收一次 / 直接废弃 → 拒绝
        await Assert.ThrowsAsync<MojingException>(() => foreshadow.MarkPaidAsync(foreshadowA.Id, chapters[10], Ct));
        await Assert.ThrowsAsync<MojingException>(() => foreshadow.MarkDroppedAsync(foreshadowA.Id, "重复废弃", Ct));

        // ---- 回退：PaidOff → PendingPayoff，note 强制留审计 ----
        await foreshadow.MarkPendingPayoffAsync(foreshadowA.Id, "回收章剧情重排", Ct);
        var rolledBack = (await foreshadow.GetListAsync(ForeshadowStatus.PendingPayoff, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Null(rolledBack.PayoffChapterId); // 回退后回收章清空（不残留已回收耦合值）
        Assert.Contains("回退", rolledBack.Note);
        Assert.Contains("回收章剧情重排", rolledBack.Note); // 说明并入审计行

        // ---- 废弃 → 救回（Abandoned → Planted，审计追加不覆盖） ----
        await foreshadow.MarkDroppedAsync(foreshadowA.Id, "作者决定放弃此线", Ct);
        var dropped = (await foreshadow.GetListAsync(ForeshadowStatus.Abandoned, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Equal(ForeshadowStatus.Abandoned, dropped.Status);
        Assert.Contains("作者决定放弃此线", dropped.Note);
        Assert.Contains("回退", dropped.Note); // 历史"回退"审计行仍在（追加写不覆盖）

        await foreshadow.MarkPlantedAsync(foreshadowA.Id, "剧情线恢复", Ct);
        var rescued = (await foreshadow.GetListAsync(ForeshadowStatus.Planted, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Contains("救回", rescued.Note);
        Assert.Contains("剧情线恢复", rescued.Note);

        // ---- 未回收盘点（P-05）：推进 ≥10 章命中；末章埋设不命中 ----
        var reminders = await foreshadow.GetUnpaidRemindersAsync(10, Ct);
        Assert.Contains(reminders, f => f.Id == foreshadowA.Id); // 埋设章序位 1，推进 10 章命中

        var foreshadowB = await foreshadow.CreateAsync(new ForeshadowEditDto(
            "暗线信物", "包袱底的半块玉佩", chapters[10], null, null), Ct);
        await foreshadow.MarkPlantedAsync(foreshadowB.Id, null, Ct);
        var reminders2 = await foreshadow.GetUnpaidRemindersAsync(10, Ct);
        Assert.DoesNotContain(reminders2, f => f.Id == foreshadowB.Id); // 末章埋设推进 0 章
        Assert.Contains(reminders2, f => f.Id == foreshadowA.Id);

        // ---- 伏笔↔词条关联（AD-061） ----
        var entryId = await InsertEntryAsync(dbPath, "Item", "铜镜");
        await foreshadow.LinkEntryAsync(foreshadowA.Id, entryId, Ct);
        var withEntry = (await foreshadow.GetListAsync(null, Ct)).Single(f => f.Id == foreshadowA.Id);
        Assert.Equal(new[] { entryId }, withEntry.EntryIds);
        await foreshadow.UnlinkEntryAsync(foreshadowA.Id, entryId, Ct);
        Assert.Empty((await foreshadow.GetListAsync(null, Ct)).Single(f => f.Id == foreshadowA.Id).EntryIds);
    }

    /// <summary>
    /// UpdateAsync 契约（本轮 Core 新增接口）：Planned/Planted/PendingPayoff 三态允许改写标题/描述/预计回收章
    /// （回读生效、note 历史不被覆盖、传 null 清除预计回收章）；PaidOff/Abandoned 终态拒绝改写抛 InvalidArgument
    /// 且字段不被触碰；空标题/不存在的预计回收章/不存在的伏笔一并拒绝；编辑动作写 OperationLog（action=Update）。
    /// </summary>
    [Fact]
    public async Task ForeshadowUpdateAsync_AllowsActiveStates_RejectsTerminalStates()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (_, _, foreshadow, _, tree, _) = BuildServices(host);

        var chapterId = await tree.CreateChapterAsync(null, "第一章", Ct);
        var f = await foreshadow.CreateAsync(new ForeshadowEditDto("旧标题", "旧描述", chapterId, null, "初始备注"), Ct);
        Assert.Equal(ForeshadowStatus.Planned, f.Status); // 起步 Planned

        // ---- Planned 态编辑：标题/描述/预计回收章三列生效，note 审计历史不被覆盖 ----
        await foreshadow.UpdateAsync(f.Id, "新标题", "新内容设计", chapterId, Ct);
        var edited = (await foreshadow.GetListAsync(null, Ct)).Single(x => x.Id == f.Id);
        Assert.Equal("新标题", edited.Title);
        Assert.Equal("新内容设计", edited.Description);
        Assert.Equal((long?)chapterId, edited.ExpectedPayoffChapterId);
        Assert.Equal("初始备注", edited.Note); // 编辑不触碰 note（审计追加写纪律）

        // ---- 入参防御：空标题 / 不存在的预计回收章 / 不存在的伏笔 ----
        await Assert.ThrowsAsync<MojingException>(() => foreshadow.UpdateAsync(f.Id, "   ", "描述", null, Ct));
        var badChapter = await Assert.ThrowsAsync<MojingException>(
            () => foreshadow.UpdateAsync(f.Id, "新标题", "描述", 999999, Ct));
        Assert.Equal(ErrorCode.ChapterNotFound, badChapter.Code);
        await Assert.ThrowsAsync<MojingException>(() => foreshadow.UpdateAsync(999999, "任意", "描述", null, Ct));

        // ---- 流转到 PendingPayoff 后仍可编辑；传 null 清除预计回收章 ----
        await foreshadow.MarkPlantedAsync(f.Id, null, Ct);
        await foreshadow.MarkPendingPayoffAsync(f.Id, null, Ct);
        await foreshadow.UpdateAsync(f.Id, "待回收态也可编辑", "描述二", null, Ct);
        var pending = (await foreshadow.GetListAsync(null, Ct)).Single(x => x.Id == f.Id);
        Assert.Equal("待回收态也可编辑", pending.Title);
        Assert.Null(pending.ExpectedPayoffChapterId); // 编辑传 null 即清除预计回收章

        // ---- PaidOff 终态拒绝改写（InvalidArgument），拒绝后字段未被触碰 ----
        await foreshadow.MarkPaidAsync(f.Id, chapterId, Ct);
        var paidEx = await Assert.ThrowsAsync<MojingException>(
            () => foreshadow.UpdateAsync(f.Id, "终态不该改写", "描述三", null, Ct));
        Assert.Equal(ErrorCode.InvalidArgument, paidEx.Code);
        var paid = (await foreshadow.GetListAsync(null, Ct)).Single(x => x.Id == f.Id);
        Assert.Equal("待回收态也可编辑", paid.Title);
        Assert.Equal("描述二", paid.Description);

        // ---- Abandoned 终态同样拒绝改写 ----
        var f2 = await foreshadow.CreateAsync(new ForeshadowEditDto("第二条", "描述", chapterId, null, null), Ct);
        await foreshadow.MarkPlantedAsync(f2.Id, null, Ct);
        await foreshadow.MarkDroppedAsync(f2.Id, "不再沿用", Ct);
        await Assert.ThrowsAsync<MojingException>(() => foreshadow.UpdateAsync(f2.Id, "第三条改写", "描述", null, Ct));

        // ---- 编辑动作写 OperationLog：object_type=Foreshadow 且 action=Update 必有记录 ----
        await using var checkDb = new ProjectDatabase(dbPath);
        var updateLogs = await checkDb.ReadAsync(conn => conn.QueryAsync<string>(
            "SELECT summary FROM OperationLog WHERE object_type = 'Foreshadow' AND action = 'Update'"));
        Assert.Contains(updateLogs, s => s.Contains("新标题")); // 首次 Planned 态编辑的留痕
    }

    // ==================== TC-S02 目标与进度聚合 ====================

    /// <summary>
    /// TC-S02：写两章后 SaveGoal/GetGoal 往返、GetProgress 数值正确（目标/当前/剩余/进度/倒推每日目标/今日达成）、
    /// GetDaily 三分口径行 + 连续写作天数、GetChapterStats 各卷/平均章长/状态分布。
    /// </summary>
    [Fact]
    public async Task GoalAndProgress_AggregateCorrectlyAfterTwoChapterWrites()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (timeline, plot, foreshadow, stats, tree, docs) = BuildServices(host);

        // 两章各写定长中文正文（无空白 → word_count=字数，非空白字符口径 AD-007）
        const string body1 = "夜渡的正文第一稿，渡口灯影摇曳映照两岸人声鼎沸，船工解缆时惊起一滩鸥鹭，浪头拍在船板上作响。";
        const string body2 = "夺印之夜更漏声残，顾家兄妹分头把守东西两廊，火折子在暗处划亮的一瞬，匾额后的铜印不翼而飞，满堂哗然，账房先生手里的算盘散了一地。";
        var chapter1 = await tree.CreateChapterAsync(null, "夜渡", Ct);
        var chapter2 = await tree.CreateChapterAsync(null, "夺印", Ct);
        await docs.SaveBodyAsync(chapter1, body1, TextDiff.CountNonWhitespace(body1), Ct); // 保存事务同写 DailyWritingStat（AD-041）
        await docs.SaveBodyAsync(chapter2, body2, TextDiff.CountNonWhitespace(body2), Ct);
        var total = (long)(TextDiff.CountNonWhitespace(body1) + TextDiff.CountNonWhitespace(body2));

        // ---- 目标保存/读取往返（单行 upsert） ----
        var due = DateOnly.FromDateTime(DateTime.Now).AddDays(10);
        var saved = await stats.SaveGoalAsync(new WritingGoalDto(10_000, 500, due, DateTime.UtcNow), Ct);
        Assert.Equal(10_000L, saved.TotalTargetWords);
        Assert.Equal(due, saved.PlanDueDate);
        var reloaded = await stats.GetGoalAsync(Ct);
        Assert.Equal(10_000L, reloaded.TotalTargetWords);
        Assert.Equal(500L, reloaded.DailyTargetWords);
        Assert.Equal(due, reloaded.PlanDueDate);

        // ---- GetProgress 数值（净口径 AD-041；total 必然小于 500，今日未达成） ----
        Assert.True(total < 500, "正文长度前提：total < 每日目标 500"); // 用例前置自检，防误改正文长度
        var progress = await stats.GetProgressAsync(Ct);
        Assert.Equal(10_000L, progress.TargetWords);
        Assert.Equal(total, progress.CurrentWords);                                 // Σ word_count（非删除章）
        Assert.Equal(10_000L - total, progress.RemainingWords);                     // max(0, 目标−当前)
        Assert.Equal(total * 100.0 / 10_000, progress.ProgressPercent, 6);          // 进度百分比（净口径）
        Assert.Equal(10, progress.DaysRemaining);                                   // 距计划日 10 天
        Assert.Equal((long)Math.Ceiling((10_000 - total) / 10.0), progress.SuggestedDailyWords); // 倒推每日目标
        Assert.False(progress.TodayTargetMet);                                      // 当日净增 total < 500

        // 每日目标调低 → 今日达成翻转（净口径 words_net ≥ daily_target_words）
        await stats.SaveGoalAsync(new WritingGoalDto(10_000, 100, due, DateTime.UtcNow), Ct);
        Assert.True((await stats.GetProgressAsync(Ct)).TodayTargetMet);

        // ---- GetDaily：三分口径行 + 连续写作天数（AD-062 chapters_touched>0 即写作日） ----
        var today0 = DateOnly.FromDateTime(DateTime.Now);
        var daily = await stats.GetDailyAsync(new DateRange(today0, today0), Ct);
        var today = daily.Days.Single();
        Assert.Equal(total, today.WordsAdded);       // 两章首存全计新增
        Assert.Equal(0L, today.WordsDeleted);        // 无删除
        Assert.Equal(total, today.WordsNet);         // 净变化 = 新增 − 删除
        Assert.Equal(2, today.ChaptersTouched);      // 两章去重计数（首存当天各计 1）
        Assert.True(daily.WritingStreakDays >= 1);   // 今日已写作 → 连续 ≥1 天

        // 非法范围拒绝
        await Assert.ThrowsAsync<MojingException>(() =>
            stats.GetDailyAsync(new DateRange(due, today0.AddDays(-1)), Ct));

        // ---- GetChapterStats：各卷/平均章长/完成分布 ----
        var chapterStats = await stats.GetChapterStatsAsync(Ct);
        Assert.Equal(total, chapterStats.TotalWords);
        Assert.Equal(2, chapterStats.Chapters.Count);
        Assert.Equal(total / 2.0, chapterStats.AverageChapterLength, 6); // 非空章均长
        Assert.Equal(0, chapterStats.AverageCompletedLength, 6);         // 无完成章 → 0
        Assert.Equal(2, chapterStats.StatusCounts.Single(s => s.Status == ChapterStatus.Draft).Count);

        // 置一章完成 → 已完成章平均与分布同步翻转
        await ExecAsync(dbPath, "UPDATE Chapter SET status = 'Completed' WHERE id = @id", new { id = chapter1 });
        var updated = await stats.GetChapterStatsAsync(Ct);
        Assert.Equal(TextDiff.CountNonWhitespace(body1), updated.AverageCompletedLength, 6); // 仅完成章平均
        Assert.Equal(1, updated.StatusCounts.Single(s => s.Status == ChapterStatus.Completed).Count);
        Assert.Equal(total, updated.Volumes.Single(v => v.VolumeId == null).Words); // 未分卷组
    }

    /// <summary>
    /// 回归（v0.6.2）：全新项目尚未保存过写作目标（WritingGoal 无行）时，
    /// GetProgressAsync 必须返回全零默认值而不是抛 ArgumentOutOfRangeException。
    /// 实机路径：React 工作台打开项目即调 WritingStats.GetProgress（桥接报错日志实证）。
    /// </summary>
    [Fact]
    public async Task Progress_WithoutGoalRow_ReturnsZeroDefaults()
    {
        using var host = new DataTestHost();
        await OpenProjectAsync(host);
        var (_, _, _, stats, _, _) = BuildServices(host);

        var progress = await stats.GetProgressAsync(Ct);

        Assert.Equal(0L, progress.TargetWords);
        Assert.Equal(0L, progress.CurrentWords);
        Assert.Equal(0.0, progress.ProgressPercent);
        Assert.Null(progress.PlanDueDate);
        Assert.Null(progress.DaysRemaining);
        Assert.False(progress.TodayTargetMet);
    }

    /// <summary>
    /// 回归（v0.6.2）：目标行存在但 plan_due_date 为 NULL（用户只设目标不设计划日，最常见初始态）时，
    /// GetProgressAsync 不得抛 ArgumentOutOfRangeException，且 PlanDueDate 必须为 null（不是 0001-01-01）。
    /// 实机路径：打开既有项目即触发（WritingGoal 有行、due 为 NULL）。
    /// </summary>
    [Fact]
    public async Task Progress_GoalRowWithNullDue_MapsWithoutThrowing()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (_, _, _, stats, _, _) = BuildServices(host);
        // 项目初始化已种下 id=1 的单行目标（0/0/NULL），此处只改成目标已设、计划日未设的实机状态
        await ExecAsync(dbPath,
            "UPDATE WritingGoal SET total_target_words = 10000, daily_target_words = 500, plan_due_date = NULL WHERE id = 1",
            new { });

        var progress = await stats.GetProgressAsync(Ct);

        Assert.Equal(10_000L, progress.TargetWords);
        Assert.Null(progress.PlanDueDate);
        Assert.Null(progress.DaysRemaining);
        Assert.Null(progress.SuggestedDailyWords);
    }
}

/// <summary>
/// WeakReferenceMessenger 测试接收器（用例内临时注册状态广播断言；用完注销防串扰）。
/// </summary>
internal static class WeakReferenceMessengerReset
{
    private static Action<CardStatusChangedMessage>? _sink;

    private static object? Recipient { get; set; } // 哨兵接收者：强引用保活，避免弱引用被 GC 提前回收

    /// <summary>注册接收回调（挂在哨兵对象上）。</summary>
    public static void Register(Action<CardStatusChangedMessage> sink)
    {
        _sink = sink;
        Recipient = new object();
        WeakReferenceMessenger.Default
            .Register<CardStatusChangedMessage>(Recipient, (_, m) => _sink?.Invoke(m));
    }

    /// <summary>注销（防用例间消息串扰；架构注释"面板关闭必须注销订阅"同理）。</summary>
    public static void Unregister()
    {
        if (Recipient is not null)
        {
            WeakReferenceMessenger.Default.Unregister<CardStatusChangedMessage>(Recipient);
            Recipient = null;
        }
        _sink = null;
    }
}
