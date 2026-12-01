using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Services;
using Mojing.Data.Services; // IProjectDbProvider（数据层内部装配契约，ProjectDbProvider.cs）

namespace Mojing.Data.Search;

/// <summary>
/// 各域 Provider 共用的数据源与工具（持当前项目库提供方 + 素材服务）：
/// 未打开项目统一校验、LIKE 通配符转义、FTS 短语转义、上下文窗口裁剪（Modules/11 §7 固定 ±40 字符）。
/// </summary>
internal sealed class SearchSource
{
    /// <summary>当前项目库提供方（由 ProjectService 实现；未打开时各 Provider 抛 InvalidArgument）。</summary>
    public IProjectDbProvider Provider { get; }

    /// <summary>素材服务（素材域复用其 material_fts trigram 检索，Modules/11 §6 数据依赖）。</summary>
    public IMaterialService Materials { get; }

    public SearchSource(IProjectDbProvider provider, IMaterialService materials)
    {
        Provider = provider;
        Materials = materials;
    }

    /// <summary>未打开项目时的统一前置校验（与 MaterialService 同口径）。</summary>
    public Database.ProjectDatabase RequireOpenProject()
        => Provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>LIKE 通配符转义（% _ \），配合 ESCAPE '\\' 使用（与 MaterialService 同口径）。</summary>
    public static string EscapeLike(string input)
        => input.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    /// <summary>FTS MATCH 词转义：整词包双引号、内部 " 译成 ""，用户输入恒作子串字面量（Modules/11 §3 红线）。</summary>
    public static string EscapeFts(string keyword) => "\"" + keyword.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// 上下文窗口：命中前后各 radius 字符，两侧截断加省略号（仅展示，非定位依据；Modules/11 §7）。
    /// </summary>
    public static string BuildContext(string text, int hitStart, int hitLength, int radius = 40)
    {
        var from = Math.Max(0, hitStart - radius);
        var to = Math.Min(text.Length, hitStart + hitLength + radius);
        var core = text[from..to];
        return (from > 0 ? "…" : string.Empty) + core + (to < text.Length ? "…" : string.Empty);
    }
}

/// <summary>
/// 正文域 Provider（Modules/11 §2 域 1）：chapter_fts（≥3 字符）或参数化 LIKE 预筛 + C# 精确扫描定位偏移（AD-007 口径）。
/// 批次 5（B6）：chapter_fts 已随保存/重命名/删除同事务维护，短词（&lt;3 字符）仍走 LIKE。
/// </summary>
internal sealed class ChapterBodySearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源（未打开项目校验/转义/上下文工具）

    public ChapterBodySearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责正文域。</summary>
    public SearchDomain Domain => SearchDomain.ChapterBody;

    /// <summary>预筛未回收章（≥3 字符走 chapter_fts，短词回退 LIKE）→ 逐章扫描真实偏移 → 统一命中 DTO。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）

        // 只取未回收章，按卷序 → 章序稳定排列（结果按章节顺序展示，Modules/11 §4）
        // 批次 5（B6）：≥3 字符走 FTS（trigram）；FTS 无候选时回退 LIKE，保证索引未回填/短词结果不丢。
        IReadOnlyList<(long Id, string Title, string BodyText)> chapters;
        if (keyword.Length >= 3)
        {
            chapters = await db.ReadAsync(async conn =>
            {
                var ids = await ChapterFtsSync.SearchChapterIdsAsync(conn, keyword);
                if (ids.Count == 0)
                {
                    return (await conn.QueryAsync<(long Id, string Title, string BodyText)>(
                        "SELECT id, title, body_text FROM Chapter WHERE deleted_at IS NULL AND body_text LIKE @like ESCAPE '\\' " +
                        "ORDER BY volume_id IS NULL, volume_id, sort_order, id",
                        new { like })).ToList();
                }
                return (await conn.QueryAsync<(long Id, string Title, string BodyText)>(
                    "SELECT id, title, body_text FROM Chapter WHERE deleted_at IS NULL AND id IN @ids " +
                    "ORDER BY volume_id IS NULL, volume_id, sort_order, id",
                    new { ids })).ToList();
            });
        }
        else
        {
            chapters = await db.ReadAsync(async conn => (await conn.QueryAsync<(long Id, string Title, string BodyText)>(
                "SELECT id, title, body_text FROM Chapter WHERE deleted_at IS NULL AND body_text LIKE @like ESCAPE '\\' " +
                "ORDER BY volume_id IS NULL, volume_id, sort_order, id",
                new { like })).ToList());
        }

        var hits = new List<GlobalSearchHitDto>();
        var label = SearchDomainLabels.LabelOf(Domain);
        foreach (var c in chapters)
        {
            // 精确定位：LIKE 预筛后逐章扫描真实偏移（不区分大小写，中文不受影响；重叠跳过）
            var start = 0;
            while (start <= c.BodyText.Length - keyword.Length)
            {
                var found = c.BodyText.IndexOf(keyword, start, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    break; // 本章无更多命中
                }

                hits.Add(new GlobalSearchHitDto(c.Id, Domain, label, c.Title,
                    SearchSource.BuildContext(c.BodyText, found, keyword.Length), (int)c.Id, found, keyword.Length));
                if (hits.Count >= query.Limit)
                {
                    return hits; // 每域上限即截断（分页由 VM 递增 Limit 重查）
                }

                start = found + Math.Max(keyword.Length, 1); // 下一命中起点（重叠跳过）
            }
        }

        return hits;
    }
}

