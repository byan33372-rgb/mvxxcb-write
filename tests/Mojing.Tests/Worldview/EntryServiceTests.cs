using Dapper;
using Mojing.Core.Messages;
using Mojing.Data.Services;

namespace Mojing.Tests.Worldview;

/// <summary>
/// TC-E01 词条模板与基础操作（Quality 测试计划 E 系列核心）：人物词条创建时预置模板字段自动插入；
/// 附带别名唯一、关系同向+反向去重、重命名不回改提及等 M4 服务层回归断言。
/// </summary>
public sealed class EntryServiceTests
{
    /// <summary>Character 预置模板字段键序列（Modules/04 §3.3 权威清单顺序）。</summary>
    private static readonly string[] CharacterFieldKeys = ["appearance", "personality", "birth_date", "death_date", "title", "faction", "motive"];

    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// TC-E01：创建人物词条 → 7 个预置字段值行自动插入（键/顺序/必填/空值全对）+ 详情可读 + 删除影响面正确。
    /// </summary>
    [Fact]
    public async Task CreateCharacter_InsertsPresetTemplateFields()
    {
        using var host = new WorldviewTestHost();

        // ① 创建人物词条（CreateAsync 按类型插预置字段值行）
        var entryId = await host.Entries.CreateAsync("Character", "林晚照", "女主角", Ct);
        Assert.True(entryId > 0);

        // ② 详情装配：模板字段齐、顺序对、必填标记对、值为空
        var detail = await host.Entries.GetDetailAsync(entryId, Ct);
        Assert.Equal("Character", detail.Type);
        Assert.Equal("林晚照", detail.Name);
        Assert.Equal(CharacterFieldKeys.Length, detail.Fields.Count); // 7 个预置字段
        Assert.Equal(CharacterFieldKeys, detail.Fields.Select(f => f.FieldKey).ToArray()); // sort_order 排序即清单顺序

        var appearance = detail.Fields.First(f => f.FieldKey == "appearance");
        Assert.True(appearance.IsRequired);                        // 外貌必填（Modules/04 §3.3）
        Assert.Equal("MultiText", appearance.ValueType);           // 多行文本
        Assert.Equal(string.Empty, appearance.ValueText);          // 空值行
        var birth = detail.Fields.First(f => f.FieldKey == "birth_date");
        Assert.False(birth.IsRequired);                            // 生日非必填
        Assert.Equal("Date", birth.ValueType);

        // ③ 库内核对：EntryFieldValue 行数与预置定义数一致（每定义一行空值）
        var valueCount = await QueryScalarAsync(host, $"SELECT COUNT(*) FROM EntryFieldValue WHERE entry_id = {entryId}");
        Assert.Equal(CharacterFieldKeys.Length, valueCount);

        // ④ 其他类型模板独立：概念词条 4 字段，互不串扰
        var conceptId = await host.Entries.CreateAsync("Concept", "灵潮", "世界观规则", Ct);
        var concept = await host.Entries.GetDetailAsync(conceptId, Ct);
        Assert.Equal(["definition", "rules", "cost", "first_appear"], concept.Fields.Select(f => f.FieldKey).ToArray());

        // ⑤ 删除影响面：7 字段值 + 级联口径（Modules/04 §1 影响面确认数据源）
        var impact = await host.Entries.DeleteAsync(entryId, Ct);
        Assert.Equal("林晚照", impact.Name);
        Assert.Equal(CharacterFieldKeys.Length, impact.FieldValueCount);
        Assert.Equal(0, impact.AliasCount);
        Assert.Equal(0, impact.MentionCount);
        var remaining = await host.Entries.FindByNameAsync("林晚照", Ct);
        Assert.Empty(remaining); // 删除后同名查找为空
    }

