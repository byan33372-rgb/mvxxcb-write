using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Parsing;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 素材库服务（IMaterialService 实现，Architecture/04 §3 + Archive_M0/05 §8）。
/// 主要职责：导入预览（指纹→解析→重复检测，不落库）、导入落库（单事务 + material_fts 同步 + MaterialChanged 广播）、
/// trigram 全文检索（&lt;3 字符降级 LIKE）、标签池维护、插入载荷构建、FTS 启动对账补建。
/// 所属 Mojing.Data；解析经 IParserRegistry 注入（Core 契约），本层不直接依赖 Mojing.Parsing。
/// </summary>
public sealed class MaterialService : IMaterialService
{
    /// <summary>content_text 落库上限：2,000,000 UTF-16 字符（M0 §4.1 "2 MB"；与全项目 UTF-16 口径一致，偏差已登记）。</summary>
    private const int MaxContentChars = 2_000_000;

    /// <summary>自动标题的最大长度（取首行 ≤20 字，Modules/03 §8.1 同口径）。</summary>
    private const int MaxTitleChars = 20;

    /// <summary>同名提示列表的取样上限（Modules/03 §5：同名仅提示不阻止）。</summary>
    private const int SameTitleLimit = 10;

    private readonly IProjectDbProvider _provider;  // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IParserRegistry _registry;     // 解析器注册表（预览/直接导入用）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="registry">解析器注册表（探测→解析组合入口）。</param>
    public MaterialService(IProjectDbProvider provider, IParserRegistry registry)
    {
        _provider = provider;
        _registry = registry;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    // ============ 导入流水线（Modules/03 §3.2）============

    /// <summary>
    /// 导入预览：[1] 流式 sha256 指纹 → [3] 解析 → [2] 重复检测，全程不落库（零副作用）。
    /// </summary>
    /// <exception cref="MojingException">文件不存在/扩展名不可识别 → InvalidArgument；解析失败 → ParseMojingException。</exception>
    public async Task<MaterialImportPreview> ImportPreviewAsync(string filePath, CancellationToken ct)
    {
        if (!File.Exists(filePath))
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"文件不存在或已被移动：{filePath}。");
        }

        var sha256 = await ComputeFileSha256Async(filePath, ct); // [1] 8KB 缓冲流式指纹（Modules/03 §5）
        var parsed = await _registry.ParseFileAsync(filePath, ct); // [3] 探测→解析→切章
        var title = string.IsNullOrWhiteSpace(parsed.Title)
            ? Path.GetFileNameWithoutExtension(filePath)
            : parsed.Title;

        var dup = await CheckDuplicateAsync(sha256, title, ct); // [2] 指纹/同名检测
        var chapters = parsed.Chapters
            .Select(c => new MaterialChapterPreview(c.Title, c.BodyText.Length))
            .ToList();
        int totalChars = parsed.Chapters.Sum(c => c.BodyText.Length + c.Title.Length + 2); // 标题行+空行的落库口径