/// <summary>
/// 章节标题域 Provider（Modules/11 §2 域 2）：Volume.title + Chapter.title 参数化 LIKE；
/// 章命中在前（可跳转），卷命中在后；精确模式下标题完全相等命中置顶。
/// </summary>
internal sealed class ChapterTitleSearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源

    public ChapterTitleSearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责章节标题域。</summary>
    public SearchDomain Domain => SearchDomain.ChapterTitle;

    /// <summary>章/卷标题 LIKE 查询 → 章命中带 ChapterId（JumpToChapter），卷命中仅展示。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）
        var label = SearchDomainLabels.LabelOf(Domain);

        // ① 章标题命中（未回收章；LEFT JOIN 卷名用于"所在卷"展示）
        var chapterRows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, string? VolumeTitle)>(
            "SELECT c.id, c.title, v.title FROM Chapter c LEFT JOIN Volume v ON v.id = c.volume_id " +
            "WHERE c.deleted_at IS NULL AND c.title LIKE @like ESCAPE '\\' " +
            "ORDER BY c.volume_id IS NULL, c.volume_id, c.sort_order, c.id",
            new { like }));

        var hits = new List<GlobalSearchHitDto>();
        foreach (var r in chapterRows)
        {
            hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Title,
                string.IsNullOrEmpty(r.VolumeTitle) ? "未分卷" : $"所属卷：{r.VolumeTitle}",
                (int)r.Id, null, null));
        }

        // ② 卷标题命中（卷无章节跳转语义，仅展示；ObjectId=卷 id）
        var volumeRows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title)>(
            "SELECT id, title FROM Volume WHERE title LIKE @like ESCAPE '\\' ORDER BY sort_order, id",
            new { like }));
        foreach (var r in volumeRows)
        {
            hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Title, "卷标题", null, null, null));
        }

        // 精确模式：标题完全相等命中置顶（Modules/11 §3；LIKE 域仍为包含等价，仅排序增强）
        if (query.ExactMatch)
        {
            hits = hits.OrderByDescending(h => string.Equals(h.Title, keyword, StringComparison.Ordinal))
                       .ToList();
        }

        return hits.Count > query.Limit ? hits.Take(query.Limit).ToList() : hits;
    }
}

/// <summary>
/// 批注域 Provider（Modules/11 §2 域 3）：Annotation.note_text 参数化 LIKE（批注量级数百~数千，不建 FTS）。
/// 命中带章节定位：Title=章名、ChapterId=所在章、Offset=批注 start_offset（Modules/11 §4 跳转口径）。
/// </summary>
internal sealed class AnnotationSearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源

    public AnnotationSearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责批注域。</summary>
    public SearchDomain Domain => SearchDomain.Annotation;

    /// <summary>note_text LIKE 联章表 → Title=章名 + Context=批注内容窗口 + Offset=start_offset。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）
        var label = SearchDomainLabels.LabelOf(Domain);

        // 联章/卷表取展示名；批注随章（章删除级联清除，不存在孤儿批注）
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string ChapterTitle,
            string NoteText, long StartOffset, long EndOffset)>(
            "SELECT a.id, a.chapter_id, c.title, a.note_text, a.start_offset, a.end_offset " +
            "FROM Annotation a JOIN Chapter c ON c.id = a.chapter_id " +
            "WHERE a.note_text LIKE @like ESCAPE '\\' " +
            "ORDER BY c.volume_id IS NULL, c.volume_id, c.sort_order, a.start_offset, a.id LIMIT @limit",
            new { like, limit = query.Limit }));

        var hits = new List<GlobalSearchHitDto>();
        foreach (var r in rows)
        {
            // 命中在批注内容内的相对位置仅用于展示窗口（跳转恒用批注锚点 start_offset，Modules/11 §4）
            var rel = r.NoteText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.ChapterTitle,
                rel >= 0 ? SearchSource.BuildContext(r.NoteText, rel, keyword.Length) : r.NoteText,
                (int)r.ChapterId, (int)r.StartOffset, (int)(r.EndOffset - r.StartOffset)));
        }

        return hits;
    }
}