    /// <summary>别名唯一约束 + 关系同向/反向去重 + 收藏切换（M4 服务层核心回归）。</summary>
    [Fact]
    public async Task AliasRelationLink_EnforceDedupRules()
    {
        using var host = new WorldviewTestHost();
        var a = await host.Entries.CreateAsync("Character", "沈孤鸿", "", Ct);
        var b = await host.Entries.CreateAsync("Organization", "玄影门", "", Ct);
        var c = await host.Entries.CreateAsync("Character", "林晚照", "", Ct);

        // ---- 别名：正常新增 + 重复拒绝 ----
        var aliasId = await host.Entries.AddAliasAsync(a, "孤鸿", Ct);
        Assert.True(aliasId > 0);
        await Assert.ThrowsAsync<Mojing.Core.MojingException>(
            () => host.Entries.AddAliasAsync(a, "孤鸿", Ct)); // UNIQUE(entry_id, alias_text)

        // ---- 关系：同向去重 + 反向去重 + 自环拒绝 ----
        var relId = await host.Entries.AddRelationAsync(a, b, "BelongsTo", "", false, Ct);
        Assert.True(relId > 0);
        await Assert.ThrowsAsync<Mojing.Core.MojingException>(
            () => host.Entries.AddRelationAsync(a, b, "BelongsTo", "", false, Ct)); // 同向重复
        await Assert.ThrowsAsync<Mojing.Core.MojingException>(
            () => host.Entries.AddRelationAsync(b, a, "BelongsTo", "", false, Ct)); // 反向重复（M0 §5）
        await Assert.ThrowsAsync<Mojing.Core.MojingException>(
            () => host.Entries.AddRelationAsync(a, a, "Friend", "", true, Ct));     // 自环（DB CHECK 双保险）

        // ---- GetRelations from+to 双向合并：从 a 发起查询到 1 条出向；从 b 查询到 1 条入向 ----
        var fromA = await host.Entries.GetRelationsAsync(a, Ct);
        var fromB = await host.Entries.GetRelationsAsync(b, Ct);
        Assert.Single(fromA);
        Assert.True(fromA[0].IsOutgoing);
        Assert.Single(fromB);
        Assert.False(fromB[0].IsOutgoing);
        Assert.Equal("沈孤鸿", fromB[0].FromName); // 双端名称 join 正确

        // ---- 对称关系双向合并去重：Friend 只呈现一条（M5 §2.1）----
        await host.Entries.AddRelationAsync(c, a, "Friend", "", true, Ct);
        var relA = await host.Entries.GetRelationsAsync(a, Ct);
        var friends = relA.Where(r => r.RelType == "Friend").ToList();
        Assert.Single(friends); // (c,a) 与 (a,c) 视为同一关系

        // ---- 参见链接：同对去重 ----
        var linkId = await host.Entries.AddLinkAsync(a, c, "同门", Ct);
        await Assert.ThrowsAsync<Mojing.Core.MojingException>(
            () => host.Entries.AddLinkAsync(a, c, "重复", Ct));
        await host.Entries.RemoveLinkAsync(linkId, Ct);

        // ---- 收藏切换（favorite 0/1，AD-048）----
        await host.Entries.SetFavoriteAsync(a, true, Ct);
        var detail = await host.Entries.GetDetailAsync(a, Ct);
        Assert.True(detail.Favorite);
    }

    /// <summary>重命名不回改既有提及 matched_text（Modules/04 §9.4 快照口径；提及由手动创建承载验证）。</summary>
    [Fact]
    public async Task UpdateName_KeepsMentionSnapshot()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "旧名角色", "", Ct);
        var chapterId = await host.Tree.CreateChapterAsync(null, "第一章", Ct);
        var body = "旧名角色登场。";
        await host.Documents.SaveBodyAsync(chapterId, body, body.Length, Array.Empty<Mojing.Core.OffsetDelta>(), Ct);

        // 手动创建 Confirmed 提及（[[ ]] 显式关联等价数据形态）
        await host.Scanner.CreateManualMentionAsync(chapterId, entryId, 0, 4, "旧名角色", Ct);

        // 重命名后：提及 matched_text 保持快照
        await host.Entries.UpdateAsync(entryId, "新名角色", null, null, Ct);
        var mentions = await host.Scanner.GetChapterMentionsAsync(chapterId, Ct);
        var mention = Assert.Single(mentions);
        Assert.Equal("旧名角色", mention.MatchedText); // 不回改（重扫才按新名重建候选）
        Assert.Equal(Mojing.Core.Enums.MentionStatus.Confirmed, mention.Status);
    }

    /// <summary>用例辅助：项目库上执行标量查询（读连接）。</summary>
    internal static Task<long> QueryScalarAsync(WorldviewTestHost host, string sql)
        => host.Db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(sql));
}
