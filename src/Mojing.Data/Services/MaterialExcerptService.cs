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
/// 素材摘录服务（IMaterialExcerptService 实现，Architecture/04 §3 + Modules/03 §8）。
/// 主要职责：从素材选区/剪贴板创建摘录（独立副本，与素材全文解耦，AD-040）、
/// 摘录增删改查（position_ref 不可改，保证来源追溯）、标签挂摘（MaterialExcerptTagLink，标签池共用）、
/// 收藏、转挂（"保留摘录"级联保护）、插入载荷构建。
/// 所属 Mojing.Data；剪贴板挂靠素材经 IMaterialService.ImportTextAsync 落库（口径唯一）。
/// </summary>
public sealed class MaterialExcerptService : IMaterialExcerptService
{
    /// <summary>单条摘录上限：64K 字符（Modules/03 §8.1"超限提示改存为素材"）。</summary>
    private const int MaxExcerptChars = 64 * 1024;

    /// <summary>默认标题最大长度（首行 ≤20 字，Modules/03 §8.1）。</summary>
    private const int MaxTitleChars = 20;

    private readonly IProjectDbProvider _provider;  // 当前项目库
    private readonly IMaterialService _materials;   // 挂靠素材落库（剪贴板路径）
    private readonly IClipboardSource? _clipboard;  // STA 剪贴板取值（UI 层注入；可为 null）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="materials">素材库服务（剪贴板摘录需先落挂靠 Clipboard 素材，Modules/03 §8.1）。</param>
    /// <param name="clipboard">STA 剪贴板取值实现（CreateFromClipboardAsync(ct) 路径必需；测试路径可空）。</param>
    public MaterialExcerptService(IProjectDbProvider provider, IMaterialService materials, IClipboardSource? clipboard = null)
    {
        _provider = provider;
        _materials = materials;
        _clipboard = clipboard;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，无法操作摘录。");

    // ============ 创建 ============

    /// <summary>
    /// 从素材选区创建摘录：按 start/end（UTF-16 char 索引，0 基，AD-007）从素材 content_text 截取独立副本；
    /// 越界自动钳制；position_ref 按 A05 定稿语法生成（anchor 随来源类型映射）。
    /// </summary>
    /// <exception cref="MojingException">素材不存在 → MaterialNotFound；截取超 64KB → InvalidArgument。</exception>
    public async Task<ExcerptDto> CreateFromMaterialAsync(long materialId, int start, int end, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var material = await GetMaterialRowAsync(materialId)
                       ?? throw new MojingException(ErrorCode.MaterialNotFound, $"素材 #{materialId} 不存在，可能已被删除。");

        var content = material.Content;
        // 偏移钳制：负值归 0、越界截断到文末、end&lt;start 折叠为空选（防御 UI 传入异常值）
        start = Math.Clamp(start, 0, content.Length);
        end = Math.Clamp(end, start, content.Length);
        var slice = content[start..end];

        if (slice.Length > MaxExcerptChars)
        {
            // 64KB 上限：提示改存为素材（Modules/03 §8.1）
            throw new MojingException(ErrorCode.InvalidArgument, "单条摘录上限 64KB，请改存为素材后使用全文插入。");
        }

        if (slice.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "选区为空，无法创建摘录。");
        }

        var title = DeriveTitle(slice);
        var positionRef = BuildPositionRef(material.SourceType, material.CreatedAtUtc, start, end);
        return await InsertAsync(materialId, title, slice, positionRef, ct);
    }

