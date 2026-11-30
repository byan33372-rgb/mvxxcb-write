using Dapper;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Services;

namespace Mojing.Tests.Data;

/// <summary>
/// 正文文档服务与章节树阶段 3 用例（Quality/02 计划 TC-V01/V02/A01/R01/S01）：
/// 版本创建与恢复往返、快照阈值触发、批注全列往返、回收站、保存事务一致性。
/// 复用 DataLayerTests 的 DataTestHost 临时库基建（每个用例独立数据根，互不串扰）。
/// </summary>
public sealed class ChapterDocumentTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>构造待测服务组：文档服务 + 章节树服务（共享 DataTestHost 的项目库会话）。</summary>
    private static (ChapterDocumentService Docs, ChapterTreeService Tree) BuildServices(DataTestHost host)
    {
        var provider = (IProjectDbProvider)host.Projects; // ProjectService 自身即当前库提供方（内部装配契约）
        var log = new FileLogWriter(host.Paths.LogsRoot);
        return (new ChapterDocumentService(provider, host.Projects.OpLog, log),
                new ChapterTreeService(provider, host.Projects.OpLog, log));
    }

    /// <summary>打开测试项目并返回库路径（用例公共前置）。</summary>
    private static async Task<string> OpenProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync($"文档测试{Guid.NewGuid():N}", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后各服务才有当前库
        return info.DbPath;
    }

    /// <summary>直连库执行一条写 SQL（测试辅助：回填时间戳等场景）。</summary>
    private static async Task<int> ExecAsync(string dbPath, string sql, object param)
    {
        await using var db = new ProjectDatabase(dbPath);
        return await db.WriteAsync(conn => conn.ExecuteAsync(sql, param));
    }

    /// <summary>直连库读取单值（标量数值）。</summary>
    private static async Task<T> ScalarAsync<T>(string dbPath, string sql, object? param = null) where T : struct
    {
        await using var db = new ProjectDatabase(dbPath);
        return await db.ReadAsync(conn => conn.ExecuteScalarAsync<T>(sql, param ?? new { }));
    }

    /// <summary>直连库读取单行。</summary>
    private static async Task<T?> SingleAsync<T>(string dbPath, string sql, object? param = null)
    {
        await using var db = new ProjectDatabase(dbPath);
        return await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<T>(sql, param ?? new { }));
    }

    // ============ TC-V01 版本创建与恢复往返 ============

    /// <summary>
    /// TC-V01：写入→修改→CreateVersion→再修改→Restore→PreRestore 生成、版本行数不减、恢复后内容一致（Modules/09 §5）。
    /// Manual 快照与最近快照查重（Modules/09 §6.1），故先让正文与基线快照不同再建 Manual。
    /// </summary>
    [Fact]
    public async Task VersionCreateModifyRestore_RoundTrip()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (docs, tree) = BuildServices(host);

        var chapterId = await tree.CreateChapterAsync(null, "恢复测试章", Ct);
        var bodyA = "夜渡的正文第一稿，渡口灯影摇曳。";
        await docs.SaveBodyAsync(chapterId, bodyA, TextDiff.CountNonWhitespace(bodyA), Ct); // 首存（同时落基线 Auto 快照）

        // 修改正文（小改动：30 分钟内且 <1000 字 → 不触发 Auto 快照），使其与基线快照不同
        var bodyB = bodyA + "后续新增的情节。";
        await docs.SaveBodyAsync(chapterId, bodyB, TextDiff.CountNonWhitespace(bodyB), Ct);

        // 手动命名快照（Manual，正文 bodyB ≠ 最近快照 bodyA → 落新行而非查重命中）
        var manualVersionId = await docs.CreateVersionAsync(chapterId, bodyB, "定稿前", "给编辑的存档", VersionSource.Manual, Ct);
        Assert.True(manualVersionId > 0);

        // 再修改正文后恢复（小改动不触发 Auto）
        var bodyC = bodyB + "又补一句。";
        await docs.SaveBodyAsync(chapterId, bodyC, TextDiff.CountNonWhitespace(bodyC), Ct);
        var beforeRestore = await docs.ListVersionsAsync(chapterId, Ct);
        Assert.Equal(2, beforeRestore.Count); // 基线 Auto + Manual

        // 恢复 Manual 快照：应先落 PreRestore 快照（版本行数只增不减），再覆盖当前三列
        await docs.RestoreAsync(manualVersionId, Ct);

        var afterRestore = await docs.ListVersionsAsync(chapterId, Ct);
        Assert.True(afterRestore.Count == beforeRestore.Count + 1, "恢复不得删除/改写任何版本行，仅新增 PreRestore 快照");
        Assert.Contains(afterRestore, v => v.Source == VersionSource.PreRestore); // PreRestore 强制快照已生成
        Assert.Contains(afterRestore, v => v.Id == manualVersionId && v.Source == VersionSource.Manual); // 原快照原样保留

        // 恢复后内容与目标版本一致（Load 三列与 ListVersions 全在）
        var doc = await docs.LoadAsync(chapterId, Ct);
        Assert.Equal(bodyB, doc.BodyText);
        Assert.Equal(TextDiff.CountNonWhitespace(bodyB), doc.WordCount);

        // 目标版本正文仍可解压读取（恢复不破坏版本行）
        Assert.Equal(bodyB, await docs.GetVersionBodyAsync(manualVersionId, Ct));
    }

    // ============ TC-V02 快照阈值触发 ============

    /// <summary>
    /// TC-V02：自动快照阈值各验一次——① 距上次快照 ≥30 分钟且正文有变化；② 距上次快照字数净增 ≥1000 字；③ 小改动不触发。
    /// </summary>
    [Fact]
    public async Task AutoSnapshotThresholds_30minAnd1000words()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (docs, tree) = BuildServices(host);

        // ---- ① ≥30 分钟阈值：基线快照回拨 31 分钟后，正文有变化的保存应触发 Auto 快照 ----
        var ch30 = await tree.CreateChapterAsync(null, "三十分钟阈值章", Ct);
        var bodyA = "旧稿内容一。";
        await docs.SaveBodyAsync(ch30, bodyA, TextDiff.CountNonWhitespace(bodyA), Ct); // 首存建立基线快照
        var oldTime = DateTime.UtcNow.AddMinutes(-31).ToString("O"); // 回拨 31 分钟（超过 30 分钟阈值）
        await ExecAsync(dbPath,
            "UPDATE ManuscriptVersion SET created_at = @oldTime WHERE chapter_id = @ch30 AND id = " +
            "(SELECT id FROM ManuscriptVersion WHERE chapter_id = @ch30 ORDER BY created_at DESC, id DESC LIMIT 1)",
            new { oldTime, ch30 });

        var bodyB = "旧稿内容一，补上了后续的转折。";
        await docs.SaveBodyAsync(ch30, bodyB, TextDiff.CountNonWhitespace(bodyB), Ct);
        var versions30 = (await docs.ListVersionsAsync(ch30, Ct)).ToList();
        Assert.Equal(2, versions30.Count); // 基线 + 新 Auto 快照
        Assert.Equal(VersionSource.Auto, versions30[0].Source); // 最新一条为 Auto
        Assert.Contains("30 分钟", versions30[0].Note); // 备注写触发依据摘要（不含正文内容）

        // ---- ② ≥1000 字阈值：距上次快照字数净增 ≥1000 → 立即触发（距上次快照仅数秒）----
        var ch1000 = await tree.CreateChapterAsync(null, "千字阈值章", Ct);
        var seedBody = "起笔。";
        await docs.SaveBodyAsync(ch1000, seedBody, TextDiff.CountNonWhitespace(seedBody), Ct); // 基线快照 word_count=3
        var bigBody = seedBody + new string('字', 1200); // 距基线净增 1200 字（≥1000）
        await docs.SaveBodyAsync(ch1000, bigBody, TextDiff.CountNonWhitespace(bigBody), Ct);
        var versions1000 = (await docs.ListVersionsAsync(ch1000, Ct)).ToList();
        Assert.Equal(2, versions1000.Count);
        Assert.Equal(VersionSource.Auto, versions1000[0].Source);
        Assert.Contains("1000", versions1000[0].Note); // 字数触发依据入备注

        // ---- ③ 小改动不触发：30 分钟内且净增 <1000 字 → 不新增快照 ----
        var smallBody = bigBody + "，收束一句。";
        await docs.SaveBodyAsync(ch1000, smallBody, TextDiff.CountNonWhitespace(smallBody), Ct);
        Assert.Equal(2, (await docs.ListVersionsAsync(ch1000, Ct)).Count); // 数量不变
    }

    // ============ TC-A01 批注往返 ============

    /// <summary>
    /// TC-A01：批注创建→读取全列一致（含 selected_text/status/degraded/context_*，AD-048/056）→
    /// 改状态/加新/删旧再同步 → Id 稳定、行增删正确。
    /// </summary>
    [Fact]
    public async Task AnnotationRoundtrip_AllColumns()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (docs, tree) = BuildServices(host);

        var chapterId = await tree.CreateChapterAsync(null, "批注测试章", Ct);
        var body = "他推开门，雨声灌进屋檐，灯芯爆了一下。";
        await docs.SaveBodyAsync(chapterId, body, TextDiff.CountNonWhitespace(body), Ct);

        // 新建两条批注（Id=0 表示未落库，保存时回填主键）
        var a1 = new AnnotationDto(0, chapterId, 4, 13, "雨声灌进屋檐", "注意雨的意象贯穿",
            AnnotationKind.Highlight, AnchorStatus.Open, false, "他推开门，", "，灯芯爆了一下。", default, default);
        var a2 = new AnnotationDto(0, chapterId, 0, 3, "他推", "开头是否改用对话切入？",
            AnnotationKind.Question, AnchorStatus.Open, false, "", "推开门，雨声", default, default);

        var saved = await docs.SaveAnnotationsAsync(chapterId, new[] { a1, a2 }, Ct);
        Assert.All(saved, s => Assert.True(s.Id > 0, "新批注应回填主键"));
        Assert.Equal(2, saved.Count);

        // 读取往返：全列一致（Id/偏移/selected_text/note/kind/status/degraded/context_*）
        // GetAnnotations 按 start_offset 升序返回：a2(start=0) 在前、a1(start=4) 在后；saved 保持输入序
        var loaded = (await docs.GetAnnotationsAsync(chapterId, Ct)).ToList();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(a2.StartOffset, loaded[0].StartOffset); // 升序验证
        Assert.Equal(a1.StartOffset, loaded[1].StartOffset);
        Assert.Equal(saved[0].Id, loaded[1].Id); // Id 一致（跨顺序配对）
        Assert.Equal(saved[1].Id, loaded[0].Id);
        var l1 = loaded.Single(x => x.Id == saved[0].Id);
        Assert.Equal(a1.StartOffset, l1.StartOffset);
        Assert.Equal(a1.EndOffset, l1.EndOffset);
        Assert.Equal(a1.SelectedText, l1.SelectedText);
        Assert.Equal(a1.NoteText, l1.NoteText);
        Assert.Equal(AnnotationKind.Highlight, l1.Kind);
        Assert.Equal(AnchorStatus.Open, l1.Status);
        Assert.False(l1.Degraded);
        Assert.Equal(a1.ContextBefore, l1.ContextBefore);
        Assert.Equal(a1.ContextAfter, l1.ContextAfter);
        Assert.True(l1.CreatedAtUtc > DateTime.MinValue, "created_at 应由库端生成");

        // 二次同步：a1 置 Resolved + degraded=true；删除 a2；新增 a3 —— Id 稳定、增删正确
        var resolved1 = saved[0] with { Status = AnchorStatus.Resolved, Degraded = true };
        var a3 = new AnnotationDto(0, chapterId, 14, 15, "灯", "灯芯伏笔，后文回收",
            AnnotationKind.Comment, AnchorStatus.Open, false, "屋檐，", "芯爆了一下。", default, default);
        var saved2 = await docs.SaveAnnotationsAsync(chapterId, new[] { resolved1, a3 }, Ct);
        Assert.Equal(2, saved2.Count);
        Assert.Equal(resolved1.Id, saved2[0].Id); // 更新行 Id 不变（不重建行）

        var loaded2 = (await docs.GetAnnotationsAsync(chapterId, Ct)).ToList();
        Assert.Equal(2, loaded2.Count); // a2 已被删除
        Assert.DoesNotContain(loaded2, x => x.Id == saved[1].Id);
        var l1b = loaded2.Single(x => x.Id == saved[0].Id);
        Assert.Equal(AnchorStatus.Resolved, l1b.Status);
        Assert.True(l1b.Degraded); // degraded 整型 0/1 列往返
    }

    // ============ TC-R01 回收站 ============

    /// <summary>
    /// TC-R01：Recycle→ListRecycled→Restore→正文不丢（AD-055 软删除语义）；
    /// 回收站章禁止 Load/Save；树与回收站列表互斥。
    /// </summary>
    [Fact]
    public async Task RecycleAndRestore_KeepsBody()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (docs, tree) = BuildServices(host);

        var chapterId = await tree.CreateChapterAsync(null, "回收测试章", Ct);
        var body = "回收前的正文，删了也要能找回来。";
        var wc = TextDiff.CountNonWhitespace(body);
        await docs.SaveBodyAsync(chapterId, body, wc, Ct);

        // 移入回收站（软删除）
        await docs.RecycleAsync(chapterId, Ct);

        // 树中不再出现；回收站列表出现且带删除时间
        Assert.DoesNotContain(await tree.GetTreeAsync(Ct), n => n.Id == chapterId);
        var recycled = await docs.ListRecycledAsync(Ct);
        var item = Assert.Single(recycled);
        Assert.Equal(chapterId, item.Id);
        Assert.Equal("回收测试章", item.Title);
        Assert.NotNull(item.DeletedAtUtc);

        // 回收站章禁止编辑读取（软删除语义）
        var exLoad = await Assert.ThrowsAsync<MojingException>(() => docs.LoadAsync(chapterId, Ct));
        Assert.Equal(ErrorCode.ChapterNotFound, exLoad.Code);
        var exSave = await Assert.ThrowsAsync<MojingException>(() =>
            docs.SaveBodyAsync(chapterId, "不应写入", 4, Ct));
        Assert.Equal(ErrorCode.ChapterNotFound, exSave.Code);

        // 恢复：树回归、正文/字数原样、回收站清空
        await docs.RestoreRecycledAsync(chapterId, Ct);
        var doc = await docs.LoadAsync(chapterId, Ct);
        Assert.Equal(body, doc.BodyText);
        Assert.Equal(wc, doc.WordCount);
        Assert.Contains(await tree.GetTreeAsync(Ct), n => n.Id == chapterId);
        Assert.Empty(await docs.ListRecycledAsync(Ct));
    }

    // ============ TC-S01 保存事务一致性 ============

    /// <summary>
    /// TC-S01：SaveBody 单事务一致性——Chapter.word_count 与 DailyWritingStat 同步正确
    /// （AD-041 三分口径：added/deleted/net；chapters_touched 同日去重）。
    /// </summary>
    [Fact]
    public async Task SaveBody_UpdatesChapterAndDailyStatAtomically()
    {
        using var host = new DataTestHost();
        var dbPath = await OpenProjectAsync(host);
        var (docs, tree) = BuildServices(host);

        var chapterId = await tree.CreateChapterAsync(null, "一致性测试章", Ct);
        var statDate = DateTime.Now.ToString("yyyy-MM-dd"); // 统计日 = 本地日（AD-041）

        // ---- 第一次保存：+100 字（净增）----
        var body1 = new string('文', 100);
        await docs.SaveBodyAsync(chapterId, body1, 100, Ct);

        Assert.Equal(100, await ScalarAsync<long>(dbPath, "SELECT word_count FROM Chapter WHERE id = @chapterId", new { chapterId }));
        var stat1 = await SingleAsync<(string StatDate, long Added, long Deleted, long Net, long Touched)>(
            dbPath,
            "SELECT stat_date, words_added, words_deleted, words_net, chapters_touched FROM DailyWritingStat WHERE stat_date = @statDate",
            new { statDate });
        Assert.Equal(100, stat1.Added);
        Assert.Equal(0, stat1.Deleted);
        Assert.Equal(100, stat1.Net);
        Assert.Equal(1, stat1.Touched); // 首次保存当天计入 chapters_touched

        // ---- 第二次保存：缩短到 40 字（净删 60，同一章同日）----
        var body2 = new string('删', 40);
        await docs.SaveBodyAsync(chapterId, body2, 40, Ct);

        Assert.Equal(40, await ScalarAsync<long>(dbPath, "SELECT word_count FROM Chapter WHERE id = @chapterId", new { chapterId }));
        var stat2 = await SingleAsync<(string StatDate, long Added, long Deleted, long Net, long Touched)>(
            dbPath,
            "SELECT stat_date, words_added, words_deleted, words_net, chapters_touched FROM DailyWritingStat WHERE stat_date = @statDate",
            new { statDate });
        Assert.Equal(100, stat2.Added);   // 累计新增不变
        Assert.Equal(60, stat2.Deleted);   // 累计删除 +60
        Assert.Equal(40, stat2.Net);       // 净变化 = 100 - 60
        Assert.Equal(1, stat2.Touched);    // 同章同日去重：不再累加

        // 仅一行统计（当日行 upsert，不重复建行）
        Assert.Equal(1L, await ScalarAsync<long>(dbPath, "SELECT COUNT(*) FROM DailyWritingStat"));
    }
}