        return new MaterialImportPreview(Path.GetFileName(filePath), SourceTypeOf(filePath),
            sha256, title, chapters, totalChars, dup.FingerprintHit, dup.SameTitleMaterials, parsed);
    }

    /// <summary>从文件扩展名反查来源类型（预览 DTO 填充用；扩展名已在上游探测校验过）。</summary>
    private static SourceType SourceTypeOf(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".txt" => SourceType.Txt,
            ".epub" => SourceType.Epub,
            ".pdf" => SourceType.Pdf,
            ".html" or ".htm" => SourceType.Html,
            ".mhtml" or ".mht" => SourceType.Mhtml,
            _ => SourceType.Manual, // 理论不可达（ParseFileAsync 已拒绝未知扩展名）
        };
    }

    /// <summary>
    /// 直接导入文件（M0 §8 权威签名）：解析→落库→FTS→广播；指纹命中时仍导入副本（"仍导入"语义，AD-063）。
    /// </summary>
    public async Task<MaterialDto> ImportFileAsync(string filePath, CancellationToken ct)
    {
        var preview = await ImportPreviewAsync(filePath, ct);
        var content = JoinChapters(preview.Parsed.Chapters);
        return await ImportParsedAsync(new MaterialImportRequest(
            preview.Title, preview.SourceType, Path.GetFullPath(filePath), content, preview.SourceSha256), ct);
    }

    /// <summary>
    /// 纯文本导入（M0 §8 权威签名；剪贴板/文本路径）：标题取首行 ≤20 字；
    /// 剪贴板导入按 UTF-8 字节计算指纹（Modules/03 §5），手动素材指纹为 null（Migrate_0001 口径）。
    /// </summary>
    /// <exception cref="ParseMojingException">文本为空 → ClipboardEmpty / FileEmpty（按来源语义）。</exception>
    public async Task<MaterialDto> ImportTextAsync(string rawText, SourceType sourceType, string? originRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            // 空文本拒绝：剪贴板路径给剪贴板话术，其余给文件空话术（M0 §4.2）
            throw sourceType == SourceType.Clipboard
                ? new ParseMojingException(ParseErrorCode.ClipboardEmpty, "剪贴板中没有可导入的文本。")
                : new ParseMojingException(ParseErrorCode.FileEmpty, "文件内容为空，无法导入。");
        }

        ct.ThrowIfCancellationRequested();

        // 控制字符清洗（M0 §4.3：零宽字符不得入库，污染查找与 UTF-16 偏移口径）
        var text = TextSanitize(rawText);
        var title = DeriveTitle(text, sourceType);
        // 指纹：剪贴板/文本导入按 UTF-8 字节计算（Modules/03 §5）；Manual 恒 null（Migrate_0001 注释口径）
        string? sha256 = sourceType == SourceType.Clipboard
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()
            : null;

        return await ImportParsedAsync(new MaterialImportRequest(
            title, sourceType, originRef ?? string.Empty, text, sha256), ct);
    }

    /// <summary>
    /// 预览确认后落库（流水线 [5]）：单事务写 Material 行 + material_fts 行 → 提交后广播 MaterialChanged(Created)。
    /// </summary>
    /// <remarks>落库前零副作用：本方法是流水线唯一写库点；content 超 2 MB 截断（M0 §4.1）。</remarks>
    public async Task<MaterialDto> ImportParsedAsync(MaterialImportRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var db = RequireOpenProject();
        var now = DateTime.UtcNow.ToString("O"); // ISO-8601 UTC（AD-004）
        var content = TruncateContent(request.ContentText);

        var dto = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 单事务：素材行与 FTS 行必须同生（M0 §5）
            try
            {
                // 写素材主行（favorite 默认 0；source_sha256 可空——AD-063 手动素材恒 NULL）
                await conn.ExecuteAsync(
                    """
                    INSERT INTO Material (title, source_type, origin_ref, content_text, favorite, source_sha256, created_at, updated_at)
                    VALUES (@title, @sourceType, @originRef, @content, 0, @sha256, @now, @now)
                    """,
                    new { title = request.Title, sourceType = request.SourceType.ToString(), originRef = request.OriginRef ?? string.Empty, content, sha256 = request.SourceSha256, now });
                long id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 同连接内取自增主键（同事务可见）

                // FTS 同步写：先删同 id 旧行（幂等）再插入（material_fts 无外键，应用层维护，M0 §5）
                await SyncFtsRowAsync(conn, id, content);
                tx.Commit(); // 提交后素材即时可见（FTS 索引行同事务，检索立即可用）

                return new MaterialDto(id, request.Title, request.SourceType,
                    request.OriginRef ?? string.Empty, content, false, request.SourceSha256, now, now);
            }
            finally
            {
                await tx.DisposeAsync(); // 异常路径自动回滚（Microsoft.Data.Sqlite 语义）
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialChangedMessage(dto.Id, MaterialChangeKind.Created)); // 提交后广播（Architecture/04 §4）
        return dto;
    }

    // ============ 检索 ============

    /// <summary>
    /// 素材检索：material_fts trigram MATCH 优先；查询词 &lt;3 字符（trigram 最小单元）降级 LIKE（Architecture/05 §5）；
    /// 查询词双引号转义包成短语（防 FTS 语法注入）；tagNames 非空时按标签过滤；默认序=收藏置顶+导入时间倒序。
    /// </summary>
    public async Task<IReadOnlyList<MaterialDto>> SearchAsync(string keyword, IReadOnlyList<string>? tagNames, int limit, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var kw = keyword?.Trim() ?? string.Empty;
        if (limit <= 0)
        {
            limit = 50; // 防御：非法上限回退默认
        }

        var tags = (tagNames ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        if (kw.Length == 0)
        {
            // 空查询：默认列表（Modules/03 §2 中栏默认序）
            return await db.ReadAsync(async conn =>
                (await conn.QueryAsync<dynamic>(BaseQuery(filter: null, tags),
                    new { limit })).Select(MapRow).ToList());
        }

        if (kw.Length < 3)
        {
            // trigram 查询词最少 3 字符：<3 降级参数化 LIKE（Architecture/04 §5）
            return await db.ReadAsync(async conn =>
                (await conn.QueryAsync<dynamic>(BaseQuery("(m.title LIKE @like ESCAPE '\\' OR m.content_text LIKE @like ESCAPE '\\')", tags),
                    new { limit, like = "%" + EscapeLike(kw) + "%" })).Select(MapRow).ToList());
        }

        // 主路径：FTS 短语查询（双引号转义：内部 " 译成 ""，整词包引号防语法注入）
        var match = "\"" + kw.Replace("\"", "\"\"") + "\"";
        try
        {
            return await db.ReadAsync(async conn =>
                (await conn.QueryAsync<dynamic>(BaseQuery("m.id IN (SELECT material_id FROM material_fts WHERE material_fts MATCH @match)", tags),
                    new { limit, match })).Select(MapRow).ToList());
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // FTS 查询异常（残余语法边界）：安全降级 LIKE，不向上抛错（Architecture/06 禁止裸抛）
            return await db.ReadAsync(async conn =>
                (await conn.QueryAsync<dynamic>(BaseQuery("(m.title LIKE @like ESCAPE '\\' OR m.content_text LIKE @like ESCAPE '\\')", tags),
                    new { limit, like = "%" + EscapeLike(kw) + "%" })).Select(MapRow).ToList());
        }
    }

    /// <summary>组装检索 SQL：可选文本过滤 + 标签过滤 + 默认序（收藏置顶、导入时间倒序）+ 上限。</summary>
    private static string BaseQuery(string? filter, List<string> tags)
    {
        var sql = new StringBuilder("SELECT m.* FROM Material m WHERE 1=1");
        if (tags.Count > 0)
        {
            // 标签过滤：命中任一标签即入选（Modules/03 §2 标签导航过滤）
            sql.Append(" AND m.id IN (SELECT l.material_id FROM MaterialTagLink l JOIN MaterialTag t ON t.id = l.tag_id WHERE t.name IN @tags)");
        }

        if (!string.IsNullOrEmpty(filter))
        {
            sql.Append(" AND ").Append(filter); // 文本过滤（FTS MATCH 或 LIKE）
        }

        sql.Append(" ORDER BY m.favorite DESC, m.created_at DESC, m.id DESC LIMIT @limit");
        return sql.ToString();
    }

    /// <summary>LIKE 通配符转义（% _ \），配合 ESCAPE '\\' 使用。</summary>
    private static string EscapeLike(string input)
        => input.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    // ============ 更新 / 删除 ============

    /// <summary>
    /// 更新素材（title/content_text/favorite）：单事务 + FTS 行同步 → 广播 MaterialChanged(Updated)。
    /// </summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound。</exception>
    public async Task<MaterialDto> UpdateAsync(MaterialDto material, CancellationToken ct)
    {
        if (material is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "素材数据不能为空。");
        }

        var db = RequireOpenProject();
        var now = DateTime.UtcNow.ToString("O");
        var content = TruncateContent(material.ContentText);
        var dto = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 单事务：正文与 FTS 行同更（M0 §5）
            try
            {
                int rows = await conn.ExecuteAsync(
                    "UPDATE Material SET title = @title, content_text = @content, favorite = @favorite, updated_at = @now WHERE id = @id",
                    new { material.Title, content, favorite = material.Favorite ? 1 : 0, now, material.Id });
                if (rows == 0)
                {
                    throw new MojingException(ErrorCode.MaterialNotFound, $"素材 #{material.Id} 不存在，可能已被删除。");
                }

                await SyncFtsRowAsync(conn, material.Id, content); // FTS 行同步（编辑后检索词需重新可命中）
                tx.Commit();
                return new MaterialDto(material.Id, material.Title, material.SourceType, material.OriginRef,
                    content, material.Favorite, material.SourceSha256, material.CreatedAtUtc, now);
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialChangedMessage(material.Id, MaterialChangeKind.Updated));
        return dto;
    }

    /// <summary>
    /// 删除素材：单事务删主行（CASCADE 级联摘录与标签关联，Database/02 §3）+ 删 FTS 行（无外键，应用层同步）
    /// → 广播 MaterialChanged(Deleted)。
    /// </summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound。</exception>
    public async Task DeleteAsync(long materialId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 主行与 FTS 行同事务删除
            try
            {
                int rows = await conn.ExecuteAsync("DELETE FROM Material WHERE id = @id", new { id = materialId });
                if (rows == 0)
                {
                    throw new MojingException(ErrorCode.MaterialNotFound, $"素材 #{materialId} 不存在，可能已被删除。");
                }

                await conn.ExecuteAsync("DELETE FROM material_fts WHERE material_id = @id", new { id = materialId }); // FTS 行同步删（M0 §5）
                tx.Commit();
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialChangedMessage(materialId, MaterialChangeKind.Deleted));
    }

    // ============ 标签 ============

    /// <summary>列出全部标签名（按关联素材数倒序，标签导航栏用）。</summary>
    public async Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
            (await conn.QueryAsync<string>(
                """
                SELECT t.name FROM MaterialTag t
                LEFT JOIN MaterialTagLink l ON l.tag_id = t.id
                GROUP BY t.id ORDER BY COUNT(l.id) DESC, t.name
                """)).ToList());
    }

    /// <summary>给素材挂标签：标签不存在则自动创建（全局标签池唯一名）；重复挂载幂等（INSERT OR IGNORE）。</summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound；标签名为空 → InvalidArgument。</exception>
    public async Task LinkTagAsync(long materialId, string tagName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "标签名不能为空。");
        }

        var db = RequireOpenProject();
        var name = tagName.Trim();
        var now = DateTime.UtcNow.ToString("O");
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 建标签 + 挂关联一个事务
            try
            {
                if (await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM Material WHERE id = @id", new { id = materialId }) == 0)
                {
                    throw new MojingException(ErrorCode.MaterialNotFound, $"素材 #{materialId} 不存在，可能已被删除。");
                }

                await conn.ExecuteAsync("INSERT OR IGNORE INTO MaterialTag (name, created_at) VALUES (@name, @now)", new { name, now });
                var tagId = await conn.ExecuteScalarAsync<long>("SELECT id FROM MaterialTag WHERE name = @name", new { name });
                await conn.ExecuteAsync("INSERT OR IGNORE INTO MaterialTagLink (material_id, tag_id) VALUES (@materialId, @tagId)",
                    new { materialId, tagId }); // 幂等挂载（UNIQUE 约束兜底）
                tx.Commit();
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialChangedMessage(materialId, MaterialChangeKind.TagChanged));
    }

    /// <summary>给素材摘标签：未挂载或标签不存在时静默返回（幂等）。</summary>
    public async Task UnlinkTagAsync(long materialId, string tagName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return; // 空名无可摘除对象，静默（幂等语义）
        }

        var db = RequireOpenProject();
        var name = tagName.Trim();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                // 先解析标签 id 再删关联（MaterialTag 池保留，仅解除关联——删标签→仅解除关联，Database/02 §3）
                var tagId = await conn.ExecuteScalarAsync<long?>("SELECT id FROM MaterialTag WHERE name = @name", new { name });
                if (tagId is not null)
                {
                    await conn.ExecuteAsync("DELETE FROM MaterialTagLink WHERE material_id = @materialId AND tag_id = @tagId",
                        new { materialId, tagId });
                }

                tx.Commit();
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialChangedMessage(materialId, MaterialChangeKind.TagChanged));
    }

    // ============ 插入载荷 / 对账 / 重复检测 ============

    /// <summary>
    /// 构建插入载荷（供 A03 编辑器/抽屉，M0 §6）：Text=素材全文；TracingJson=溯源快照
    /// （{"materialId","title","originRef","insertedAt"}，写入 Annotation.note_text，AD-014）。
    /// </summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound。</exception>
    public async Task<InsertPayload> BuildInsertPayloadAsync(long materialId, CancellationToken ct)
    {
        var row = await GetMaterialAsync(materialId)
                  ?? throw new MojingException(ErrorCode.MaterialNotFound, $"素材 #{materialId} 不存在，可能已被删除。");

        // 溯源 JSON 快照（M0 §6 字段集；驼峰命名与契约示例一致）
        var tracing = JsonSerializer.Serialize(new
        {
            materialId = row.Id,
            title = row.Title,
            originRef = row.OriginRef,
            insertedAt = DateTime.UtcNow.ToString("O"),
        });

        return new InsertPayload(row.Id, row.Title, row.ContentText, row.OriginRef, tracing);
    }

    /// <summary>
    /// FTS 索引对账重建（启动对账/手动重建，M0 §5）：清孤儿行（素材已删）+ 补建缺失行（单事务）。
    /// </summary>
    public async Task RefreshSearchIndexAsync(CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            try
            {
                // 清孤儿 FTS 行：素材主行已删但索引行残留（FTS 无外键的漂移面）
                await conn.ExecuteAsync("DELETE FROM material_fts WHERE material_id NOT IN (SELECT id FROM Material)");
                // 补建缺失行：素材主行存在但索引行缺失（异步队列丢失/中断兜底）
                await conn.ExecuteAsync(
                    "INSERT INTO material_fts (material_id, content) SELECT id, content_text FROM Material WHERE id NOT IN (SELECT material_id FROM material_fts)");
                tx.Commit();
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });
    }

    /// <summary>
    /// 重复检测（Modules/03 §11）：指纹精确命中（空指纹不参与比对，容错历史数据）+ 同名素材列表（仅提示不阻止）。
    /// </summary>
    public async Task<DuplicateCheckResult> CheckDuplicateAsync(string sourceSha256, string title, CancellationToken ct)
    {
        var db = RequireOpenProject();
        return await db.ReadAsync(async conn =>
        {
            bool hit = false;
            if (!string.IsNullOrEmpty(sourceSha256))
            {
                // 指纹命中=精确重复（idx_material_sha 部分索引支撑，AD-063）
                hit = await conn.ExecuteScalarAsync<long>(
                    "SELECT COUNT(1) FROM Material WHERE source_sha256 = @sha", new { sha = sourceSha256 }) > 0;
            }

            var sameTitle = (await conn.QueryAsync<dynamic>(
                "SELECT * FROM Material WHERE title = @title ORDER BY created_at DESC LIMIT @limit",
                new { title, limit = SameTitleLimit })).Select(MapRow).ToList();
            return new DuplicateCheckResult(hit, sameTitle);
        });
    }

    // ============ 内部工具 ============

    /// <summary>读单条素材行（DTO 映射；不存在返回 null）。</summary>
    private async Task<MaterialDto?> GetMaterialAsync(long materialId)
    {
        var db = RequireOpenProject();
        var row = await db.ReadAsync(async conn =>
            await conn.QuerySingleOrDefaultAsync<dynamic>("SELECT * FROM Material WHERE id = @id", new { id = materialId }));
        return row is null ? null : MapRow(row);
    }

    /// <summary>material_fts 行同步写（单事务内调用）：先删后插幂等（M0 §5：导入/编辑成功后同步）。</summary>
    private static async Task SyncFtsRowAsync(SqliteConnection conn, long materialId, string content)
    {
        await conn.ExecuteAsync("DELETE FROM material_fts WHERE material_id = @id", new { id = materialId });
        await conn.ExecuteAsync("INSERT INTO material_fts (material_id, content) VALUES (@id, @content)",
            new { id = materialId, content });
    }

    /// <summary>章节拼接（M0 §2 落库口径：每章=标题行+空行+正文，章间空行）。</summary>
    private static string JoinChapters(IReadOnlyList<ParsedChapter> chapters)
    {
        var sb = new StringBuilder();
        foreach (var chapter in chapters)
        {
            if (sb.Length > 0)
            {
                sb.Append("\n\n"); // 章间空行
            }

            if (!string.IsNullOrEmpty(chapter.Title))
            {
                sb.Append(chapter.Title).Append("\n\n"); // 标题行+空行
            }

            sb.Append(chapter.BodyText);
        }

        return sb.ToString();
    }

    /// <summary>控制字符清洗（M0 §4.3 删除集合；与解析器共用口径，零拷贝快路径）。</summary>
    private static string TextSanitize(string text)
    {
        bool dirty = false;
        foreach (var c in text)
        {
            if (c <= 0x08 || (c >= 0x0B && c <= 0x0C) || (c >= 0x0E && c <= 0x1F) || c == 0x7F
                || c == 0xFEFF || (c >= 0x200B && c <= 0x200D) || c == 0x2060)
            {
                dirty = true; // 命中删除集合（与 TextSanitizer 同清单）
                break;
            }
        }

        if (!dirty)
        {
            return text.Replace("\r\n", "\n").Replace('\r', '\n'); // 仅归一行尾
        }

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            bool forbidden = c <= 0x08 || (c >= 0x0B && c <= 0x0C) || (c >= 0x0E && c <= 0x1F) || c == 0x7F
                || c == 0xFEFF || (c >= 0x200B && c <= 0x200D) || c == 0x2060;
            if (!forbidden)
            {
                sb.Append(c); // 逐字重建剔除禁删字符
            }
        }

        return sb.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>标题推导：首个非空行 ≤20 字；全空白首行回退来源类型名。</summary>
    private static string DeriveTitle(string text, SourceType sourceType)
    {
        int lineEnd = text.IndexOf('\n');
        var firstLine = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (firstLine.Length == 0)
        {
            return sourceType == SourceType.Clipboard ? "剪贴板素材" : sourceType.ToString(); // 空首行默认名
        }

        return firstLine.Length <= MaxTitleChars ? firstLine : firstLine[..MaxTitleChars];
    }

    /// <summary>content_text 落库截断（M0 §4.1：超 2 MB 截断；UTF-16 字符口径）。</summary>
    private static string TruncateContent(string content)
    {
        if (content is null || content.Length <= MaxContentChars)
        {
            return content ?? string.Empty;
        }

        return content[..MaxContentChars]; // 截断（预览页显示"内容已截断"徽标，Modules/03 §6）
    }

    /// <summary>
    /// 文件流式 SHA-256（Modules/03 §5：8KB 缓冲循环，不整读入内存）。
    /// </summary>
    /// <returns>hex 小写字符串。</returns>
    internal static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
        var buffer = new byte[8192]; // 8KB 缓冲循环（Modules/03 §5 明确口径）
        using var sha = System.Security.Cryptography.SHA256.Create();
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            sha.TransformBlock(buffer, 0, read, null, 0); // 增量喂入，内存占用恒 8KB
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>动态行 → DTO 映射（列名对齐 Migrate_0001 Material 表；CHECK 约束保证枚举合法）。</summary>
    internal static MaterialDto MapRow(dynamic row)
    {
        var sourceTypeText = (string)row.source_type;
        var sourceType = Enum.TryParse(sourceTypeText, out SourceType parsed) ? parsed : SourceType.Manual;
        return new MaterialDto(
            (long)row.id,
            (string)row.title,
            sourceType,
            (string)row.origin_ref,
            (string)row.content_text,
            (long)row.favorite == 1L,
            (string?)row.source_sha256,
            (string)row.created_at,
            (string)row.updated_at);
    }
}