/// <summary>
/// 素材域 Provider（Modules/11 §2 域 4）：素材命中复用 IMaterialService.SearchAsync 的 material_fts trigram
/// （&lt;3 字符自动降级 LIKE）；摘录并入本域并标注"【摘录】"（摘录量级小，直接 LIKE，Modules/03 §8.2）。
/// </summary>
internal sealed class MaterialSearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源（含 IMaterialService）

    public MaterialSearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责素材域。</summary>
    public SearchDomain Domain => SearchDomain.Material;

    /// <summary>素材走 FTS 服务 + 摘录走 LIKE；标题命中置顶，正文命中给出上下文窗口。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var label = SearchDomainLabels.LabelOf(Domain);

        // ① 素材主行：复用 IMaterialService（FTS trigram 短语 / <3 字 LIKE，异常自动降级，Modules/03 §3）
        var materials = await _source.Materials.SearchAsync(keyword, null, query.Limit, ct);

        // ② 摘录：title/content_text 参数化 LIKE（量级小不建 FTS，Modules/03 §8.2）
        var like = "%" + SearchSource.EscapeLike(keyword) + "%";
        var excerpts = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long MaterialId, string MaterialTitle,
            string ExcerptTitle, string ContentText)>(
            "SELECT x.id, x.material_id, m.title, x.title, x.content_text " +
            "FROM MaterialExcerpt x JOIN Material m ON m.id = x.material_id " +
            "WHERE x.title LIKE @like ESCAPE '\\' OR x.content_text LIKE @like ESCAPE '\\' " +
            "ORDER BY x.created_at DESC, x.id DESC LIMIT @limit",
            new { like, limit = query.Limit }));

        // 合并排序：标题命中 > 内容命中（Modules/11 §4 域内排序），摘录带"【摘录】"标注
        var hits = new List<GlobalSearchHitDto>();
        foreach (var m in materials)
        {
            var titleHit = m.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
            var rel = titleHit ? -1 : m.ContentText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            hits.Add(new GlobalSearchHitDto(m.Id, Domain, label, m.Title,
                titleHit ? "标题命中" : SearchSource.BuildContext(m.ContentText, rel, keyword.Length),
                null, null, null));
        }

        foreach (var x in excerpts)
        {
            var rel = x.ContentText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            hits.Add(new GlobalSearchHitDto(x.MaterialId, Domain, label, x.MaterialTitle,
                "【摘录】" + (string.IsNullOrEmpty(x.ExcerptTitle) ? string.Empty : x.ExcerptTitle + "：") +
                (rel >= 0 ? SearchSource.BuildContext(x.ContentText, rel, keyword.Length) : x.ContentText),
                null, null, null));
        }

        var ordered = hits.OrderByDescending(h => h.Context == "标题命中" ? 1 : 0).ToList();
        return ordered.Count > query.Limit ? ordered.Take(query.Limit).ToList() : ordered;
    }
}

/// <summary>
/// 词条域 Provider（六类同实现按 type 分域，Modules/11 §2 域 5~10）：
/// 名称 LIKE（索引列）+ entry_fts trigram（≥3 字，异常降级 summary/detail LIKE）+ 别名 LIKE（IncludeAlias 时）；
/// 名称完全相等命中置顶，别名命中在 Context 标注"别名：X"（Modules/11 §3/§4）。
/// </summary>
internal sealed class EntrySearchProvider : ISearchProvider
{
    private readonly SearchSource _source;      // 共享数据源
    private readonly string _entryType;         // Entry.type 精确值（Character/Location/…，与 Domain 一一对应）

    /// <summary>构造：type 文本与 Domain 严格对应（聚合服务装配时保证）。</summary>
    public EntrySearchProvider(SearchSource source, SearchDomain domain, string entryType)
    {
        _source = source;
        Domain = domain;
        _entryType = entryType;
    }

    /// <summary>本 Provider 负责的词条分域。</summary>
    public SearchDomain Domain { get; }

