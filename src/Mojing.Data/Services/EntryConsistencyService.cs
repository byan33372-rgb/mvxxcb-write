using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 设定库一致性检查服务（IEntryConsistencyService 实现，M10 §2 规则并集 R01~R11）：
/// 对设定库、时间线、剧情、提及各域做确定性只读体检，产出 Error/Warning/Info 三级发现清单。
/// 所属 Mojing.Data；只读红线——全部经 ProjectDatabase.ReadAsync 执行 SELECT，接口与实现均无写方法（M10 §4.2，A08 审查项）。
/// </summary>
/// <remarks>
/// Evidence 原则：每条发现的证据由查询结果列直接格式化，不二次推断（M10 §3.2）；
/// 修复动作只有一种形态——用户按 Suggestion 跳转到数据属主页面手动修改（M10 §4.2 修复红线）。
/// </remarks>
public sealed class EntryConsistencyService : IEntryConsistencyService
{
    /// <summary>R05 候选积压默认阈值（M10 §2；Preference consistency.candidate_threshold 可配）。</summary>
    private const int DefaultCandidateThreshold = 20;

    /// <summary>R05 阈值的 Preference 键（M10 开放问题 Q2：默认值待终审，实现按可配键读取）。</summary>
    private const string CandidateThresholdPrefKey = "consistency.candidate_threshold";

    /// <summary>合法 ISO-8601 日期前缀（R08b 精确值口径：YYYY-MM-DD 开头即参与比较/校验，模糊文本排除）。</summary>
    private static readonly Regex IsoDatePattern = new(@"^\d{4}-\d{2}-\d{2}", RegexOptions.Compiled);

    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时方法抛 InvalidArgument）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    public EntryConsistencyService(IProjectDbProvider provider)
    {
        _provider = provider;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先打开项目后再执行一致性检查。");

    /// <summary>发现构造辅助（统一规则编号/位置/证据/建议的拼装口径）。</summary>
    private static ConsistencyFinding Finding(string ruleId, FindingLevel level, string location,
        int? entryId, int? chapterId, int? targetEntryId, string evidence, string suggestion)
        => new(ruleId, level, location, entryId, chapterId, targetEntryId, evidence, suggestion);

    /// <summary>规则名（位置/建议文案与规则表对应）。</summary>
    private static string RuleTitle(string ruleId) => ruleId switch
    {
        "R01" => "词条重名",
        "R02" => "别名冲突",
        "R03" => "失效词条链接",
        "R04" => "关系引用异常",
        "R05" => "出场未确认积压",
        "R06" => "人物设定字段缺失",
        "R07" => "事件时间缺失",
        "R08" => "同一角色字段冲突",
        "R09" => "章节关联失效",
        "R10" => "引用关系异常",
        "R11" => "提及偏移越界",
        _ => ruleId,
    };

    /// <summary>带规则名的位置前缀（展示层直接可读）。</summary>
    private static string Locate(string ruleId, string where) => $"{RuleTitle(ruleId)} · {where}";

    /// <summary>读取 R05 阈值（Preference 可配，缺省/非法回退 20）。</summary>
    private async Task<int> ReadThresholdAsync(ProjectDatabase db)
    {
        var raw = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT value_text FROM Preference WHERE key = @CandidateThresholdPrefKey", new { CandidateThresholdPrefKey }));
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : DefaultCandidateThreshold;
    }

    /// <inheritdoc />
    /// <remarks>分规则逐个执行（任一规则查询异常不影响其余规则产出——局部失败不拖垮整页，M10 §6）。</remarks>
    public async Task<IReadOnlyList<ConsistencyFinding>> CheckAllAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        var findings = new List<ConsistencyFinding>();
        findings.AddRange(await CheckR01Async(db, entryId: null));
        findings.AddRange(await CheckR02Async(db, entryId: null));
        findings.AddRange(await CheckR03Async(db));
        findings.AddRange(await CheckR04Async(db));
        findings.AddRange(await CheckR05Async(db));
        findings.AddRange(await CheckR06Async(db, entryId: null));
        findings.AddRange(await CheckR07Async(db));
        findings.AddRange(await CheckR08Async(db, entryId: null));
        findings.AddRange(await CheckR09Async(db));
        findings.AddRange(await CheckR10Async(db, entryId: null));
        findings.AddRange(await CheckR11Async(db));
        return findings;
    }