    /// <summary>
    /// 剪贴板摘录（Architecture/04 §3 权威签名）：内容经 IClipboardSource 注入；
    /// 先落 source_type=Clipboard 挂靠素材（满足 DDL material_id NOT NULL，Modules/03 §8.1），摘录挂其下。
    /// </summary>
    public Task<ExcerptDto> CreateFromClipboardAsync(CancellationToken ct)
    {
        if (_clipboard is null)
        {
            // 同 IMaterialImportService：剪贴板读取必须 STA（M0 §1.6），Core/Data 禁引 WPF
            throw new MojingException(ErrorCode.InvalidArgument, "剪贴板摘录需从软件界面发起。");
        }

        var plainText = _clipboard.GetPlainText() ?? _clipboard.GetHtml();
        return CreateFromClipboardAsync(plainText ?? string.Empty, null, ct);
    }

    /// <summary>
    /// 剪贴板摘录重载（Modules/03 §11）：UI 层已取好文本时直接传入。
    /// </summary>
    /// <exception cref="ParseMojingException">文本为空 → ClipboardEmpty；超 64KB → InvalidArgument。</exception>
    public async Task<ExcerptDto> CreateFromClipboardAsync(string contentText, string? title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(contentText))
        {
            throw new ParseMojingException(ParseErrorCode.ClipboardEmpty, "剪贴板中没有可导入的文本。");
        }