    /// <summary>三路合并：名称 LIKE → entry_fts/LIKE 内容 → 别名 LIKE；名称相等置顶、别名命中标注。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）
        var label = SearchDomainLabels.LabelOf(Domain);

        // ① 名称命中（走 idx_entry_name 支撑的 LIKE；命中行带摘要做上下文）
        var nameRows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Name, string Summary)>(
            "SELECT id, name, summary FROM Entry WHERE type = @type AND name LIKE @like ESCAPE '\\' " +
            "ORDER BY name, id LIMIT @limit",
            new { type = _entryType, like, limit = query.Limit }));

        // ② 内容命中：entry_fts trigram（≥3 字；SqliteException 安全降级 LIKE，与 MaterialService 同口径）
        var contentRows = keyword.Length >= 3
            ? await SearchContentByFtsAsync(db, keyword, like)
            : await SearchContentByLikeAsync(db, like);

        // ③ 别名命中（IncludeAlias 才检索；EntryAlias 走 idx_alias_text）
        var aliasRows = query.IncludeAlias
            ? await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Name, string Summary, string AliasText)>(
                "SELECT e.id, e.name, e.summary, a.alias_text FROM Entry e " +
                "JOIN EntryAlias a ON a.entry_id = e.id " +
                "WHERE e.type = @type AND a.alias_text LIKE @like ESCAPE '\\' " +
                "ORDER BY e.name, a.alias_text LIMIT @limit",
                new { type = _entryType, like, limit = query.Limit }))
            : Array.Empty<(long, string, string, string)>();

        // 合并去重（同词条以最高优先路保留）：名称相等 > 名称包含 > 别名 > 内容（Modules/11 §4 域内排序）
        var hits = new List<GlobalSearchHitDto>();
        var seen = new HashSet<long>();
        foreach (var r in nameRows.OrderByDescending(r => string.Equals(r.Name, keyword, StringComparison.Ordinal))
                                  .ThenBy(r => r.Name))
        {
            if (seen.Add(r.Id))
            {
                hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Name,
                    string.IsNullOrEmpty(r.Summary) ? "名称命中" : r.Summary, null, null, null));
            }
        }

        foreach (var r in aliasRows)
        {
            if (seen.Add(r.Id)) // 别名命中标注"别名：X"（Modules/11 §4）
            {
                hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Name,
                    $"别名：{r.AliasText}" + (string.IsNullOrEmpty(r.Summary) ? string.Empty : $"；{r.Summary}"),
                    null, null, null));
            }
        }

        foreach (var r in contentRows)
        {
            if (seen.Add(r.Id))
            {
                var rel = Math.Max(r.Summary.IndexOf(keyword, StringComparison.OrdinalIgnoreCase), -1);
                var context = rel >= 0
                    ? SearchSource.BuildContext(r.Summary, rel, keyword.Length)
                    : SearchSource.BuildContext(r.DetailText, r.DetailText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase), keyword.Length);
                hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Name, context, null, null, null));
            }
        }

        return hits.Count > query.Limit ? hits.Take(query.Limit).ToList() : hits;
    }

    /// <summary>entry_fts 短语查询取词条 id 集，再回读行构建上下文；FTS 异常安全降级 LIKE（Architecture/06 禁止裸抛）。</summary>
    private async Task<IReadOnlyList<(long Id, string Name, string Summary, string DetailText)>> SearchContentByFtsAsync(
        Database.ProjectDatabase db, string keyword, string like)
    {
        var match = SearchSource.EscapeFts(keyword); // 双引号短语（子串字面量，防 FTS 语法注入）
        try
        {
            var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Name, string Summary, string DetailText)>(
                "SELECT e.id, e.name, e.summary, e.detail_text FROM Entry e " +
                "WHERE e.type = @type AND e.id IN " +
                "(SELECT entry_id FROM entry_fts WHERE entry_fts MATCH @match) " +
                "ORDER BY e.name, e.id LIMIT @limit",
                new { type = _entryType, match, limit = 200 }));
            // FTS 命中列集（name/summary/detail_text）与域内语义重叠，剔除纯名称命中后交内容分支
            return rows.Where(r => r.Summary.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                   || r.DetailText.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (SqliteException)
        {
            return await SearchContentByLikeAsync(db, like); // 残余语法边界：降级 LIKE 不上抛
        }
    }

    /// <summary>内容 LIKE 兜底：summary/detail_text 参数化包含匹配（&lt;3 字符降级与 FTS 异常降级共用）。</summary>
    private Task<IReadOnlyList<(long Id, string Name, string Summary, string DetailText)>> SearchContentByLikeAsync(
        Database.ProjectDatabase db, string like)
        => db.ReadAsync(async conn =>
        {
            var rows = await conn.QueryAsync<(long Id, string Name, string Summary, string DetailText)>(
                "SELECT id, name, summary, detail_text FROM Entry WHERE type = @type " +
                "AND (summary LIKE @like ESCAPE '\\' OR detail_text LIKE @like ESCAPE '\\') " +
                "ORDER BY name, id LIMIT @limit",
                new { type = _entryType, like, limit = 200 });
            return (IReadOnlyList<(long, string, string, string)>)rows.ToList();
        });
}