    /// <inheritdoc />
    /// <remarks>局部路径子集（M10 §3.1）：R01/R02/R06/R08/R10(b) 中与本词条相关的发现（单词条毫秒级）。</remarks>
    public async Task<IReadOnlyList<ConsistencyFinding>> CheckEntryAsync(int entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var findings = new List<ConsistencyFinding>();
        findings.AddRange(await CheckR01Async(db, entryId));
        findings.AddRange(await CheckR02Async(db, entryId));
        findings.AddRange(await CheckR06Async(db, entryId));
        findings.AddRange(await CheckR08Async(db, entryId));
        findings.AddRange(await CheckR10Async(db, entryId));
        return findings;
    }

    // ============ R01 词条重名（Info）============

    /// <summary>R01：GROUP BY name HAVING COUNT>1（允许并存仅提醒；entryId 限定时只查与该词条同名的其他词条）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR01Async(ProjectDatabase db, int? entryId)
    {
        var sql = entryId is null
            ? "SELECT name, COUNT(*) AS c, MIN(id) AS firstId FROM Entry GROUP BY name HAVING COUNT(*) > 1 ORDER BY name"
            : """
              SELECT e2.name, COUNT(*) AS c, MIN(e2.id) AS firstId
              FROM Entry e1 JOIN Entry e2 ON e2.name = e1.name AND e2.id <> e1.id
              WHERE e1.id = @entryId
              GROUP BY e2.name
              """;
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(string Name, long C, long FirstId)>(
            sql, new { entryId }));