        if (contentText.Length > MaxExcerptChars)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "单条摘录上限 64KB，请改存为素材后使用全文插入。");
        }

        // 先落挂靠素材（source_type=Clipboard，Modules/03 §8.1）；origin_ref=clipboard://<导入时刻>（M0 §6）
        var originRef = $"clipboard://{DateTime.UtcNow.ToString("O")}";
        var material = await _materials.ImportTextAsync(contentText, SourceType.Clipboard, originRef, ct);

        var positionRef = $"clip:{material.CreatedAtUtc}"; // 摘录整条挂靠：ref=clip:<导入时刻>（Modules/03 §8.1）
        var finalTitle = string.IsNullOrWhiteSpace(title) ? DeriveTitle(contentText) : title.Trim();
        return await InsertAsync(material.Id, finalTitle, contentText, positionRef, ct);
    }

    // ============ 更新 / 删除 ============

    /// <summary>
    /// 更新摘录（title/content_text/favorite）；position_ref 用户不可改（Modules/03 §8.2），本方法忽略传入值。
    /// </summary>
    /// <exception cref="MojingException">摘录不存在 → InvalidArgument（摘录无专属 NotFound 码，走 InvalidArgument）。</exception>
    public async Task<ExcerptDto> UpdateAsync(ExcerptDto excerpt, CancellationToken ct)
    {
        if (excerpt is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "摘录数据不能为空。");
        }

        if (excerpt.ContentText is { Length: > MaxExcerptChars })
        {
            throw new MojingException(ErrorCode.InvalidArgument, "单条摘录上限 64KB，请改存为素材后使用全文插入。");
        }

        var db = RequireOpenProject();
        var now = DateTime.UtcNow.ToString("O");
        var dto = await db.WriteAsync(async conn =>
        {
            // position_ref 不更新（用户不可改，保证来源追溯完整性）
            int rows = await conn.ExecuteAsync(
                "UPDATE MaterialExcerpt SET title = @title, content_text = @content, favorite = @favorite, updated_at = @now WHERE id = @id",
                new { excerpt.Title, content = excerpt.ContentText, favorite = excerpt.Favorite ? 1 : 0, now, excerpt.Id });
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerpt.Id} 不存在，可能已被删除。");
            }

            return new ExcerptDto(excerpt.Id, excerpt.MaterialId, excerpt.Title, excerpt.ContentText,
                excerpt.PositionRef, excerpt.Favorite, await LoadTagsAsync(conn, excerpt.Id),
                excerpt.CreatedAtUtc, now);
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerpt.Id, MaterialChangeKind.Updated));
        return dto;
    }

    /// <summary>删除摘录（不影响素材原文）；删除后广播 Deleted。</summary>
    public async Task DeleteAsync(long excerptId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            int rows = await conn.ExecuteAsync("DELETE FROM MaterialExcerpt WHERE id = @id", new { id = excerptId });
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerptId} 不存在，可能已被删除。");
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerptId, MaterialChangeKind.Deleted));
    }

    /// <summary>
    /// 转挂素材（"保留摘录"级联保护：删素材前先转挂"手动便签"单例，内容不变，Modules/03 §8.2）。
    /// </summary>
    /// <exception cref="MojingException">摘录或目标素材不存在 → InvalidArgument / MaterialNotFound。</exception>
    public async Task ReparentAsync(long excerptId, long newMaterialId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            if (await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM Material WHERE id = @id", new { id = newMaterialId }) == 0)
            {
                throw new MojingException(ErrorCode.MaterialNotFound, $"目标素材 #{newMaterialId} 不存在，可能已被删除。");
            }

            int rows = await conn.ExecuteAsync("UPDATE MaterialExcerpt SET material_id = @mid WHERE id = @id",
                new { mid = newMaterialId, id = excerptId }); // 仅转挂；内容与 position_ref 原样保留
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerptId} 不存在，可能已被删除。");
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerptId, MaterialChangeKind.Updated));
    }

    // ============ 查询 ============

    /// <summary>
    /// 摘录列表查询：关键词对 title+content_text LIKE（摘录量级小不建 FTS，Modules/03 §8.2）、
    /// 标签过滤、仅收藏、限定素材、分页；排序=收藏置顶+创建时间倒序。
    /// </summary>
    public async Task<IReadOnlyList<ExcerptDto>> ListAsync(ExcerptQuery query, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var sql = new StringBuilder("SELECT e.* FROM MaterialExcerpt e WHERE 1=1");
        var tags = (query.TagNames ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            // 关键词 LIKE（参数化 + ESCAPE 转义，与素材检索同口径）
            var kw = EscapeLike(query.Keyword.Trim());
            sql.Append(" AND (e.title LIKE @kw ESCAPE '\\' OR e.content_text LIKE @kw ESCAPE '\\')");
            // 传参用占位后拼 %：Dapper 匿名对象在下方 new 中带 % 拼接
        }

        if (tags.Count > 0)
        {
            sql.Append(" AND e.id IN (SELECT l.excerpt_id FROM MaterialExcerptTagLink l JOIN MaterialTag t ON t.id = l.tag_id WHERE t.name IN @tags)");
        }

        if (query.FavoriteOnly == true)
        {
            sql.Append(" AND e.favorite = 1"); // 仅收藏视图（AD-048）
        }

        if (query.MaterialId is not null)
        {
            sql.Append(" AND e.material_id = @materialId"); // 限定素材（详情页摘录页签）
        }

        sql.Append(" ORDER BY e.favorite DESC, e.created_at DESC, e.id DESC LIMIT @limit OFFSET @offset");

        var keyword = string.IsNullOrWhiteSpace(query.Keyword) ? null : "%" + EscapeLike(query.Keyword.Trim()) + "%";
        var rows = await db.ReadAsync(async conn =>
            (await conn.QueryAsync<dynamic>(sql.ToString(), new
            {
                kw = keyword,
                tags,
                materialId = query.MaterialId,
                limit = query.Limit <= 0 ? 100 : query.Limit,
                offset = Math.Max(query.Offset, 0),
            })).ToList());

        var result = new List<ExcerptDto>(rows.Count);
        foreach (var row in rows)
        {
            result.Add(await MapExcerptAsync(db, row)); // 逐行补标签（摘录量级小，N+1 可接受）
        }

        return result;
    }

    // ============ 标签 / 收藏 ============

    /// <summary>给摘录挂标签（标签池与素材共用，不存在则自动创建；幂等）。</summary>
    /// <exception cref="MojingException">摘录不存在 → InvalidArgument；标签名为空 → InvalidArgument。</exception>
    public async Task LinkTagAsync(long excerptId, string tagName, CancellationToken ct)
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
                if (await conn.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM MaterialExcerpt WHERE id = @id", new { id = excerptId }) == 0)
                {
                    throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerptId} 不存在，可能已被删除。");
                }

                await conn.ExecuteAsync("INSERT OR IGNORE INTO MaterialTag (name, created_at) VALUES (@name, @now)", new { name, now });
                var tagId = await conn.ExecuteScalarAsync<long>("SELECT id FROM MaterialTag WHERE name = @name", new { name });
                await conn.ExecuteAsync("INSERT OR IGNORE INTO MaterialExcerptTagLink (excerpt_id, tag_id) VALUES (@excerptId, @tagId)",
                    new { excerptId, tagId }); // 幂等挂载（UNIQUE 兜底）
                tx.Commit();
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerptId, MaterialChangeKind.TagChanged));
    }

    /// <summary>给摘录摘标签（未挂载时静默返回，幂等）。</summary>
    public async Task UnlinkTagAsync(long excerptId, string tagName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return; // 空名无可摘除，幂等
        }

        var db = RequireOpenProject();
        var name = tagName.Trim();
        await db.WriteAsync(async conn =>
        {
            var tagId = await conn.ExecuteScalarAsync<long?>("SELECT id FROM MaterialTag WHERE name = @name", new { name });
            if (tagId is not null)
            {
                await conn.ExecuteAsync("DELETE FROM MaterialExcerptTagLink WHERE excerpt_id = @excerptId AND tag_id = @tagId",
                    new { excerptId, tagId }); // 仅解除关联，标签池保留
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerptId, MaterialChangeKind.TagChanged));
    }

    /// <summary>设置摘录收藏标记（素材与摘录独立收藏，AD-048）。</summary>
    public async Task SetFavoriteAsync(long excerptId, bool favorite, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            int rows = await conn.ExecuteAsync(
                "UPDATE MaterialExcerpt SET favorite = @fav, updated_at = @now WHERE id = @id",
                new { fav = favorite ? 1 : 0, now = DateTime.UtcNow.ToString("O"), id = excerptId });
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerptId} 不存在，可能已被删除。");
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(excerptId, MaterialChangeKind.Updated));
    }

    /// <summary>
    /// 构建摘录插入载荷（供 A03 抽屉整条插入）：TracingJson 含 excerptId/positionRef，
    /// originRef 取源素材快照（M0 §6：溯源批注保留 originRef 快照不失效）。
    /// </summary>
    /// <exception cref="MojingException">摘录不存在 → InvalidArgument；源素材已被删 → MaterialNotFound。</exception>
    public async Task<InsertPayload> BuildInsertPayloadAsync(long excerptId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var row = await db.ReadAsync(async conn =>
            await conn.QuerySingleOrDefaultAsync<dynamic>(
                "SELECT e.*, m.origin_ref AS origin_ref FROM MaterialExcerpt e JOIN Material m ON m.id = e.material_id WHERE e.id = @id",
                new { id = excerptId }));
        if (row is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"摘录 #{excerptId} 不存在，可能已被删除。");
        }

        // 溯源 JSON：摘录额外携带 excerptId/positionRef（Modules/03 §9.1 第 5 条快照语义）
        var tracing = JsonSerializer.Serialize(new
        {
            materialId = (long)row.material_id,
            excerptId = (long)row.id,
            title = (string)row.title,
            originRef = (string)row.origin_ref,
            positionRef = (string)row.position_ref,
            insertedAt = DateTime.UtcNow.ToString("O"),
        });

        return new InsertPayload((long)row.material_id, (string)row.title, (string)row.content_text,
            (string)row.origin_ref, tracing);
    }

    // ============ 内部工具 ============

    /// <summary>插入摘录行并广播（Create 两路共用出口）。</summary>
    private async Task<ExcerptDto> InsertAsync(long materialId, string title, string content, string positionRef, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var now = DateTime.UtcNow.ToString("O");
        var dto = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 单事务写摘录行
            try
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO MaterialExcerpt (material_id, title, content_text, position_ref, favorite, created_at, updated_at)
                    VALUES (@materialId, @title, @content, @positionRef, 0, @now, @now)
                    """,
                    new { materialId, title, content, positionRef, now });
                long id = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()"); // 同连接内取自增主键（同事务可见）
                tx.Commit();
                return new ExcerptDto(id, materialId, title, content, positionRef, false,
                    Array.Empty<string>(), now, now);
            }
            finally
            {
                await tx.DisposeAsync();
            }
        });

        WeakReferenceMessenger.Default.Send(new MaterialExcerptChangedMessage(dto.Id, MaterialChangeKind.Created));
        return dto;
    }

    /// <summary>读素材摘要行（选区截取来源校验用；不存在返回 null）。</summary>
    private async Task<(string Content, SourceType SourceType, string CreatedAtUtc)?> GetMaterialRowAsync(long materialId)
    {
        var db = RequireOpenProject();
        var row = await db.ReadAsync(async conn =>
            await conn.QuerySingleOrDefaultAsync<dynamic>(
                "SELECT content_text, source_type, created_at FROM Material WHERE id = @id", new { id = materialId }));
        if (row is null)
        {
            return null;
        }

        var sourceType = Enum.TryParse<SourceType>((string)row.source_type, out var parsed) ? parsed : SourceType.Manual;
        return ((string)row.content_text, sourceType, (string)row.created_at);
    }

    /// <summary>摘录行 + 标签组装为 DTO（动态行映射，列名对齐 Migrate_0001 MaterialExcerpt 表）。</summary>
    private async Task<ExcerptDto> MapExcerptAsync(ProjectDatabase db, dynamic row)
    {
        long id = (long)row.id;
        var tags = await db.ReadAsync(async conn => await LoadTagsAsync(conn, id));
        return new ExcerptDto(id, (long)row.material_id, (string)row.title, (string)row.content_text,
            (string)row.position_ref, (long)row.favorite == 1L, tags, (string)row.created_at, (string)row.updated_at);
    }

    /// <summary>读摘录标签名列表（标签池共用，按名称排序稳定输出）。</summary>
    private static async Task<IReadOnlyList<string>> LoadTagsAsync(SqliteConnection conn, long excerptId)
        => (await conn.QueryAsync<string>(
            "SELECT t.name FROM MaterialTag t JOIN MaterialExcerptTagLink l ON l.tag_id = t.id WHERE l.excerpt_id = @id ORDER BY t.name",
            new { id = excerptId })).ToList();

    /// <summary>
    /// position_ref 生成（A05 定稿语法 &lt;anchor&gt;[@&lt;start&gt;-&lt;end&gt;]）：
    /// anchor 随来源类型映射 txt:c1 / epub:s1 / pdf:p1 / clip:&lt;导入时刻&gt; / manual；
    /// start-end 为相对素材 content_text 的 UTF-16 char 索引（0 基）。
    /// </summary>
    private static string BuildPositionRef(SourceType sourceType, string createdAtUtc, int start, int end)
    {
        var anchor = sourceType switch
        {
            SourceType.Txt => "txt:c1",
            SourceType.Epub => "epub:s1",
            SourceType.Pdf => "pdf:p1",
            SourceType.Clipboard => $"clip:{createdAtUtc}",
            _ => "manual",
        };
        return $"{anchor}@{start}-{end}";
    }

    /// <summary>标题推导：首个非空行 ≤20 字；全空白首行回退"未命名摘录"。</summary>
    private static string DeriveTitle(string text)
    {
        int lineEnd = text.IndexOf('\n');
        var firstLine = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (firstLine.Length == 0)
        {
            return "未命名摘录";
        }

        return firstLine.Length <= MaxTitleChars ? firstLine : firstLine[..MaxTitleChars];
    }

    /// <summary>LIKE 通配符转义（% _ \），配合 ESCAPE '\\' 使用。</summary>
    private static string EscapeLike(string input)
        => input.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