/// <summary>
/// 剧情卡域 Provider（Modules/11 §2 域 11）：PlotCard.title/content 参数化 LIKE，联故事线名做来源展示。
/// </summary>
internal sealed class PlotCardSearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源

    public PlotCardSearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责剧情卡域。</summary>
    public SearchDomain Domain => SearchDomain.PlotCard;

    /// <summary>title/content LIKE → Title=卡名、Context=内容窗口（标题命中时展示所属故事线）。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）
        var label = SearchDomainLabels.LabelOf(Domain);

        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, string Content, string ArcName)>(
            "SELECT p.id, p.title, p.content, a.name FROM PlotCard p JOIN StoryArc a ON a.id = p.arc_id " +
            "WHERE p.title LIKE @like ESCAPE '\\' OR p.content LIKE @like ESCAPE '\\' " +
            "ORDER BY p.arc_id, p.sort_order, p.id LIMIT @limit",
            new { like, limit = query.Limit }));

        var hits = new List<GlobalSearchHitDto>();
        foreach (var r in rows)
        {
            var titleHit = r.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
            var rel = titleHit ? -1 : r.Content.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Title,
                titleHit ? $"故事线：{r.ArcName}" : SearchSource.BuildContext(r.Content, rel, keyword.Length),
                null, null, null));
        }

        return hits;
    }
}

/// <summary>
/// 伏笔域 Provider（Modules/11 §2 域 12）：Foreshadow.title/note 参数化 LIKE；埋设章 id 随命中返回（跳转埋设章）。
/// </summary>
internal sealed class ForeshadowSearchProvider : ISearchProvider
{
    private readonly SearchSource _source; // 共享数据源

    public ForeshadowSearchProvider(SearchSource source) => _source = source;

    /// <summary>本 Provider 负责伏笔域。</summary>
    public SearchDomain Domain => SearchDomain.Foreshadow;

    /// <summary>title/note LIKE → Title=伏笔名、ChapterId=埋设章（无埋设章为 null）、Context=备注窗口。</summary>
    public async Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        var db = _source.RequireOpenProject();
        var keyword = query.Keyword;
        var like = "%" + SearchSource.EscapeLike(keyword) + "%"; // LIKE 预筛词（参数化 + 转义）
        var label = SearchDomainLabels.LabelOf(Domain);

        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title, string Note, long? PlantChapterId)>(
            "SELECT id, title, note, plant_chapter_id FROM Foreshadow " +
            "WHERE title LIKE @like ESCAPE '\\' OR note LIKE @like ESCAPE '\\' " +
            "ORDER BY id LIMIT @limit",
            new { like, limit = query.Limit }));

        var hits = new List<GlobalSearchHitDto>();
        foreach (var r in rows)
        {
            var titleHit = r.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
            var rel = titleHit ? -1 : r.Note.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            hits.Add(new GlobalSearchHitDto(r.Id, Domain, label, r.Title,
                titleHit ? (string.IsNullOrEmpty(r.Note) ? "标题命中" : r.Note)
                         : SearchSource.BuildContext(r.Note, rel, keyword.Length),
                r.PlantChapterId is null ? null : (int)r.PlantChapterId.Value, null, null));
        }

        return hits;
    }
}

/// <summary>
/// 全局搜索聚合服务（IGlobalSearchService 实现，Modules/11 §6）：
/// 构造期注册 12 个域 Provider（词条六类同实现分域），查询时勾选域并行执行（Task.WhenAll），
/// 单域 2s 超时标注"部分结果"；结果统一 GlobalSearchHitDto 按域分组返回。
/// 300ms 防抖由 VM 层负责（服务不防抖，Modules/11 §7）。
/// </summary>
public sealed class GlobalSearchService : IGlobalSearchService
{
    /// <summary>单域查询超时（2s 即返回已得结果并标注部分结果，Modules/11 §6）。</summary>
    private const int DomainTimeoutMs = 2000;

