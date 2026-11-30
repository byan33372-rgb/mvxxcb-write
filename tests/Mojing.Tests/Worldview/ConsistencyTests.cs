using Dapper;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Data.Database;

namespace Mojing.Tests.Worldview;

/// <summary>
/// TC-C01 一致性检查（M10 §2）：生日>忌日 R08(a) Error 命中（ISO-8601 字典序口径，模糊文本不参与）；
/// 附带 R01 重名 / R02 别名冲突 / R06 必填缺失 / R10(b) EntryRef 悬空的只读断言（检查全程零写库）。
/// </summary>
public sealed class ConsistencyTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// TC-C01：生日 1024-03-01 > 忌日 1024-01-01 → R08 Error（证据含两值）；修正后同词条重查零命中。
    /// </summary>
    [Fact]
    public async Task BirthAfterDeath_TriggersR08Error()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "玄机子", "", Ct);
        var fields = (await host.Entries.GetDetailAsync(entryId, Ct)).Fields;
        var birthId = fields.First(f => f.FieldKey == "birth_date").DefinitionId;
        var deathId = fields.First(f => f.FieldKey == "death_date").DefinitionId;

        // 写入矛盾值：生日在忌日之后（ISO-8601 字典序即时间序，AD-007）
        await host.Entries.SaveFieldAsync(entryId, birthId, "1024-03-01", Ct);
        await host.Entries.SaveFieldAsync(entryId, deathId, "1024-01-01", Ct);

        // 全量检查：R08(a) Error 命中，证据为两值原文（M10 §3.2 Evidence=查询直接投影）
        var findings = await host.Consistency.CheckAllAsync(Ct);
        var hit = Assert.Single(findings, f => f.RuleId == "R08" && f.Level == FindingLevel.Error);
        Assert.Equal(entryId, hit.EntryId);
        Assert.Contains("1024-03-01", hit.Evidence);
        Assert.Contains("1024-01-01", hit.Evidence);

        // 局部检查（单词条路径）同样命中
        var local = await host.Consistency.CheckEntryAsync(entryId, Ct);
        Assert.Contains(local, f => f.RuleId == "R08" && f.Level == FindingLevel.Error);

        // 只读红线（A08 审查项）：重查结果一致且字段值未被改动
        var findings2 = await host.Consistency.CheckAllAsync(Ct);
        Assert.Equal(findings.Count, findings2.Count);
        var detail = await host.Entries.GetDetailAsync(entryId, Ct);
        Assert.Equal("1024-03-01", detail.Fields.First(f => f.FieldKey == "birth_date").ValueText);

        // 修正后重查：R08 Error 消失
        await host.Entries.SaveFieldAsync(entryId, birthId, "1024-01-01", Ct);
        var afterFix = await host.Consistency.CheckAllAsync(Ct);
        Assert.DoesNotContain(afterFix, f => f.RuleId == "R08" && f.Level == FindingLevel.Error);
    }

    /// <summary>模糊日期文本不参与生日>忌日比较（Modules/04 §3.1 模糊值排除口径）。</summary>
    [Fact]
    public async Task FuzzyDateText_ExcludedFromBirthDeathComparison()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "云姑", "", Ct);
        var fields = (await host.Entries.GetDetailAsync(entryId, Ct)).Fields;
        await host.Entries.SaveFieldAsync(entryId, fields.First(f => f.FieldKey == "birth_date").DefinitionId, "三月初七", Ct);
        await host.Entries.SaveFieldAsync(entryId, fields.First(f => f.FieldKey == "death_date").DefinitionId, "1024-01-01", Ct);

        var findings = await host.Consistency.CheckAllAsync(Ct);
        Assert.DoesNotContain(findings, f => f.RuleId == "R08" && f.Level == FindingLevel.Error); // 模糊文本排除
    }

    /// <summary>R01 重名 Info / R02 别名冲突 Warning+Info / R06 必填缺失 Warning / R10(b) EntryRef 悬空 Warning。</summary>
    [Fact]
    public async Task OtherRules_ReportExpectedLevels()
    {
        using var host = new WorldviewTestHost();

        // ---- R01：两个同名词条 → Info（允许并存仅提醒）----
        var e1 = await host.Entries.CreateAsync("Character", "林晚夕", "", Ct);
        var e2 = await host.Entries.CreateAsync("Character", "林晚夕", "", Ct);
        var findings = await host.Consistency.CheckAllAsync(Ct);
        Assert.Contains(findings.Where(f => f.RuleId == "R01"),
            f => f.Level == FindingLevel.Info && f.Evidence.Contains("林晚夕"));

        // ---- R02：e1 登记与自身正名相同的别名 → b) 冗余 Info；别名撞他词条正名 → a) Warning ----
        await host.Entries.AddAliasAsync(e1, "林晚夕", Ct);
        findings = await host.Consistency.CheckAllAsync(Ct);
        var r02 = findings.Where(f => f.RuleId == "R02").ToList();
        Assert.Contains(r02, f => f.Level == FindingLevel.Info && f.Evidence.Contains("正名重复"));      // b) 冗余别名
        Assert.Contains(r02, f => f.Level == FindingLevel.Warning && f.Evidence.Contains("的正名相同")); // a) 撞他词条正名

        // ---- R06：Character 必填字段（外貌/性格）未填 → Warning ----
        Assert.Contains(findings, f => f.RuleId == "R06" && f.Level == FindingLevel.Warning);

        // ---- R10(b)：EntryRef 字段值指向已删除词条 → Warning（无外键保护的真实可失效点，AD-057 条款）----
        var conceptId = await host.Entries.CreateAsync("Concept", "灵潮", "", Ct);
        var targetId = await host.Entries.CreateAsync("Item", "断刀", "", Ct);
        await host.Entries.DeleteAsync(targetId, Ct); // 先建后删：构造悬空引用目标
        var nowIso = DateTime.UtcNow.ToString("O");
        await host.Db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            await conn.ExecuteAsync(
                "INSERT INTO EntryFieldDefinition (entry_type, field_key, label, value_type, options_text, is_archived, sort_order, is_required, created_at, updated_at) " +
                "VALUES ('Concept', 'origin_ref', '来源词条', 'EntryRef', '', 0, 99, 0, @now, @now)",
                new { now = nowIso }, tx);
            var defId = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);
            await conn.ExecuteAsync(
                "INSERT INTO EntryFieldValue (entry_id, field_id, value_text, created_at, updated_at) " +
                "VALUES (@conceptId, @defId, @targetId, @now, @now)", // 指向已删除词条
                new { conceptId, defId, targetId, now = nowIso }, tx);
            tx.Commit();
        });

        findings = await host.Consistency.CheckAllAsync(Ct);
        var r10b = findings.Where(f => f.RuleId == "R10" && f.Level == FindingLevel.Warning).ToList();
        Assert.Contains(r10b, f => f.EntryId == conceptId && f.Evidence.Contains("失效"));

        _ = e1;
        _ = e2;
    }
}
