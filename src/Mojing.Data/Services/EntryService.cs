using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories;

namespace Mojing.Data.Services;

/// <summary>
/// 设定库词条服务（IEntryService 实现，Modules/04）：词条 CRUD、别名、属性字段（模板表驱动 AD-035）、
/// 类型化语义关系（双向一致性 M0 §5）、弱引用参见、图片集（经 IAssetService）、收藏与出场查询的统一入口。
/// 所属 Mojing.Data；写操作统一经 ProjectDatabase.WriteAsync + BeginImmediate 收口，提交后广播 EntriesChangedMessage。
/// </summary>
/// <remarks>
/// 红线：①Create 按类型幂等补齐预置字段定义并批量插 EntryFieldValue 空值行（Modules/04 §3.3 六类模板）；
/// ②entry_fts 随 Entry 增删改同事务同步（Modules/04 §10）；③删除=单事务 DELETE Entry（DB 级联）+影响面返回；
/// ④关系增删走同向+反向去重；⑤重命名不回改 Mention.matched_text（Modules/04 §9.4）。
/// </remarks>
public sealed class EntryService : IEntryService
{
    /// <summary>搜索结果上限（Modules/04 §10 分页规模的 v1 上界；虚拟化列表由 UI 承担）。</summary>
    private const int MaxSearchResults = 200;