    /// <summary>每域默认上限（GlobalSearchQuery.Limit 缺省值的防御回退值）。</summary>
    private const int DefaultLimit = 20;

    private readonly SearchSource _source;                  // 共享数据源（未打开项目校验 + 素材 FTS 复用）
    private readonly IReadOnlyList<ISearchProvider> _providers; // 12 域 Provider 注册表（构造期固定）

    /// <summary>构造聚合服务并注册 12 个域 Provider（词条六类共用 EntrySearchProvider 按 type 分域）。</summary>
    /// <param name="provider">当前项目库提供方（由 ProjectService 实现）。</param>
    /// <param name="materials">素材服务（素材域复用 material_fts 检索）。</param>
    public GlobalSearchService(IProjectDbProvider provider, IMaterialService materials)
    {
        _source = new SearchSource(provider, materials);
        _providers = new ISearchProvider[]
        {
            new ChapterBodySearchProvider(_source),
            new ChapterTitleSearchProvider(_source),
            new AnnotationSearchProvider(_source),
            new MaterialSearchProvider(_source),
            new EntrySearchProvider(_source, SearchDomain.EntryCharacter, "Character"),
            new EntrySearchProvider(_source, SearchDomain.EntryLocation, "Location"),
            new EntrySearchProvider(_source, SearchDomain.EntryOrganization, "Organization"),
            new EntrySearchProvider(_source, SearchDomain.EntryItem, "Item"),
            new EntrySearchProvider(_source, SearchDomain.EntryEvent, "Event"),
            new EntrySearchProvider(_source, SearchDomain.EntryConcept, "Concept"),
            new PlotCardSearchProvider(_source),
            new ForeshadowSearchProvider(_source),
        };
    }

    /// <summary>
    /// 聚合检索：未打开项目即抛；空选域视为全选（Modules/11 §3）；勾选域并行查询、每域 Limit 截断、
    /// 按查询域顺序返回分组（无命中的域也返回空组，便于 VM 渲染折叠面板）。
    /// </summary>
    public async Task<GlobalSearchResult> SearchAsync(GlobalSearchQuery query, CancellationToken ct)
    {
        if (query is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "搜索查询不能为空引用。");
        }

        _source.RequireOpenProject(); // 前置校验：已打开项目（Provider 内部另有兜底）
        var keyword = query.Keyword?.Trim() ?? string.Empty;
        if (keyword.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "搜索关键词不能为空。");
        }

        var limit = query.Limit > 0 ? query.Limit : DefaultLimit; // 非法上限回退默认
        var domains = query.Domains is { Count: > 0 }
            ? query.Domains.Distinct().ToList()
            : Enum.GetValues<SearchDomain>().ToList(); // 空选视为全选（Modules/11 §3）

        // 勾选域并行执行（Task.WhenAll）：单域 2s 超时标注部分结果，不拖累其它域（Modules/11 §6）
        var ordered = domains.Select(d => (Domain: d, Provider: _providers.FirstOrDefault(p => p.Domain == d)))
                             .Where(x => x.Provider is not null)
                             .ToList();
        var groups = await Task.WhenAll(ordered.Select(x => SearchWithTimeoutAsync(x.Provider!, query with { Keyword = keyword, Limit = limit }, ct)));

        return new GlobalSearchResult(keyword, groups, groups.Sum(g => g.Hits.Count));
    }

    /// <summary>单域查询 + 2s 超时兜底：超时返回空命中并标 Partial（"部分结果"徽标，Modules/11 §6/§8）。</summary>
    private static async Task<GlobalSearchGroupDto> SearchWithTimeoutAsync(
        ISearchProvider provider, GlobalSearchQuery query, CancellationToken ct)
    {
        var work = provider.SearchAsync(query, ct);
        var completed = await Task.WhenAny(work, Task.Delay(DomainTimeoutMs, ct));
        if (completed != work)
        {
            ct.ThrowIfCancellationRequested(); // 整体取消优先于部分结果（VM 防抖取消路径）
            return new GlobalSearchGroupDto(provider.Domain, SearchDomainLabels.LabelOf(provider.Domain),
                Array.Empty<GlobalSearchHitDto>(), Partial: true); // 超时：空结果 + 部分结果标
        }

        return new GlobalSearchGroupDto(provider.Domain, SearchDomainLabels.LabelOf(provider.Domain),
            await work, Partial: false);
    }
}
