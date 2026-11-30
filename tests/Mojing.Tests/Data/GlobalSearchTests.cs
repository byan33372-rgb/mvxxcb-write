using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Search;
using Mojing.Data.Services;
using Mojing.Parsing;

namespace Mojing.Tests.Data;

/// <summary>
/// 全局搜索聚合服务用例（Quality 计划 TC-GS01）：建章/批注/素材/词条/剧情卡/伏笔后，
/// 关键词跨域命中、每域分组返回、正文偏移定位、别名命中标注、域筛选与空域分组。
/// 复用 DataLayerTests 的 DataTestHost 临时库基建（每个用例独立数据根，互不串扰）。
/// </summary>
public sealed class GlobalSearchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>构造待测服务组：树/文档/素材/词条/剧情/伏笔 + 全局搜索（共享 DataTestHost 项目库会话）。</summary>
    private static (ChapterTreeService Tree, ChapterDocumentService Docs, MaterialService Materials,
        EntryService Entries, PlotBoardService Plots, ForeshadowService Foreshadows, GlobalSearchService Search)
        BuildServices(DataTestHost host)
    {
        var provider = (IProjectDbProvider)host.Projects; // ProjectService 自身即当前库提供方
        var log = new FileLogWriter(host.Paths.LogsRoot);
        var materials = new MaterialService(host.Projects, new ParserRegistry()); // 素材域复用其 FTS 检索
        return (new ChapterTreeService(provider, host.Projects.OpLog, log),
                new ChapterDocumentService(provider, host.Projects.OpLog, log),
                materials,
                new EntryService(provider, host.Projects.OpLog, new AssetService(provider)),
                new PlotBoardService(provider, host.Projects.OpLog, log),
                new ForeshadowService(provider, host.Projects.OpLog, log),
                new GlobalSearchService(provider, materials));
    }

    /// <summary>打开测试项目（用例公共前置）。</summary>
    private static async Task OpenProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync($"搜索测试{Guid.NewGuid():N}", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后各服务才有当前库
    }

    /// <summary>
    /// TC-GS01_全局搜索12域聚合：一个关键词（"秘钥"）在正文/批注/素材/人物词条/剧情卡/伏笔六类域同时命中；
    /// 正文命中带精确偏移；章节/卷标题同域分组；别名命中标注"别名：X"；域筛选只返回勾选域；空域返回空组。
    /// </summary>
    [Fact]
    public async Task GlobalSearch_AggregatesHitsAcrossDomains()
    {
        using var host = new DataTestHost();
        await OpenProjectAsync(host);
        var (tree, docs, materials, entries, plots, foreshadows, search) = BuildServices(host);

        // ---- 数据铺设：同一关键词"秘钥"写入六类可检索域 ----
        var volumeId = await tree.CreateVolumeAsync("古塔卷", Ct);                       // 卷标题命中（章节域）
        var chapterId = await tree.CreateChapterAsync(volumeId, "古塔夜探", Ct);         // 章标题命中（章节域）
        var body = "墨境秘钥深藏于古塔之顶，等待有缘人。";                                 // 秘钥 位于偏移 2
        await docs.SaveBodyAsync(chapterId, body, TextDiff.CountNonWhitespace(body), Ct);

        // 批注（note_text 含关键词；偏移 2~4 = "秘钥"）
        var now = DateTime.UtcNow;
        await docs.SaveAnnotationsAsync(chapterId, new[]
        {
            new AnnotationDto(0, chapterId, 2, 4, "秘钥", "此处秘钥伏笔需回收", AnnotationKind.Comment,
                AnchorStatus.Open, false, "", "深藏于", now, now),
        }, Ct);

        // 素材（标题首行即含关键词，走 material_fts/LIKE）
        var material = await materials.ImportTextAsync("古籍残页：秘钥藏于塔顶暗格。", SourceType.Manual, null, Ct);
        Assert.Contains("秘钥", material.Title); // 自动标题取首行，标题命中即可展示

        // 人物词条（名称含关键词 + 别名单独可检索）
        var entryId = await entries.CreateAsync("Character", "守秘钥的老者", "据传掌握秘钥", Ct);
        await entries.AddAliasAsync(entryId, "守钥人", Ct);

        // 剧情卡（标题含关键词）
        var arc = await plots.CreateArcAsync("主线", null, StoryArcKind.Main, Ct);
        await plots.CreateCardAsync(new PlotCardEditDto(arc.Id, "秘钥争夺战", "围绕秘钥的各方争夺", null), Ct);

        // 伏笔（标题含关键词，埋设章=测试章）
        await foreshadows.CreateAsync(new ForeshadowEditDto("秘钥去向", "塔顶秘钥最终去向", chapterId, null, null), Ct);

        // ---- ① 全域聚合：12 域分组、六类域命中、正文偏移精确定位 ----
        var result = await search.SearchAsync(new GlobalSearchQuery("秘钥", null), Ct);

        Assert.Equal(12, result.Groups.Count); // 空选=全选，12 域分组恒返回（Modules/11 §3）
        Assert.True(result.TotalHits >= 6, $"跨域命中应 ≥6，实际 {result.TotalHits}");

        var bodyGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.ChapterBody);
        var bodyHit = Assert.Single(bodyGroup.Hits);
        Assert.Equal(chapterId, bodyHit.ChapterId);         // 可跳转章节
        Assert.Equal(2, bodyHit.Offset);                    // 正文偏移精确定位（AD-007）
        Assert.Equal(2, bodyHit.Length);                    // "秘钥" 两字符
        Assert.Equal("古塔夜探", bodyHit.Title);            // 结果名称=章名
        Assert.Contains("秘钥", bodyHit.Context);           // 上下文含命中词

        var annotationGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.Annotation);
        var annotationHit = Assert.Single(annotationGroup.Hits);
        Assert.Equal(chapterId, annotationHit.ChapterId);   // 批注跳转 = 所在章 + start_offset
        Assert.Equal(2, annotationHit.Offset);
        Assert.Contains("此处秘钥伏笔需回收", annotationHit.Context);

        var materialGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.Material);
        Assert.NotEmpty(materialGroup.Hits);                // 素材域经 material_fts/LIKE 命中

        var characterGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.EntryCharacter);
        var characterHit = Assert.Single(characterGroup.Hits);
        Assert.Equal("守秘钥的老者", characterHit.Title);   // 词条名命中
        Assert.Equal(entryId, characterHit.ObjectId);

        var cardGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.PlotCard);
        var cardHit = Assert.Single(cardGroup.Hits);
        Assert.Equal("秘钥争夺战", cardHit.Title);          // 剧情卡标题命中

        var foreshadowGroup = Assert.Single(result.Groups, g => g.Domain == SearchDomain.Foreshadow);
        var foreshadowHit = Assert.Single(foreshadowGroup.Hits);
        Assert.Equal("秘钥去向", foreshadowHit.Title);      // 伏笔标题命中
        Assert.Equal(chapterId, foreshadowHit.ChapterId);   // 埋设章随命中返回（跳转依据）

        // 无关词条域应为空组（同词未命中），验证"六类合一域拆六域展示"
        Assert.Empty(Assert.Single(result.Groups, g => g.Domain == SearchDomain.EntryLocation).Hits);
        Assert.Empty(Assert.Single(result.Groups, g => g.Domain == SearchDomain.EntryConcept).Hits);

        // ---- ② 章节域：章标题与卷标题同域命中 ----
        var titleResult = await search.SearchAsync(new GlobalSearchQuery("古塔", null), Ct);
        var titleGroup = Assert.Single(titleResult.Groups, g => g.Domain == SearchDomain.ChapterTitle);
        Assert.Equal(2, titleGroup.Hits.Count);             // 章标题"古塔夜探" + 卷标题"古塔卷"
        Assert.Contains(titleGroup.Hits, h => h.Title == "古塔夜探" && h.ChapterId == chapterId);
        Assert.Contains(titleGroup.Hits, h => h.Title == "古塔卷" && h.ChapterId is null);

        // ---- ③ 别名检索：IncludeAlias=true 命中并标注，false 不命中 ----
        var aliasHit = await search.SearchAsync(new GlobalSearchQuery("守钥人", null, IncludeAlias: true), Ct);
        var aliasGroup = Assert.Single(aliasHit.Groups, g => g.Domain == SearchDomain.EntryCharacter);
        var aliasEntry = Assert.Single(aliasGroup.Hits);
        Assert.Equal(entryId, aliasEntry.ObjectId);
        Assert.StartsWith("别名：守钥人", aliasEntry.Context); // 别名命中标注（Modules/11 §4）

        var noAlias = await search.SearchAsync(new GlobalSearchQuery("守钥人", null, IncludeAlias: false), Ct);
        Assert.Empty(Assert.Single(noAlias.Groups, g => g.Domain == SearchDomain.EntryCharacter).Hits);

        // ---- ④ 域筛选：只返回勾选域分组 ----
        var filtered = await search.SearchAsync(new GlobalSearchQuery("秘钥", new[] { SearchDomain.Annotation }), Ct);
        var filteredGroup = Assert.Single(filtered.Groups); // 仅勾选域返回
        Assert.Equal(SearchDomain.Annotation, filteredGroup.Domain);

        // ---- ⑤ 空关键词拒绝（与 SearchBookAsync 同口径）----
        await Assert.ThrowsAsync<MojingException>(
            () => search.SearchAsync(new GlobalSearchQuery("   ", null), Ct));
    }
}