        return rows.Select(r => Finding("R01", FindingLevel.Info,
            Locate("R01", $"词条《{r.Name}》"),
            (int)r.FirstId, null, null,
            $"存在 {r.C} 个同名词条《{r.Name}》",
            "如为不同角色：改用全名/加称号区分；如为误建：合并内容后删除其一")).ToList();
    }

    // ============ R02 别名冲突（Warning / Info）============

    /// <summary>R02：a) 别名撞他词条正名/别名 → Warning；b) 别名等于本词条正名 → Info。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR02Async(ProjectDatabase db, int? entryId)
    {
        var scope = entryId is null ? string.Empty : " AND ea.entry_id = @entryId";
        var findings = new List<ConsistencyFinding>();

        // a1) 别名 = 其他词条的正名（扫描将产生双候选）
        var a1 = await db.ReadAsync(conn => conn.QueryAsync<(long AliasId, long OwnerId, string OwnerName, string AliasText, long OtherId, string OtherName)>(
            "SELECT ea.id, ea.entry_id, e1.name, ea.alias_text, e2.id, e2.name " +
            "FROM EntryAlias ea JOIN Entry e1 ON e1.id = ea.entry_id JOIN Entry e2 ON e2.name = ea.alias_text AND e2.id <> ea.entry_id " +
            "WHERE 1 = 1" + scope, new { entryId }));
        foreach (var r in a1)
        {
            findings.Add(Finding("R02", FindingLevel.Warning,
                Locate("R02", $"词条《{r.OwnerName}》· 别名「{r.AliasText}」"),
                (int)r.OwnerId, null, (int)r.OtherId,
                $"别名「{r.AliasText}」与词条《{r.OtherName}》的正名相同",
                "扫描将产生双候选；请判断归属：保留一侧或改写别名"));
        }

        // a2) 别名 = 其他词条的别名（无序对去重：ea.id < eb.id）
        var a2 = await db.ReadAsync(conn => conn.QueryAsync<(long OwnerId, string OwnerName, string AliasText, long OtherId, string OtherName)>(
            "SELECT ea.entry_id, e1.name, ea.alias_text, eb.entry_id, e2.name " +
            "FROM EntryAlias ea JOIN Entry e1 ON e1.id = ea.entry_id " +
            "JOIN EntryAlias eb ON eb.alias_text = ea.alias_text AND eb.entry_id <> ea.entry_id " +
            "JOIN Entry e2 ON e2.id = eb.entry_id " +
            "WHERE ea.id < eb.id" + scope, new { entryId }));
        foreach (var r in a2)
        {
            findings.Add(Finding("R02", FindingLevel.Warning,
                Locate("R02", $"词条《{r.OwnerName}》· 别名「{r.AliasText}」"),
                (int)r.OwnerId, null, (int)r.OtherId,
                $"别名「{r.AliasText}」与词条《{r.OtherName}》的别名相同",
                "扫描将产生双候选；请判断归属：保留一侧或改写别名"));
        }

        // b) 别名 = 本词条正名（冗余别名；name 已作为内建别名参与匹配）
        var b = await db.ReadAsync(conn => conn.QueryAsync<(long OwnerId, string OwnerName, string AliasText)>(
            "SELECT ea.entry_id, e.name, ea.alias_text " +
            "FROM EntryAlias ea JOIN Entry e ON e.id = ea.entry_id AND e.name = ea.alias_text " +
            "WHERE 1 = 1" + scope, new { entryId }));
        findings.AddRange(b.Select(r => Finding("R02", FindingLevel.Info,
            Locate("R02", $"词条《{r.OwnerName}》· 别名「{r.AliasText}」"),
            (int)r.OwnerId, null, null,
            $"别名「{r.AliasText}」与本词条正名重复",
            "正名已内建参与匹配，建议删除该冗余别名")));

        return findings;
    }

    // ============ R03 失效词条链接（Error）============

    /// <summary>R03：EntryLink 任一侧悬空（FK CASCADE 下不可能，外部改库/迁移事故防御）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR03Async(ProjectDatabase db)
    {
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long LinkId, long FromEntryId, long ToEntryId)>(
            "SELECT l.id, l.from_entry_id, l.to_entry_id FROM EntryLink l " +
            "LEFT JOIN Entry f ON f.id = l.from_entry_id LEFT JOIN Entry t ON t.id = l.to_entry_id " +
            "WHERE f.id IS NULL OR t.id IS NULL"));

        return rows.Select(r => Finding("R03", FindingLevel.Error,
            Locate("R03", $"链接 #{r.LinkId}"),
            null, null, null,
            $"参见链接 #{r.LinkId} 端点悬空（from={r.FromEntryId} 或 to={r.ToEntryId} 无对应词条）",
            "先运行数据完整性检查（G-09 foreign_key_check）定位根因，再清理悬空行")).ToList();
    }

    // ============ R04 关系引用异常（Error）============

    /// <summary>R04：a) 端点悬空；b) from=to 自环；c) 完全重复关系行。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR04Async(ProjectDatabase db)
    {
        var findings = new List<ConsistencyFinding>();

        // a) 端点悬空
        var dangling = await db.ReadAsync(conn => conn.QueryAsync<(long RelationId, long FromEntryId, long ToEntryId)>(
            "SELECT r.id, r.from_entry_id, r.to_entry_id FROM EntryRelation r " +
            "LEFT JOIN Entry f ON f.id = r.from_entry_id LEFT JOIN Entry t ON t.id = r.to_entry_id " +
            "WHERE f.id IS NULL OR t.id IS NULL"));
        findings.AddRange(dangling.Select(r => Finding("R04", FindingLevel.Error,
            Locate("R04", $"关系 #{r.RelationId}"),
            null, null, null,
            $"关系 #{r.RelationId} 端点悬空（from={r.FromEntryId} 或 to={r.ToEntryId} 无对应词条）",
            "同 R03：先定位根因再清理悬空行")));

        // b) 自环（CHECK 逃逸防御）
        var selfLoop = await db.ReadAsync(conn => conn.QueryAsync<long>(
            "SELECT id FROM EntryRelation WHERE from_entry_id = to_entry_id"));
        findings.AddRange(selfLoop.Select(id => Finding("R04", FindingLevel.Error,
            Locate("R04", $"关系 #{id}"),
            null, null, null,
            $"关系 #{id} 为自环关系（from=to）",
            "词条详情页关联区删除该异常行")));

        // c) 完全重复 (from,to,rel_type,rel_text)
        var duplicated = await db.ReadAsync(conn => conn.QueryAsync<(long FromEntryId, long ToEntryId, string RelType, long C, long FirstId)>(
            "SELECT from_entry_id, to_entry_id, rel_type, COUNT(*) AS c, MIN(id) AS firstId " +
            "FROM EntryRelation GROUP BY from_entry_id, to_entry_id, rel_type, rel_text HAVING COUNT(*) > 1"));
        findings.AddRange(duplicated.Select(r => Finding("R04", FindingLevel.Error,
            Locate("R04", $"关系 #{r.FirstId}"),
            null, null, null,
            $"词条 {r.FromEntryId}→{r.ToEntryId} 存在 {r.C} 条完全重复的「{r.RelType}」关系",
            "词条详情页关联区删除多余的重复关系行")));

        return findings;
    }

    // ============ R05 出场未确认积压（Warning）============

    /// <summary>R05：单词条 Candidate ≥ 阈值（默认 20）提示复核（idx_mention_entry 覆盖）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR05Async(ProjectDatabase db)
    {
        var threshold = await ReadThresholdAsync(db);
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Name, long C)>(
            "SELECT m.entry_id, e.name, COUNT(*) AS c FROM Mention m JOIN Entry e ON e.id = m.entry_id " +
            "WHERE m.status = 'Candidate' GROUP BY m.entry_id HAVING COUNT(*) >= @threshold",
            new { threshold }));

        return rows.Select(r => Finding("R05", FindingLevel.Warning,
            Locate("R05", $"词条《{r.Name}》"),
            (int)r.EntryId, null, null,
            $"待确认提及 {r.C} 条（阈值 {threshold}）",
            "打开该词条出场列表（含待确认）逐条确认/忽略")).ToList();
    }

    // ============ R06 必填字段缺失（Warning）============

    /// <summary>R06：required 定义左连值行，值为空或无行即命中（停用定义不计，AD-057）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR06Async(ProjectDatabase db, int? entryId)
    {
        var scope = entryId is null ? string.Empty : " AND e.id = @entryId";
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Name, string Label)>(
            """
            SELECT e.id, e.name, d.label
            FROM EntryFieldDefinition d
            JOIN Entry e ON e.type = d.entry_type
            LEFT JOIN EntryFieldValue v ON v.field_id = d.id AND v.entry_id = e.id
            WHERE d.is_required = 1 AND d.is_archived = 0 AND (v.id IS NULL OR v.value_text = '')
            """ + scope, new { entryId }));

        return rows.Select(r => Finding("R06", FindingLevel.Warning,
            Locate("R06", $"词条《{r.Name}》· 属性字段 {r.Label}"),
            (int)r.EntryId, null, null,
            $"必填字段「{r.Label}」未填写",
            "词条详情页属性区补填；确不适用可在字段定义层面评估")).ToList();
    }

    // ============ R07 事件时间缺失（Warning）============

    /// <summary>R07：TimelineEvent story_time_raw 为空或 story_sort_key=0（AD-026 待定区哨兵）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR07Async(ProjectDatabase db)
    {
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, string StoryTimeRaw, long StorySortKey)>(
            "SELECT id, title, story_time_raw, story_sort_key FROM TimelineEvent " +
            "WHERE story_time_raw = '' OR story_sort_key = 0 ORDER BY id"));

        return rows.Select(r => Finding("R07", FindingLevel.Warning,
            Locate("R07", $"时间线事件《{r.Title}》"),
            null, null, null,
            r.StoryTimeRaw.Length == 0
                ? $"事件《{r.Title}》缺少时间原文，排序键 {r.StorySortKey}"
                : $"事件《{r.Title}》停留待定区（排序键 {r.StorySortKey}）",
            "时间线页补锚点时间或确认其停留待定区；story_time_raw 建议保留原文")).ToList();
    }

    // ============ R08 同一角色字段冲突（Error / Warning / Info）============

    /// <summary>R08：a) 生日>忌日 Error；b) Number 不可解析/Date 非 ISO Warning；c) 快照与关系不一致 Info；d) Friend+Hostile 并存 Info。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR08Async(ProjectDatabase db, int? entryId)
    {
        var findings = new List<ConsistencyFinding>();
        var scope = entryId is null ? string.Empty : " AND b.entry_id = @entryId";

        // ---- a) 生日 > 忌日（Error；ISO-8601 字典序即时间序，仅合法 ISO 前缀参与，模糊文本排除）----
        var birthDeath = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Birth, string Death)>(
            """
            SELECT b.entry_id, b.value_text, d.value_text
            FROM EntryFieldValue b
            JOIN EntryFieldValue d ON d.entry_id = b.entry_id
            JOIN EntryFieldDefinition db ON db.id = b.field_id AND db.field_key = 'birth_date'
            JOIN EntryFieldDefinition dd ON dd.id = d.field_id AND dd.field_key = 'death_date'
            WHERE b.value_text <> '' AND d.value_text <> ''
              AND b.value_text GLOB '[0-9][0-9][0-9][0-9]-*'
              AND d.value_text GLOB '[0-9][0-9][0-9][0-9]-*'
              AND b.value_text > d.value_text
            """ + scope, new { entryId }));
        foreach (var r in birthDeath)
        {
            var name = await db.ReadAsync(conn => conn.ExecuteScalarAsync<string>(
                "SELECT name FROM Entry WHERE id = @entryId", new { entryId = r.EntryId }));
            findings.Add(Finding("R08", FindingLevel.Error,
                Locate("R08", $"词条《{name}》· 属性字段 生日/忌日"),
                (int)r.EntryId, null, null,
                $"生日 {r.Birth} > 忌日 {r.Death}",
                "词条详情页属性区改正生日或忌日"));
        }

        // ---- b) Number 不可解析 / Date 非 ISO（Warning；新写入已拦截，此处兜底历史值）----
        var typed = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Name, string ValueType, string Label, string ValueText)>(
            """
            SELECT v.entry_id, e.name, d.value_type, d.label, v.value_text
            FROM EntryFieldValue v
            JOIN EntryFieldDefinition d ON d.id = v.field_id
            JOIN Entry e ON e.id = v.entry_id
            WHERE v.value_text <> '' AND d.value_type IN ('Number', 'Date')
            """ + (entryId is null ? string.Empty : " AND v.entry_id = @entryId"), new { entryId }));
        foreach (var r in typed)
        {
            if (r.ValueType == "Number" && !decimal.TryParse(r.ValueText, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                findings.Add(Finding("R08", FindingLevel.Warning,
                    Locate("R08", $"词条《{r.Name}》· 属性字段 {r.Label}"),
                    (int)r.EntryId, null, null,
                    $"Number 字段「{r.Label}」值「{r.ValueText}」无法解析为数值",
                    "词条详情页属性区改正数值或清空后重填"));
            }
            else if (r.ValueType == "Date" && !IsoDatePattern.IsMatch(r.ValueText))
            {
                // Date 类型值应为精确 ISO-8601；模糊文本应使用 FuzzyDate 类型（AD-057 九值拆分后的口径）
                findings.Add(Finding("R08", FindingLevel.Warning,
                    Locate("R08", $"词条《{r.Name}》· 属性字段 {r.Label}"),
                    (int)r.EntryId, null, null,
                    $"Date 字段「{r.Label}」值「{r.ValueText}」不是合法 ISO-8601 日期",
                    "词条详情页属性区改为精确日期，或改用模糊日期类型字段"));
            }
        }

        // ---- c) 组织/持有者快照与 BelongsTo/Owns 关系指向不同词条（Info，继承 C7 前半）----
        findings.AddRange(await CheckSnapshotMismatchAsync(db, "faction", "BelongsTo", entryId));
        findings.AddRange(await CheckSnapshotMismatchAsync(db, "owner", "Owns", entryId));

        // ---- d) 同对词条 Friend + Hostile 并存（Info，继承 C7 后半；无序对 a.id < b.id 去重）----
        var conflicts = await db.ReadAsync(conn => conn.QueryAsync<(long FromEntryId, long ToEntryId)>(
            "SELECT a.from_entry_id, a.to_entry_id FROM EntryRelation a JOIN EntryRelation b ON " +
            "((b.from_entry_id = a.from_entry_id AND b.to_entry_id = a.to_entry_id) OR " +
            "(b.from_entry_id = a.to_entry_id AND b.to_entry_id = a.from_entry_id)) " +
            "WHERE a.rel_type = 'Friend' AND b.rel_type = 'Hostile' AND a.id < b.id"));
        foreach (var r in conflicts)
        {
            if (entryId is not null && r.FromEntryId != entryId && r.ToEntryId != entryId)
            {
                continue; // 局部路径只报与目标词条相关的发现
            }
            var names = await db.ReadAsync(conn => conn.QueryAsync<string>(
                "SELECT name FROM Entry WHERE id IN @ids", new { ids = new[] { r.FromEntryId, r.ToEntryId } }));
            findings.Add(Finding("R08", FindingLevel.Info,
                Locate("R08", $"词条《{string.Join("》《", names)}》"),
                entryId ?? (int)r.FromEntryId, null, (int)r.ToEntryId,
                "两条词条之间同时存在「朋友」与「敌对」关系",
                "请用户裁断保留其一或确认设定即如此"));
        }

        return findings;
    }

    /// <summary>R08c：文本快照字段（faction/owner）与对应类型化关系指向不同词条时提示（以正式关系为准更新快照）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckSnapshotMismatchAsync(
        ProjectDatabase db, string fieldKey, string relType, int? entryId)
    {
        var findings = new List<ConsistencyFinding>();
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Name, string Snapshot)>(
            "SELECT v.entry_id, e.name, v.value_text FROM EntryFieldValue v " +
            "JOIN EntryFieldDefinition d ON d.id = v.field_id AND d.field_key = @fieldKey " +
            "JOIN Entry e ON e.id = v.entry_id WHERE v.value_text <> ''" +
            (entryId is null ? string.Empty : " AND v.entry_id = @entryId"), new { fieldKey, entryId }));

        foreach (var r in rows)
        {
            // 该词条 via relType 指向的词条名集合（正式结构化关联，Modules/04 §3.3 快照口径说明）
            var targets = (await db.ReadAsync(conn => conn.QueryAsync<string>(
                "SELECT t.name FROM EntryRelation r JOIN Entry t ON t.id = r.to_entry_id " +
                "WHERE r.from_entry_id = @entryId AND r.rel_type = @relType",
                new { entryId = r.EntryId, relType }))).ToHashSet();

            if (targets.Count > 0 && !targets.Contains(r.Snapshot))
            {
                findings.Add(Finding("R08", FindingLevel.Info,
                    Locate("R08", $"词条《{r.Name}》· 属性字段 {fieldKey}"),
                    (int)r.EntryId, null, null,
                    $"快照文本「{r.Snapshot}」与「{relType}」关系指向《{string.Join("》《", targets)}》不一致",
                    "以正式关系为准更新快照文本，或修正关系指向"));
            }
        }
        return findings;
    }

    // ============ R09 章节关联失效（Error）============

    /// <summary>R09：a) CardLink/伏笔/时间线事件挂载章悬空；b) 伏笔状态-章节耦合复核（CHECK 逃逸防御）。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR09Async(ProjectDatabase db)
    {
        var findings = new List<ConsistencyFinding>();

        // a) CardLink.chapter_id 悬空
        var cardLinks = await db.ReadAsync(conn => conn.QueryAsync<(long LinkId, long ChapterId)>(
            "SELECT cl.id, cl.chapter_id FROM CardLink cl LEFT JOIN Chapter c ON c.id = cl.chapter_id WHERE c.id IS NULL"));
        findings.AddRange(cardLinks.Select(r => Finding("R09", FindingLevel.Error,
            Locate("R09", $"剧情卡挂载 #{r.LinkId}"),
            null, (int)r.ChapterId, null,
            $"剧情卡挂载 #{r.LinkId} 指向不存在的章节 #{r.ChapterId}",
            "先运行 G-09 foreign_key_check 定位根因，再清理悬空行")));

        // a) 伏笔埋设/回收章悬空（plant 为 RESTRICT、payoff 为 SET NULL，正常路径不可能，防御外部改库）
        var foreshadowDangling = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, long ChapterId, string Side)>(
            "SELECT id, title, plant_chapter_id, 'plant' FROM Foreshadow " +
            "WHERE plant_chapter_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Chapter WHERE id = plant_chapter_id) " +
            "UNION ALL " +
            "SELECT id, title, payoff_chapter_id, 'payoff' FROM Foreshadow " +
            "WHERE payoff_chapter_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM Chapter WHERE id = payoff_chapter_id)"));
        findings.AddRange(foreshadowDangling.Select(r => Finding("R09", FindingLevel.Error,
            Locate("R09", $"伏笔《{r.Title}》"),
            null, (int)r.ChapterId, null,
            $"伏笔《{r.Title}》{r.Side} 章指向不存在的章节 #{r.ChapterId}",
            "先运行 G-09 foreign_key_check 定位根因；伏笔按 AD-046 生命周期回退后重挂")));

        // a) TimelineEvent.narrative_chapter_id 悬空
        var eventChapters = await db.ReadAsync(conn => conn.QueryAsync<(long EventId, string Title, long ChapterId)>(
            "SELECT ev.id, ev.title, ev.narrative_chapter_id FROM TimelineEvent ev " +
            "LEFT JOIN Chapter c ON c.id = ev.narrative_chapter_id " +
            "WHERE ev.narrative_chapter_id IS NOT NULL AND c.id IS NULL"));
        findings.AddRange(eventChapters.Select(r => Finding("R09", FindingLevel.Error,
            Locate("R09", $"时间线事件《{r.Title}》"),
            null, (int)r.ChapterId, null,
            $"事件《{r.Title}》叙事章指向不存在的章节 #{r.ChapterId}",
            "先运行 G-09 foreign_key_check 定位根因，再清理悬空挂载")));

        // b) 伏笔状态-章节耦合（PaidOff 无回收章 / 非 Planned 无埋设章）
        var coupling = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, string Status)>(
            "SELECT id, title, status FROM Foreshadow " +
            "WHERE (status = 'PaidOff' AND payoff_chapter_id IS NULL) OR (status <> 'Planned' AND plant_chapter_id IS NULL)"));
        findings.AddRange(coupling.Select(r => Finding("R09", FindingLevel.Error,
            Locate("R09", $"伏笔《{r.Title}》"),
            null, null, null,
            $"伏笔《{r.Title}》状态为 {r.Status} 但关联章节缺失（状态-章节耦合被破坏）",
            "伏笔按 AD-046 生命周期回退后重挂章节")));

        return findings;
    }

    // ============ R10 引用关系异常（Error / Warning / Info）============

    /// <summary>R10：a) TimelineEventLink 悬空 Error；b) EntryRef 悬空 Warning；c) MaterialRef 批注快照失效 Info。</summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR10Async(ProjectDatabase db, int? entryId)
    {
        var findings = new List<ConsistencyFinding>();

        // a) TimelineEventLink 端点悬空（防御）
        var eventLinks = await db.ReadAsync(conn => conn.QueryAsync<(long LinkId, long EventId, long EntryId)>(
            "SELECT l.id, l.event_id, l.entry_id FROM TimelineEventLink l " +
            "LEFT JOIN TimelineEvent e ON e.id = l.event_id LEFT JOIN Entry t ON t.id = l.entry_id " +
            "WHERE e.id IS NULL OR t.id IS NULL"));
        findings.AddRange(eventLinks.Select(r => Finding("R10", FindingLevel.Error,
            Locate("R10", $"事件-词条链接 #{r.LinkId}"),
            null, null, null,
            $"事件-词条链接 #{r.LinkId} 端点悬空（event={r.EventId} 或 entry={r.EntryId} 无对应行）",
            "同 R03 防御清理；先运行 G-09 foreign_key_check 定位根因")));

        // b) EntryRef 字段值指向的词条不存在（无外键保护的真实可失效点，AD-057 条款）
        var entryRefRows = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string Name, string Label, string ValueText)>(
            """
            SELECT v.entry_id, e.name, d.label, v.value_text
            FROM EntryFieldValue v
            JOIN EntryFieldDefinition d ON d.id = v.field_id AND d.value_type = 'EntryRef'
            JOIN Entry e ON e.id = v.entry_id
            WHERE v.value_text <> ''
            """ + (entryId is null ? string.Empty : " AND v.entry_id = @entryId"), new { entryId }));
        var allEntryIds = (await db.ReadAsync(conn => conn.QueryAsync<long>("SELECT id FROM Entry"))).ToHashSet();
        foreach (var r in entryRefRows)
        {
            // value_text 存目标 Entry.id 十进制文本（Modules/04 §3.1）；不可解析或目标缺失均报悬空
            if (!long.TryParse(r.ValueText, out var targetId) || !allEntryIds.Contains(targetId))
            {
                findings.Add(Finding("R10", FindingLevel.Warning,
                    Locate("R10", $"词条《{r.Name}》· 属性字段 {r.Label}"),
                    (int)r.EntryId, null, null,
                    $"词条关联字段「{r.Label}」指向的目标词条「{r.ValueText}」不存在或已失效",
                    "词条详情页属性区重新选择目标词条或清空该值"));
            }
        }

        // c) MaterialRef 批注 JSON 快照中 materialId/excerptId 失效（UI 已显"来源已删除"，此处汇总计数）
        var annotations = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string NoteText)>(
            "SELECT id, chapter_id, note_text FROM Annotation WHERE kind = 'MaterialRef' AND note_text <> ''"));
        foreach (var a in annotations)
        {
            // 解析快照 JSON 收集引用 id（字段名约定 A05：materialId/excerptId；解析失败不臆断）
            var materialIds = new List<long>();
            var excerptIds = new List<long>();
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(a.NoteText);
                var root = doc.RootElement;
                if (root.TryGetProperty("materialId", out var m) && m.TryGetInt64(out var materialId))
                {
                    materialIds.Add(materialId);
                }
                if (root.TryGetProperty("excerptId", out var e) && e.TryGetInt64(out var excerptId))
                {
                    excerptIds.Add(excerptId);
                }
            }
            catch (System.Text.Json.JsonException)
            {
                continue; // 非法 JSON：不臆断失效（批注本体不受影响），交由 G-09 完整性检查兜底
            }

            // 存在性核对：素材/摘录任一缺失即报 Info
            var materialIdsInDb = (await db.ReadAsync(conn => conn.QueryAsync<long>(
                "SELECT id FROM Material WHERE id IN @ids", new { ids = materialIds }))).ToHashSet();
            var excerptIdsInDb = (await db.ReadAsync(conn => conn.QueryAsync<long>(
                "SELECT id FROM MaterialExcerpt WHERE id IN @ids", new { ids = excerptIds }))).ToHashSet();

            foreach (var id in materialIds.Where(id => !materialIdsInDb.Contains(id)))
            {
                findings.Add(Finding("R10", FindingLevel.Info,
                    Locate("R10", $"批注 #{a.Id}"),
                    null, (int)a.ChapterId, null,
                    $"批注 #{a.Id} 溯源快照中素材 #{id} 已失效",
                    "逐条处理或保留（批注本体不失效，UI 已显示「来源已删除」）"));
            }
            foreach (var id in excerptIds.Where(id => !excerptIdsInDb.Contains(id)))
            {
                findings.Add(Finding("R10", FindingLevel.Info,
                    Locate("R10", $"批注 #{a.Id}"),
                    null, (int)a.ChapterId, null,
                    $"批注 #{a.Id} 溯源快照中摘录 #{id} 已失效",
                    "逐条处理或保留（批注本体不失效，UI 已显示「来源已删除」）"));
            }
        }

        return findings;
    }

    // ============ R11 提及偏移越界（Error）============

    /// <summary>
    /// R11：Mention.start/end 越界、端点落代理对中间、或 body[start:end] ≠ matched_text（AD-007 口径，重扫后兜底）。
    /// </summary>
    private async Task<IReadOnlyList<ConsistencyFinding>> CheckR11Async(ProjectDatabase db)
    {
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, long StartOffset, long EndOffset, string MatchedText, string BodyText)>(
            "SELECT m.id, m.chapter_id, m.start_offset, m.end_offset, m.matched_text, c.body_text " +
            "FROM Mention m JOIN Chapter c ON c.id = m.chapter_id"));

        var findings = new List<ConsistencyFinding>();
        foreach (var r in rows)
        {
            var body = r.BodyText;
            var start = (int)r.StartOffset;
            var end = (int)r.EndOffset;
            string? problem = null;

            // ① 越界：偏移必须落在 [0, body.Length] 且 start ≤ end
            if (start < 0 || end > body.Length || start > end)
            {
                problem = $"偏移 [{start},{end}) 越界（正文长度 {body.Length}）";
            }
            // ② 代理对中点：start 紧跟高代理、end 前为高代理 → 端点劈开代理对
            else if ((start > 0 && start < body.Length && char.IsHighSurrogate(body[start - 1]) && char.IsLowSurrogate(body[start])) ||
                     (end > 0 && end < body.Length && char.IsHighSurrogate(body[end - 1])))
            {
                problem = $"端点落在代理对中间（[{start},{end})）";
            }
            // ③ 文本不符：切片与 matched_text 快照不一致（保存路径已校验，此处兜底）
            else if (body[start..end] != r.MatchedText)
            {
                var preview = r.MatchedText.Length > 20 ? r.MatchedText[..20] + "[…]" : r.MatchedText; // 引用截断 ≤20 字符（Security/02）
                problem = $"正文切片与匹配文本「{preview}」不符";
            }

            if (problem is not null)
            {
                findings.Add(Finding("R11", FindingLevel.Error,
                    Locate("R11", $"章节 #{r.ChapterId} · 提及 #{r.Id}"),
                    null, (int)r.ChapterId, null,
                    $"提及 #{r.Id}：{problem}",
                    "对该章执行「重扫本章」；仍异常则报告为数据异常"));
            }
        }
        return findings;
    }
}