    /// <summary>出场片段的上下文半径（命中前后各 30 字，Modules/04 §8.1）。</summary>
    private const int AppearanceContextRadius = 30;

    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时方法抛 InvalidArgument）
    private readonly IOperationLogService _opLog;  // 操作日志（创建/删除审计）
    private readonly IAssetService _assets;        // 资源服务（图片导入/引用计数唯一写入口）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="assets">资源服务（图片导入经其完成，引用计数口径唯一）。</param>
    public EntryService(IProjectDbProvider provider, IOperationLogService opLog, IAssetService assets)
    {
        _provider = provider;
        _opLog = opLog;
        _assets = assets;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>词条行查询列集（SQL 别名与元组属性对齐；favorite 以 long 承接，转 DTO 时归一为布尔）。</summary>
    private const string EntryColumns =
        "id AS Id, type AS Type, name AS Name, summary AS Summary, favorite AS Favorite, created_at AS CreatedAt, updated_at AS UpdatedAt";

    // ============ 六类预置字段模板（Modules/04 §3.3 权威清单；value_type 用九值 CHECK 内取值）============

    /// <summary>单条预置字段定义（entryType/fieldKey/label/valueType/sortOrder/isRequired）。</summary>
    private sealed record PresetField(string EntryType, string FieldKey, string Label, string ValueType, int SortOrder, bool IsRequired);

    /// <summary>六类预置模板（顺序即 sort_order；所属组织/持有者/参与者保持文本快照，正式关联走 EntryRelation）。</summary>
    private static readonly PresetField[] PresetFields =
    [
        // 人物（Modules/04 §3.3 Character 行）
        new("Character", "appearance", "外貌", "MultiText", 1, true),
        new("Character", "personality", "性格", "MultiText", 2, true),
        new("Character", "birth_date", "生日", "Date", 3, false),
        new("Character", "death_date", "忌日", "Date", 4, false),
        new("Character", "title", "称号", "Text", 5, false),
        new("Character", "faction", "所属组织", "Text", 6, false),
        new("Character", "motive", "目标动机", "MultiText", 7, false),
        // 地点
        new("Location", "description", "描述", "MultiText", 1, true),
        new("Location", "region", "地理归属", "Text", 2, false),
        new("Location", "atmosphere", "氛围", "MultiText", 3, false),
        // 组织
        new("Organization", "nature", "性质", "Text", 1, true),
        new("Organization", "base", "驻地", "Text", 2, false),
        new("Organization", "leader", "首领", "Text", 3, false),
        new("Organization", "stance", "立场", "Text", 4, false),
        // 物品
        new("Item", "category", "类别", "Text", 1, true),
        new("Item", "look", "外观", "MultiText", 2, false),
        new("Item", "owner", "持有者", "Text", 3, false),
        new("Item", "origin", "来历", "MultiText", 4, false),
        new("Item", "whereabouts", "当前下落", "MultiText", 5, false),
        // 事件
        new("Event", "cause", "起因", "MultiText", 1, false),
        new("Event", "process", "经过", "MultiText", 2, true),
        new("Event", "result", "结果", "MultiText", 3, false),
        new("Event", "participants", "参与者", "Text", 4, false),
        new("Event", "occur_time", "发生时间", "Date", 5, false),
        // 概念
        new("Concept", "definition", "定义", "MultiText", 1, true),
        new("Concept", "rules", "规则要点", "MultiText", 2, false),
        new("Concept", "cost", "代价", "MultiText", 3, false),
        new("Concept", "first_appear", "首次出现章", "Text", 4, false),
    ];

    /// <summary>
    /// 幂等补齐预置字段定义（INSERT OR IGNORE 依赖 UNIQUE(entry_type, field_key)；迁移未带数据钩子，由服务在创建词条前补齐）。
    /// </summary>
    private static async Task EnsurePresetDefinitionsAsync(SqliteConnection conn, SqliteTransaction tx)
    {
        var now = ChapterRepository.UtcNowIso();
        foreach (var f in PresetFields)
        {
            // 幂等插入：已存在的定义（含用户改名/改序后的）一律不动，只补缺失键（Modules/04 §3.3 模板只保证初始集）
            await conn.ExecuteAsync(
                """
                INSERT OR IGNORE INTO EntryFieldDefinition
                    (entry_type, field_key, label, value_type, options_text, is_archived, sort_order, is_required, created_at, updated_at)
                VALUES (@entryType, @fieldKey, @label, @valueType, '', 0, @sortOrder, @isRequired, @now, @now)
                """,
                new { entryType = f.EntryType, fieldKey = f.FieldKey, label = f.Label, valueType = f.ValueType, sortOrder = f.SortOrder, isRequired = f.IsRequired ? 1 : 0, now }, tx);
        }
    }

    /// <summary>词条类型文本归一（六类枚举名；非法值抛 InvalidArgument，与 DB CHECK 双保险）。</summary>
    private static string NormalizeEntryType(string entryType)
        => Enum.TryParse<EntryType>(entryType, ignoreCase: false, out var t)
            ? t.ToString()
            : throw new MojingException(ErrorCode.InvalidArgument, $"未知词条类型「{entryType}」，仅支持人物/地点/组织/物品/事件/概念六类。");

    /// <summary>广播词条变更（AD-066 批量签名：EntryIds 数组 + Kind）。</summary>
    private static void Broadcast(IReadOnlyList<long> entryIds, EntryChangeKind kind)
        => WeakReferenceMessenger.Default.Send(new EntriesChangedMessage(entryIds, kind));

    // ============ 搜索与查找 ============

    /// <inheritdoc />
    /// <remarks>三路合并：entry_fts 全文（trigram，短语匹配）+ 名称 LIKE + 别名 LIKE（Modules/04 §10），name 命中优先排序。</remarks>
    public async Task<IReadOnlyList<EntryDto>> SearchAsync(string keyword, string? entryType, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return Array.Empty<EntryDto>(); // 空关键词返回空集（UI 防抖后空态由列表页处理）
        }

        var kw = keyword.Trim();
        var likeKw = "%" + kw.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%"; // LIKE 通配符转义
        var ftsMatch = "\"" + kw.Replace("\"", "\"\"") + "\"";                                     // fts5 短语查询（引号包裹防语法注入）

        // 三路查询（全只读）：① 名称 LIKE；② fts 短语匹配（<3 字符在 trigram 下自然无命中）；③ 别名 LIKE
        var nameIds = (await db.ReadAsync(conn => conn.QueryAsync<long>(
            "SELECT id FROM Entry WHERE name LIKE @likeKw ESCAPE '\\' ORDER BY name", new { likeKw }))).ToList();
        var ftsIds = (await db.ReadAsync(conn => conn.QueryAsync<long>(
            "SELECT entry_id FROM entry_fts WHERE entry_fts MATCH @ftsMatch ORDER BY rank LIMIT @max", new { ftsMatch, max = MaxSearchResults }))).ToList();
        var aliasIds = (await db.ReadAsync(conn => conn.QueryAsync<long>(
            "SELECT entry_id FROM EntryAlias WHERE alias_text LIKE @likeKw ESCAPE '\\' ORDER BY entry_id", new { likeKw }))).ToList();

        // 合并去重：name 命中 → fts 命中 → 别名命中（相关度排序口径：名称命中优先，Modules/04 §10）
        var orderedIds = new List<long>();
        void AddRange(IEnumerable<long> source)
        {
            foreach (var id in source)
            {
                if (!orderedIds.Contains(id))
                {
                    orderedIds.Add(id);
                }
            }
        }
        AddRange(nameIds);
        AddRange(ftsIds);
        AddRange(aliasIds);

        if (orderedIds.Count == 0)
        {
            return Array.Empty<EntryDto>();
        }
        orderedIds = orderedIds.Take(MaxSearchResults).ToList(); // 合并后截断（防超限）

        // 回读词条行并按合并序输出；类型过滤在内存中执行（别名命中可能跨类型）
        var rows = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Type, string Name, string Summary, long Favorite, string CreatedAt, string UpdatedAt)>(
            $"SELECT {EntryColumns} FROM Entry WHERE id IN @orderedIds", new { orderedIds })))
            .ToDictionary(r => r.Id);

        var result = new List<EntryDto>(orderedIds.Count);
        var typeFilter = entryType is null ? null : NormalizeEntryTypeOrNull(entryType); // 非法类型按不过滤处理
        foreach (var id in orderedIds)
        {
            if (!rows.TryGetValue(id, out var r))
            {
                continue; // fts/别名结果与 Entry 行不一致的防御跳过
            }
            if (typeFilter is not null && r.Type != typeFilter)
            {
                continue;
            }
            result.Add(new EntryDto((int)r.Id, r.Type, r.Name, r.Summary, r.Favorite != 0,
                ChapterRepository.ParseUtc(r.CreatedAt), ChapterRepository.ParseUtc(r.UpdatedAt)));
        }
        return result;
    }

    /// <summary>类型过滤参数归一：合法枚举名返回文本，否则返回 null（按不过滤处理，UI 侧已受限）。</summary>
    private static string? NormalizeEntryTypeOrNull(string? entryType)
        => entryType is not null && Enum.TryParse<EntryType>(entryType, ignoreCase: false, out var t) ? t.ToString() : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntryDto>> FindByNameAsync(string name, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (string.IsNullOrWhiteSpace(name))
        {
            return Array.Empty<EntryDto>();
        }

        // 名称精确相等查找（同名候选消歧数据源，Modules/04 §9）；idx_entry_name 覆盖
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Type, string Name, string Summary, long Favorite, string CreatedAt, string UpdatedAt)>(
            $"SELECT {EntryColumns} FROM Entry WHERE name = @name ORDER BY id", new { name }));
        return rows.Select(r => new EntryDto((int)r.Id, r.Type, r.Name, r.Summary, r.Favorite != 0,
            ChapterRepository.ParseUtc(r.CreatedAt), ChapterRepository.ParseUtc(r.UpdatedAt))).ToList();
    }

    // ============ 详情装配 ============

    /// <inheritdoc />
    public async Task<EntryDetailDto> GetDetailAsync(int entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var row = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<(long Id, string Type, string Name, string Summary, string DetailText, long Favorite, string CreatedAt, string UpdatedAt)>(
            "SELECT id, type, name, summary, detail_text, favorite, created_at, updated_at FROM Entry WHERE id = @entryId",
            new { entryId }));
        if (row == default((long, string, string, string, string, long, string, string)))
        {
            throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
        }

        // 并发只读查询：别名 / 字段（定义左连值行，无值行显示空串） / 图片（join 资源行） / 关系 / 链接 / 出场统计
        var aliases = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string AliasText, string CreatedAt)>(
            "SELECT id, alias_text, created_at FROM EntryAlias WHERE entry_id = @entryId ORDER BY alias_text, id",
            new { entryId }))).Select(a => new EntryAliasDto((int)a.Id, a.AliasText, ChapterRepository.ParseUtc(a.CreatedAt))).ToList();

        var type = row.Type;
        var fields = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string FieldKey, string Label, string ValueType,
            string OptionsText, long SortOrder, long IsRequired, long IsArchived, string ValueText)>(
            """
            SELECT d.id, d.field_key, d.label, d.value_type, d.options_text, d.sort_order, d.is_required, d.is_archived,
                   IFNULL(v.value_text, '') AS ValueText
            FROM EntryFieldDefinition d
            LEFT JOIN EntryFieldValue v ON v.field_id = d.id AND v.entry_id = @entryId
            WHERE d.entry_type = @type
            ORDER BY d.sort_order, d.id
            """,
            new { entryId, type })))
            .Select(f => new EntryFieldDto((int)f.Id, f.FieldKey, f.Label, f.ValueType, f.OptionsText,
                (int)f.SortOrder, f.IsRequired != 0, f.IsArchived != 0, f.ValueText))
            .ToList();

        var images = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long EntryId, long AssetId, long SortOrder, string Caption,
            string RelPath, string? ThumbRelPath, long? Width, long? Height)>(
            """
            SELECT i.id, i.entry_id, i.asset_id, i.sort_order, i.caption, a.rel_path, a.thumb_rel_path, a.width, a.height
            FROM EntryImage i JOIN AssetFile a ON a.id = i.asset_id
            WHERE i.entry_id = @entryId
            ORDER BY i.sort_order, i.id
            """,
            new { entryId })))
            .Select(i => new EntryImageDto((int)i.Id, (int)i.EntryId, (int)i.AssetId, (int)i.SortOrder, i.Caption,
                i.RelPath, i.ThumbRelPath, i.Width is null ? null : (int)i.Width, i.Height is null ? null : (int)i.Height))
            .ToList();

        var relations = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long FromEntryId, string FromName,
            long ToEntryId, string ToName, string RelType, string RelText, long Bidirectional)>(
            """
            SELECT r.id, r.from_entry_id, f.name AS FromName, r.to_entry_id, t.name AS ToName, r.rel_type, r.rel_text, r.bidirectional
            FROM EntryRelation r
            JOIN Entry f ON f.id = r.from_entry_id
            JOIN Entry t ON t.id = r.to_entry_id
            WHERE r.from_entry_id = @entryId OR r.to_entry_id = @entryId
            ORDER BY r.id
            """,
            new { entryId }))).ToList();

        var links = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long FromEntryId, string FromName,
            long ToEntryId, string ToName, string Note)>(
            """
            SELECT l.id, l.from_entry_id, f.name AS FromName, l.to_entry_id, t.name AS ToName, l.note
            FROM EntryLink l
            JOIN Entry f ON f.id = l.from_entry_id
            JOIN Entry t ON t.id = l.to_entry_id
            WHERE l.from_entry_id = @entryId OR l.to_entry_id = @entryId
            ORDER BY l.id
            """,
            new { entryId }))).ToList();

        // 出场统计（Modules/04 §8.1 口径：Confirmed 计数 / Candidate 不计数 / 首次出场按卷章序）
        var confirmedCount = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Mention WHERE entry_id = @entryId AND status = 'Confirmed'", new { entryId }));
        var candidateCount = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Mention WHERE entry_id = @entryId AND status = 'Candidate'", new { entryId }));
        var chapterCount = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(DISTINCT chapter_id) FROM Mention WHERE entry_id = @entryId AND status = 'Confirmed'", new { entryId }));
        var firstChapter = await db.ReadAsync(conn => conn.QueryFirstOrDefaultAsync<(long ChapterId, string Title)>(
            """
            SELECT c.id, c.title
            FROM Mention m JOIN Chapter c ON c.id = m.chapter_id
            WHERE m.entry_id = @entryId AND m.status = 'Confirmed'
            ORDER BY c.volume_id IS NULL, c.volume_id, c.sort_order, c.id, m.start_offset, m.id
            LIMIT 1
            """,
            new { entryId }));

        return new EntryDetailDto(
            (int)row.Id, row.Type, row.Name, row.Summary, row.DetailText, row.Favorite != 0,
            ChapterRepository.ParseUtc(row.CreatedAt), ChapterRepository.ParseUtc(row.UpdatedAt),
            aliases, fields, images,
            MergeRelations(relations, entryId),
            links.Select(l => new EntryLinkDto((int)l.Id, (int)l.FromEntryId, l.FromName, (int)l.ToEntryId, l.ToName, l.Note, l.FromEntryId == entryId)).ToList(),
            (int)confirmedCount, (int)candidateCount, (int)chapterCount,
            firstChapter == default((long, string)) ? null : (int)firstChapter.ChapterId,
            firstChapter == default((long, string)) ? null : firstChapter.Title);
    }

    /// <summary>
    /// 关系双向合并展示（M0 §5/M5 §2.1）：对称关系 (A,B,X) 与 (B,A,X) 两行并存时视为同一关系只展示一条（出向优先）；
    /// 单侧入向的对称关系行原样展示（不误删）；非对称关系按 from→to 原样展示并标注是否由查询词条发起。
    /// </summary>
    private static List<EntryRelationDto> MergeRelations(
        IReadOnlyList<(long Id, long FromEntryId, string FromName, long ToEntryId, string ToName, string RelType, string RelText, long Bidirectional)> rows,
        int entryId)
    {
        var result = new List<EntryRelationDto>(rows.Count);
        var seen = new HashSet<long>(); // 同一行不重复输出

        foreach (var r in rows)
        {
            if (!seen.Add(r.Id))
            {
                continue;
            }
            // 对称关系的镜像行去重：本行是入向 (other→entryId) 且存在另一条出向镜像 (entryId→other) 同 rel_type 才跳过
            if (r.Bidirectional != 0 && r.ToEntryId == entryId)
            {
                var mirrorExists = rows.Any(other => other.Id != r.Id
                    && other.FromEntryId == entryId
                    && other.ToEntryId == r.FromEntryId
                    && other.RelType == r.RelType
                    && other.Bidirectional != 0);
                if (mirrorExists)
                {
                    continue; // 镜像行已由出向行呈现（双索引合并去重）
                }
            }
            result.Add(new EntryRelationDto((int)r.Id, (int)r.FromEntryId, r.FromName, (int)r.ToEntryId, r.ToName,
                r.RelType, r.RelText, r.Bidirectional != 0, r.FromEntryId == entryId));
        }
        return result;
    }

    // ============ 创建 / 更新 / 删除 ============

    /// <inheritdoc />
    public async Task<int> CreateAsync(string entryType, string name, string summary, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var type = NormalizeEntryType(entryType);                 // 类型归一（非法值直接拒绝）
        var safeName = (name ?? string.Empty).Trim();             // 名称去首尾空白
        if (safeName.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "词条名不能为空。");
        }
        var safeSummary = summary ?? string.Empty;
        var nowIso = ChapterRepository.UtcNowIso();

        var newId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 词条创建单事务：Entry + 预置字段值 + fts 原子
            try
            {
                await EnsurePresetDefinitionsAsync(conn, tx);      // 幂等补齐该类型预置字段定义（Modules/04 §3.3）

                await conn.ExecuteAsync(
                    "INSERT INTO Entry (type, name, summary, detail_text, favorite, created_at, updated_at) " +
                    "VALUES (@type, @safeName, @safeSummary, '', 0, @nowIso, @nowIso)",
                    new { type, safeName, safeSummary, nowIso }, tx);
                var id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读

                // 按类型批量插入预置字段空值行（value_text 空串；作者可后续增删，Modules/04 §3.3）
                await conn.ExecuteAsync(
                    """
                    INSERT INTO EntryFieldValue (entry_id, field_id, value_text, created_at, updated_at)
                    SELECT @id, d.id, '', @nowIso, @nowIso
                    FROM EntryFieldDefinition d
                    WHERE d.entry_type = @type AND d.is_archived = 0
                    """,
                    new { id, type, nowIso }, tx);

                // entry_fts 同步：新建词条插入索引行（Modules/04 §10 触发点 = Entry 增删改）
                await conn.ExecuteAsync(
                    "INSERT INTO entry_fts (entry_id, name, summary, detail_text) VALUES (@id, @safeName, @safeSummary, '')",
                    new { id, safeName, safeSummary }, tx);

                tx.Commit();
                return id;
            }
            catch (Exception ex) when (ex is not MojingException)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "词条创建失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([newId], EntryChangeKind.Created); // 提交后广播（事务外发送）
        await _opLog.LogAsync(OpCategory.Entry, "Entry", newId, "Create", $"新建{type}词条《{safeName}》", ct);
        return newId;
    }

    /// <inheritdoc />
    public async Task UpdateAsync(int entryId, string? name, string? summary, string? detailText, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 更新单事务：Entry + fts 原子
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, string Name, string Summary, string DetailText)>(
                    "SELECT id, name, summary, detail_text FROM Entry WHERE id = @entryId", new { entryId }, tx);
                if (row == default((long, string, string, string)))
                {
                    throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
                }

                // null 参数=该列不变（部分更新语义）；重命名不触碰 Mention（快照口径，Modules/04 §9.4）
                var newName = name is null ? row.Name : name.Trim();
                if (newName.Length == 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, "词条名不能为空。");
                }
                var newSummary = summary ?? row.Summary;
                var newDetail = detailText ?? row.DetailText;

                await conn.ExecuteAsync(
                    "UPDATE Entry SET name = @newName, summary = @newSummary, detail_text = @newDetail, updated_at = @nowIso WHERE id = @entryId",
                    new { newName, newSummary, newDetail, nowIso, entryId }, tx);

                // entry_fts 同步：先删后插（fts5 非内容表按列值定位不支持 UPDATE，Modules/04 §10）
                await conn.ExecuteAsync("DELETE FROM entry_fts WHERE entry_id = @entryId", new { entryId }, tx);
                await conn.ExecuteAsync(
                    "INSERT INTO entry_fts (entry_id, name, summary, detail_text) VALUES (@entryId, @newName, @newSummary, @newDetail)",
                    new { entryId, newName, newSummary, newDetail }, tx);

                tx.Commit();
            }
            catch (MojingException)
            {
                throw; // 业务异常上抛，事务回滚
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "词条更新失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.Updated);
    }

    /// <inheritdoc />
    /// <remarks>影响面（别名/字段值/关系/链接/提及/图片数）在删除事务内查询，随返回值交 UI 确认弹窗展示（Modules/04 §1）。</remarks>
    public async Task<EntryDeleteImpactDto> DeleteAsync(int entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var impact = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 删除单事务：影响面统计 + 级联删除原子
            try
            {
                var entry = await conn.QuerySingleOrDefaultAsync<(long Id, string Name)>(
                    "SELECT id, name FROM Entry WHERE id = @entryId", new { entryId }, tx);
                if (entry == default((long, string)))
                {
                    throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
                }

                // 影响面统计（删除前查询，UI 二次确认数据源；全部为 COUNT 只读子查询）
                var aliasCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryAlias WHERE entry_id = @entryId", new { entryId }, tx);
                var fieldValueCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryFieldValue WHERE entry_id = @entryId", new { entryId }, tx);
                var relationCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryRelation WHERE from_entry_id = @entryId OR to_entry_id = @entryId", new { entryId }, tx);
                var linkCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryLink WHERE from_entry_id = @entryId OR to_entry_id = @entryId", new { entryId }, tx);
                var mentionCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM Mention WHERE entry_id = @entryId", new { entryId }, tx);
                var imageCount = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryImage WHERE entry_id = @entryId", new { entryId }, tx);

                // 图片引用的资源引用计数随词条删除同步减一（引用计数一致性；ref_count>0 防御 CHECK 负值）
                await conn.ExecuteAsync(
                    "UPDATE AssetFile SET ref_count = ref_count - 1 WHERE ref_count > 0 AND id IN " +
                    "(SELECT asset_id FROM EntryImage WHERE entry_id = @entryId)", new { entryId }, tx);

                await conn.ExecuteAsync("DELETE FROM Entry WHERE id = @entryId", new { entryId }, tx); // DB 级联清理别名/字段值/关系/链接/提及/图片
                await conn.ExecuteAsync("DELETE FROM entry_fts WHERE entry_id = @entryId", new { entryId }, tx); // fts 行同步清除

                tx.Commit();
                return new EntryDeleteImpactDto(entryId, entry.Name, (int)aliasCount, (int)fieldValueCount,
                    (int)relationCount, (int)linkCount, (int)mentionCount, (int)imageCount);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "词条删除失败：数据库未修改，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.Deleted);
        await _opLog.LogAsync(OpCategory.Entry, "Entry", entryId, "Delete",
            $"删除词条《{impact.Name}》（别名 {impact.AliasCount}/关系 {impact.RelationCount}/提及 {impact.MentionCount}/图片 {impact.ImageCount}）", ct);
        return impact;
    }

    // ============ 别名 ============

    /// <inheritdoc />
    public async Task<int> AddAliasAsync(int entryId, string aliasText, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var alias = (aliasText ?? string.Empty).Trim();
        if (alias.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "别名不能为空。");
        }
        var nowIso = ChapterRepository.UtcNowIso();

        var newId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 别名插入单事务
            try
            {
                var exists = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM Entry WHERE id = @entryId", new { entryId }, tx);
                if (exists == 0)
                {
                    throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
                }
                var duplicated = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryAlias WHERE entry_id = @entryId AND alias_text = @alias", new { entryId, alias }, tx);
                if (duplicated > 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"别名「{alias}」已存在，同一词条下别名不可重复。");
                }

                await conn.ExecuteAsync(
                    "INSERT INTO EntryAlias (entry_id, alias_text, created_at) VALUES (@entryId, @alias, @nowIso)",
                    new { entryId, alias, nowIso }, tx);
                var id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);
                tx.Commit();
                return id;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "别名添加失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.AliasChanged); // 扫描服务据此重建模式集
        return newId;
    }

    /// <inheritdoc />
    public async Task RemoveAliasAsync(int aliasId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var entryId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, long EntryId)>(
                    "SELECT id, entry_id FROM EntryAlias WHERE id = @aliasId", new { aliasId }, tx);
                if (row == default((long, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"别名 #{aliasId} 不存在，可能已被删除。");
                }
                await conn.ExecuteAsync("DELETE FROM EntryAlias WHERE id = @aliasId", new { aliasId }, tx);
                tx.Commit();
                return (int)row.EntryId;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "别名删除失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.AliasChanged);
    }

    // ============ 属性字段 ============

    /// <inheritdoc />
    /// <remarks>新写入即时校验（Modules/04 §3.2）：Number 必须可解析、Bool 仅 '0'/'1'；Date 允许模糊文本（R08b 兜底检查）。</remarks>
    public async Task SaveFieldAsync(int entryId, int definitionId, string valueText, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var value = valueText ?? string.Empty;
        var nowIso = ChapterRepository.UtcNowIso();

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 字段值 upsert 单事务
            try
            {
                var entry = await conn.QuerySingleOrDefaultAsync<(long Id, string Type)>(
                    "SELECT id, type FROM Entry WHERE id = @entryId", new { entryId }, tx);
                if (entry == default((long, string)))
                {
                    throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
                }
                var definition = await conn.QuerySingleOrDefaultAsync<(long Id, string EntryType, string ValueType, string FieldKey, string Label)>(
                    "SELECT id, entry_type, value_type, field_key, label FROM EntryFieldDefinition WHERE id = @definitionId",
                    new { definitionId }, tx);
                if (definition == default((long, string, string, string, string)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"字段定义 #{definitionId} 不存在。");
                }
                if (definition.EntryType != entry.Type)
                {
                    // 定义按 entry_type 域共享（Database/02 注）：跨类型写入属数据异常，应用层拦截
                    throw new MojingException(ErrorCode.InvalidArgument,
                        $"字段「{definition.Label}」属于{definition.EntryType}类型模板，不能写入{entry.Type}类型词条。");
                }

                // 新写入按新类型即时校验（收窄不迁移历史值；此处只拦新写入）
                switch (definition.ValueType)
                {
                    case "Number" when value.Length > 0 && !decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out _):
                        throw new MojingException(ErrorCode.InvalidArgument, $"字段「{definition.Label}」为数字类型，值「{value}」无法解析为数值。");
                    case "Bool" when value.Length > 0 && value is not ("0" or "1"):
                        throw new MojingException(ErrorCode.InvalidArgument, $"字段「{definition.Label}」为布尔类型，仅接受 0 或 1。");
                }

                // upsert：UNIQUE(entry_id, field_id) 冲突时仅更新值与时间戳
                await conn.ExecuteAsync(
                    """
                    INSERT INTO EntryFieldValue (entry_id, field_id, value_text, created_at, updated_at)
                    VALUES (@entryId, @definitionId, @value, @nowIso, @nowIso)
                    ON CONFLICT(entry_id, field_id) DO UPDATE SET
                        value_text = excluded.value_text, updated_at = excluded.updated_at
                    """,
                    new { entryId, definitionId, value, nowIso }, tx);

                // 字段值变更视为词条更新（列表"最近修改倒序"口径随之生效）
                await conn.ExecuteAsync(
                    "UPDATE Entry SET updated_at = @nowIso WHERE id = @entryId", new { nowIso, entryId }, tx);

                tx.Commit();
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "字段保存失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.FieldValueChanged);
    }

    // ============ 类型化语义关系 ============

    /// <inheritdoc />
    public async Task<int> AddRelationAsync(int fromEntryId, int toEntryId, string relType, string relText, bool bidirectional, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (fromEntryId == toEntryId)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "词条不能与自身建立关系。"); // 与 DB CHECK 双保险
        }
        var type = (relType ?? string.Empty).Trim();
        if (type.Length == 0)
        {
            type = EntryRelationType.Related.ToString(); // 空类型回退泛关联（与表默认值一致）
        }
        if (Enum.TryParse<EntryRelationType>(type, out var parsedType))
        {
            type = parsedType.ToString(); // 归一大小写（开放词表，未知自定义值原样保留）
        }
        var text = (relText ?? string.Empty).Trim();
        if (type == EntryRelationType.Custom.ToString() && text.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "自定义关系必须填写关系说明（rel_text 必填）。");
        }
        var nowIso = ChapterRepository.UtcNowIso();

        var newId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 关系插入单事务
            try
            {
                // 双端词条存在性校验（FK 之外的应用层前置，防半途 InvalidArgument）
                var ends = await conn.QuerySingleAsync<(long A, long B)>(
                    "SELECT (SELECT COUNT(*) FROM Entry WHERE id = @fromEntryId), (SELECT COUNT(*) FROM Entry WHERE id = @toEntryId)",
                    new { fromEntryId, toEntryId }, tx);
                if (ends.A == 0 || ends.B == 0)
                {
                    throw new MojingException(ErrorCode.EntryNotFound, "关系的两端词条必须已存在。");
                }

                // 同向 + 反向去重（M0 §5 双向一致性：同 rel_type 的 (A,B)/(B,A) 视为已存在）
                var duplicated = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryRelation WHERE rel_type = @type AND " +
                    "((from_entry_id = @fromEntryId AND to_entry_id = @toEntryId) OR (from_entry_id = @toEntryId AND to_entry_id = @fromEntryId))",
                    new { fromEntryId, toEntryId, type }, tx);
                if (duplicated > 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"两条词条之间已存在「{type}」关系，请先删除原关系再调整。");
                }

                await conn.ExecuteAsync(
                    "INSERT INTO EntryRelation (from_entry_id, to_entry_id, rel_type, rel_text, bidirectional, created_at) " +
                    "VALUES (@fromEntryId, @toEntryId, @type, @text, @bidirectional, @nowIso)",
                    new { fromEntryId, toEntryId, type, text, bidirectional = bidirectional ? 1 : 0, nowIso }, tx);
                var id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);
                tx.Commit();
                return id;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "关系添加失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([(long)fromEntryId, toEntryId], EntryChangeKind.RelationChanged); // 双端都受影响
        return newId;
    }

    /// <inheritdoc />
    public async Task RemoveRelationAsync(int relationId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var ends = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, long FromEntryId, long ToEntryId)>(
                    "SELECT id, from_entry_id, to_entry_id FROM EntryRelation WHERE id = @relationId", new { relationId }, tx);
                if (row == default((long, long, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"关系 #{relationId} 不存在，可能已被删除。");
                }
                await conn.ExecuteAsync("DELETE FROM EntryRelation WHERE id = @relationId", new { relationId }, tx);
                tx.Commit();
                return ((int)row.FromEntryId, (int)row.ToEntryId);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "关系删除失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([ends.Item1, ends.Item2], EntryChangeKind.RelationChanged);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntryRelationDto>> GetRelationsAsync(int entryId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        // from+to 双索引合并查询（Modules/05 §2.1 反向去重在内存合并层完成）
        var rows = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long FromEntryId, string FromName,
            long ToEntryId, string ToName, string RelType, string RelText, long Bidirectional)>(
            """
            SELECT r.id, r.from_entry_id, f.name AS FromName, r.to_entry_id, t.name AS ToName, r.rel_type, r.rel_text, r.bidirectional
            FROM EntryRelation r
            JOIN Entry f ON f.id = r.from_entry_id
            JOIN Entry t ON t.id = r.to_entry_id
            WHERE r.from_entry_id = @entryId OR r.to_entry_id = @entryId
            ORDER BY r.id
            """,
            new { entryId }))).ToList();
        return MergeRelations(rows, entryId);
    }

    // ============ 出场查询（入口 A，Modules/04 §8.1）============

    /// <inheritdoc />
    /// <remarks>Confirmed 按卷章序排序；Ignored 永不出现在结果中；上下文片段 ±30 字、空白压缩（展示用非定位依据）。</remarks>
    public async Task<IReadOnlyList<MentionDto>> GetAppearanceAsync(int entryId, bool includeCandidates, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // 状态过滤在 SQL 完成：Ignored 恒排除；includeCandidates=false 时仅 Confirmed
        var statusFilter = includeCandidates ? "m.status <> 'Ignored'" : "m.status = 'Confirmed'";
        var mentions = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string ChapterTitle,
            long StartOffset, long EndOffset, string MatchedText, string Status, string CreatedAt)>(
            $"""
            SELECT m.id, m.chapter_id, c.title AS ChapterTitle, m.start_offset, m.end_offset, m.matched_text, m.status, m.created_at
            FROM Mention m JOIN Chapter c ON c.id = m.chapter_id
            WHERE m.entry_id = @entryId AND {statusFilter}
            ORDER BY c.volume_id IS NULL, c.volume_id, c.sort_order, c.id, m.start_offset, m.id
            """,
            new { entryId }))).ToList();

        if (mentions.Count == 0)
        {
            return Array.Empty<MentionDto>();
        }

        // 按出场涉及章节批量取正文，构建上下文片段（避免逐行取正文放大 IO）
        var chapterIds = mentions.Select(m => m.ChapterId).Distinct().ToList();
        var bodies = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string BodyText)>(
            "SELECT id, body_text FROM Chapter WHERE id IN @chapterIds", new { chapterIds })))
            .ToDictionary(b => b.Id, b => b.BodyText);

        return mentions.Select(m =>
        {
            var body = bodies.TryGetValue(m.ChapterId, out var b) ? b : string.Empty;
            var start = (int)m.StartOffset;
            var end = Math.Min((int)m.EndOffset, body.Length); // 越界防御（R11 兜底之外的展示层保护）
            if (start < 0 || start > body.Length)
            {
                start = Math.Clamp(start, 0, body.Length); // 偏移异常时夹取，片段仅展示不用于定位
            }
            return new MentionDto(m.Id, (int)m.ChapterId, m.ChapterTitle, (int)m.StartOffset, (int)m.EndOffset,
                m.MatchedText, ParseMentionStatus(m.Status),
                BuildContext(body, start, end, before: true),
                BuildContext(body, start, end, before: false),
                ChapterRepository.ParseUtc(m.CreatedAt));
        }).ToList();
    }

    /// <summary>status 文本转枚举（未知值兜底 Candidate，防御损坏数据）。</summary>
    private static MentionStatus ParseMentionStatus(string status)
        => Enum.TryParse<MentionStatus>(status, ignoreCase: false, out var s) ? s : MentionStatus.Candidate;

    /// <summary>构建命中上下文片段：命中前后各 30 字，越界截断、空白压缩为单空格（Modules/04 §8.1）。</summary>
    private static string BuildContext(string body, int start, int end, bool before)
    {
        string core;
        if (before)
        {
            var from = Math.Max(0, start - AppearanceContextRadius);
            core = body[from..start];
            return CompressWhitespace(core); // 前文（越界自然从 0 截断）
        }
        var to = Math.Min(body.Length, end + AppearanceContextRadius);
        core = body[end..to];
        return CompressWhitespace(core); // 后文
    }

    /// <summary>空白压缩：连续空白折叠为单个空格并去首尾（中文正文常见换行/缩进清理）。</summary>
    private static string CompressWhitespace(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var inSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inSpace = sb.Length > 0; // 首部空白不输出
                if (inSpace)
                {
                    sb.Append(' ');
                }
            }
            else
            {
                inSpace = false;
                sb.Append(ch);
            }
        }
        // 尾部空格去除（压缩口径）
        return sb.ToString().TrimEnd();
    }

    // ============ 图片集（经 IAssetService，Modules/04 §6）============

    /// <inheritdoc />
    public async Task<int> AddImageAsync(int entryId, string sourcePath, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // 词条存在性前置校验（导入涉及文件 IO，先拦住无效词条避免白做导入）
        var exists = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Entry WHERE id = @entryId", new { entryId }));
        if (exists == 0)
        {
            throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
        }

        // 导入资源：sha256 去重（新资源 ref_count=1，命中已有 ref_count+1）+ 缩略图 + 宽高（AD-067）
        var asset = await _assets.ImportAsync(1, sourcePath, ct); // 单库单项目 Project.id 恒 1（Database/02 §0）

        var imageId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // EntryImage 登记单事务
            try
            {
                // sort_order = 词条内当前最大值 +1（追加到末尾，Modules/04 §6.1）
                var nextOrder = await conn.ExecuteScalarAsync<long>(
                    "SELECT COALESCE(MAX(sort_order), -1) + 1 FROM EntryImage WHERE entry_id = @entryId", new { entryId }, tx);
                await conn.ExecuteAsync(
                    "INSERT INTO EntryImage (entry_id, asset_id, sort_order, caption, created_at) " +
                    "VALUES (@entryId, @assetId, @nextOrder, '', @nowIso)",
                    new { entryId, assetId = asset.Id, nextOrder, nowIso = ChapterRepository.UtcNowIso() }, tx);
                var id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);
                tx.Commit();
                return id;
            }
            catch (Exception ex) when (ex is not MojingException)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "图片登记失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.ImageChanged);
        return imageId;
    }

    /// <inheritdoc />
    /// <remarks>引用计数−1 在同一事务内完成（EntryService 为引用方；资源行删除只走 DeleteIfUnreferencedAsync）。</remarks>
    public async Task RemoveImageAsync(int entryImageId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var (entryId, assetId) = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, long EntryId, long AssetId)>(
                    "SELECT id, entry_id, asset_id FROM EntryImage WHERE id = @entryImageId", new { entryImageId }, tx);
                if (row == default((long, long, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"图片 #{entryImageId} 不存在，可能已被删除。");
                }

                await conn.ExecuteAsync("DELETE FROM EntryImage WHERE id = @entryImageId", new { entryImageId }, tx);
                // 引用计数−1（归 0 即孤儿登记，不删物理文件——Modules/04 §6.3；ref_count>0 防御 CHECK 负值）
                await conn.ExecuteAsync(
                    "UPDATE AssetFile SET ref_count = ref_count - 1 WHERE id = @assetId AND ref_count > 0",
                    new { assetId = row.AssetId }, tx);
                tx.Commit();
                return ((int)row.EntryId, row.AssetId);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "图片删除失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.ImageChanged);
        _ = assetId; // 资源行保留为孤儿（ref_count=0），物理清理由 IAssetService.DeleteIfUnreferencedAsync 承担
    }

    /// <inheritdoc />
    public async Task ReorderImagesAsync(int entryId, IReadOnlyList<int> imageIdsInOrder, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (imageIdsInOrder.Count == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "排序列表不能为空。");
        }

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 批量重排单事务（同词条内唯一、连续，Modules/04 §6.3）
            try
            {
                for (var i = 0; i < imageIdsInOrder.Count; i++)
                {
                    // 带 entry_id 条件防越词条改写（拖拽排序只作用于本词条图片）
                    var affected = await conn.ExecuteAsync(
                        "UPDATE EntryImage SET sort_order = @sortOrder WHERE id = @imageId AND entry_id = @entryId",
                        new { sortOrder = i, imageId = imageIdsInOrder[i], entryId }, tx);
                    if (affected == 0)
                    {
                        throw new MojingException(ErrorCode.InvalidArgument, $"图片 #{imageIdsInOrder[i]} 不属于词条 #{entryId}，排序被拒绝。");
                    }
                }
                tx.Commit();
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "图片排序失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.ImageChanged);
    }

    /// <inheritdoc />
    public async Task UpdateImageCaptionAsync(int entryImageId, string caption, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var safeCaption = caption ?? string.Empty;

        var entryId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, long EntryId)>(
                    "SELECT id, entry_id FROM EntryImage WHERE id = @entryImageId", new { entryImageId }, tx);
                if (row == default((long, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"图片 #{entryImageId} 不存在，可能已被删除。");
                }
                await conn.ExecuteAsync(
                    "UPDATE EntryImage SET caption = @safeCaption WHERE id = @entryImageId",
                    new { safeCaption, entryImageId }, tx);
                tx.Commit();
                return (int)row.EntryId;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "图注更新失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([entryId], EntryChangeKind.ImageChanged);
    }

    // ============ 收藏 / 弱引用参见 ============

    /// <inheritdoc />
    public async Task SetFavoriteAsync(int entryId, bool favorite, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var nowIso = ChapterRepository.UtcNowIso();

        var affected = await db.WriteAsync(conn => conn.ExecuteAsync(
            "UPDATE Entry SET favorite = @favorite, updated_at = @nowIso WHERE id = @entryId", // favorite 0/1（AD-048）
            new { favorite = favorite ? 1 : 0, nowIso, entryId }));
        if (affected == 0)
        {
            throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
        }

        Broadcast([entryId], EntryChangeKind.FavoriteChanged);
    }

    /// <inheritdoc />
    public async Task<int> AddLinkAsync(int fromEntryId, int toEntryId, string note, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (fromEntryId == toEntryId)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "词条不能参见自身。"); // 与 DB CHECK 双保险
        }
        var safeNote = (note ?? string.Empty).Trim();
        var nowIso = ChapterRepository.UtcNowIso();

        var newId = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 参见插入单事务
            try
            {
                var ends = await conn.QuerySingleAsync<(long A, long B)>(
                    "SELECT (SELECT COUNT(*) FROM Entry WHERE id = @fromEntryId), (SELECT COUNT(*) FROM Entry WHERE id = @toEntryId)",
                    new { fromEntryId, toEntryId }, tx);
                if (ends.A == 0 || ends.B == 0)
                {
                    throw new MojingException(ErrorCode.EntryNotFound, "参见的两端词条必须已存在。");
                }
                var duplicated = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM EntryLink WHERE from_entry_id = @fromEntryId AND to_entry_id = @toEntryId",
                    new { fromEntryId, toEntryId }, tx);
                if (duplicated > 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, "两条词条之间已存在参见链接（同对去重）。");
                }

                await conn.ExecuteAsync(
                    "INSERT INTO EntryLink (from_entry_id, to_entry_id, note, created_at) " +
                    "VALUES (@fromEntryId, @toEntryId, @safeNote, @nowIso)",
                    new { fromEntryId, toEntryId, safeNote, nowIso }, tx);
                var id = (int)await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx);
                tx.Commit();
                return id;
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "参见添加失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([(long)fromEntryId, toEntryId], EntryChangeKind.LinkChanged);
        return newId;
    }

    /// <inheritdoc />
    public async Task RemoveLinkAsync(int linkId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        var ends = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                var row = await conn.QuerySingleOrDefaultAsync<(long Id, long FromEntryId, long ToEntryId)>(
                    "SELECT id, from_entry_id, to_entry_id FROM EntryLink WHERE id = @linkId", new { linkId }, tx);
                if (row == default((long, long, long)))
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"参见链接 #{linkId} 不存在，可能已被删除。");
                }
                await conn.ExecuteAsync("DELETE FROM EntryLink WHERE id = @linkId", new { linkId }, tx);
                tx.Commit();
                return ((int)row.FromEntryId, (int)row.ToEntryId);
            }
            catch (MojingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, "参见删除失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        Broadcast([ends.Item1, ends.Item2], EntryChangeKind.LinkChanged);
    }
}
