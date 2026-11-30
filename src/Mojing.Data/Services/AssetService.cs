using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Dtos;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories;
using SkiaSharp;

namespace Mojing.Data.Services;

/// <summary>
/// 资源文件服务（IAssetService 实现，AD-035/067）：attachments/ 资源的 sha256 内容寻址导入、去重复用、
/// 缩略图生成（256px 长边 JPEG q85）、宽高读取与孤儿清理。
/// 所属 Mojing.Data；被 EntryService（图片集导入/移除）与数据管理页（孤儿清理）消费。
/// </summary>
/// <remarks>
/// 引用计数纪律（Modules/04 §6.4）：新增资源 ref_count=1、命中复用 ref_count+1（随导入事务写入），
/// 引用方（EntryImage 行）删除时由 EntryService 同事务 ref_count−1；归 0 即孤儿，仅用户确认后经
/// DeleteIfUnreferencedAsync 物理删除文件与登记行——本服务绝不主动清理被引用资源。
/// 缩略图生成失败（损坏/解码失败）不阻断登记：thumb_rel_path 置空，UI 显示占位图（Modules/04 §6.2）。
/// </remarks>
public sealed class AssetService : IAssetService
{
    /// <summary>导入格式白名单（小写扩展名；AD-067：bmp 不支持，v1 拒绝并提示转存）。</summary>
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    { "png", "jpg", "jpeg", "webp", "gif" };

    /// <summary>单图字节上限：20MB（AD-067）。</summary>
    private const long MaxFileBytes = 20 * 1024 * 1024;

    /// <summary>缩略图长边像素（AD-067）。</summary>
    private const int ThumbLongEdge = 256;

    /// <summary>缩略图 JPEG 质量（AD-067）。</summary>
    private const int ThumbQuality = 85;

    private readonly IProjectDbProvider _provider; // 当前项目库（未打开时方法抛 InvalidArgument）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    public AssetService(IProjectDbProvider provider)
    {
        _provider = provider;
    }

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>项目 attachments/ 绝对目录（相对项目库文件所在目录，Security/03 §4；rel_path 相对此目录）。</summary>
    private static string AttachmentsRoot(ProjectDatabase db)
        => Path.Combine(Path.GetDirectoryName(db.DbPath)!, "attachments");

    /// <inheritdoc />
    public async Task<AssetDto> ImportAsync(int projectId, string sourcePath, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // ---- ① 输入校验：项目行存在 / 源文件存在 / 扩展名白名单 / 大小上限（AD-067 逐项拒绝）----
        var projectExists = await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Project WHERE id = @projectId", new { projectId }));
        if (projectExists == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"项目 #{projectId} 不存在，无法导入资源。");
        }
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new MojingException(ErrorCode.AssetMissing, $"源文件不存在或不可读：{sourcePath}");
        }
        var ext = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext))
        {
            throw new MojingException(ErrorCode.InvalidArgument,
                $"不支持的图片格式「{ext}」，仅支持 png/jpg/jpeg/webp/gif（bmp 请先转存为受支持格式）。");
        }
        var sourceInfo = new FileInfo(sourcePath);
        if (sourceInfo.Length > MaxFileBytes)
        {
            throw new MojingException(ErrorCode.InvalidArgument,
                $"图片超过 20MB 上限（实际 {sourceInfo.Length / 1024 / 1024}MB），请压缩后再导入。");
        }

        // ---- ② 计算 sha256（流式指纹，内容寻址去重键）----
        string sha256;
        await using (var fs = File.OpenRead(sourcePath))
        {
            sha256 = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant(); // 统一小写十六进制
        }

        var attachmentsDir = AttachmentsRoot(db);
        var relDir = sha256[..2]; // 分片目录：sha 前 2 位（AD-067）
        var relPath = $"{relDir}/{sha256}.{ext}";

        // ---- ③ 读宽高 + 生成缩略图（先落盘后登记：物理文件就绪再写库，避免登记行悬空指向缺失文件）----
        var (width, height, thumbRelPath) = await DecodeAndWriteThumbAsync(sourcePath, attachmentsDir, sha256);

        // 目标原图落位：复制进 attachments/<sha 前 2 位>/（导入完成即与原文件脱钩，Modules/04 §6.1）
        var destPath = Path.Combine(attachmentsDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        if (!File.Exists(destPath))
        {
            File.Copy(sourcePath, destPath, overwrite: false); // 不覆盖：同内容物理文件唯一
        }

        // ---- ④ 单事务登记：命中已有 sha256 → ref_count+1 复用；否则 INSERT AssetFile（ref_count=1）----
        var dto = await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 资源登记单事务（Security/02 §1）
            try
            {
                var existing = await conn.QuerySingleOrDefaultAsync<(long Id, long RefCount)>(
                    "SELECT id, ref_count FROM AssetFile WHERE sha256 = @sha256", new { sha256 }, tx); // sha256 唯一索引点查
                if (existing != default((long, long)))
                {
                    // 同内容资源复用：仅引用计数 +1，不重复落盘（Modules/04 §6.1 内容寻址去重）
                    await conn.ExecuteAsync(
                        "UPDATE AssetFile SET ref_count = ref_count + 1 WHERE id = @id",
                        new { id = existing.Id }, tx);
                    tx.Commit();
                    return await ReadAssetAsync(conn, existing.Id); // 复用后回读完整行（含既有宽高/缩略图）
                }

                await conn.ExecuteAsync(
                    """
                    INSERT INTO AssetFile (rel_path, sha256, byte_size, width, height, thumb_rel_path, ref_count, created_at)
                    VALUES (@relPath, @sha256, @byteSize, @width, @height, @thumbRelPath, 1, @now)
                    """,
                    new
                    {
                        relPath, sha256, byteSize = sourceInfo.Length, width, height, thumbRelPath,
                        now = ChapterRepository.UtcNowIso(),
                    }, tx);
                var newId = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid()", null, tx); // 主键回读（同事务内）
                tx.Commit();
                return await ReadAssetAsync(conn, newId);
            }
            catch (Exception ex) when (ex is not MojingException)
            {
                // 第三方异常转译为中文话术（Architecture/06）；事务随 using 回滚，物理文件由下方清理
                throw new MojingException(ErrorCode.ConcurrencyConflict, "资源登记失败：数据库写入未完成，请稍后重试。", ex);
            }
        });

        return dto;
    }

    /// <summary>
    /// 读取原图宽高并落盘缩略图（SkiaSharp 解码；失败返回 (null, null, null) 不阻断登记，Modules/04 §6.2）。
    /// </summary>
    /// <returns>(宽, 高, 缩略图相对路径)；解码失败时宽高为 null、缩略图为 null。</returns>
    private static async Task<(int? Width, int? Height, string? ThumbRelPath)> DecodeAndWriteThumbAsync(
        string sourcePath, string attachmentsDir, string sha256)
    {
        try
        {
            // Skia 解码（一次性读入；20MB 上限内的图片内存可控）
            using var bitmap = SKBitmap.Decode(sourcePath);
            if (bitmap is null)
            {
                return (null, null, null); // 损坏/无法解码：登记照常，缩略图置空
            }

            var width = bitmap.Width;
            var height = bitmap.Height;

            // 长边缩放到 256px（短边等比；小于 256 的图不放大）
            var longEdge = Math.Max(width, height);
            var scale = longEdge > ThumbLongEdge ? (double)ThumbLongEdge / longEdge : 1.0;
            var thumbWidth = Math.Max(1, (int)Math.Round(width * scale));
            var thumbHeight = Math.Max(1, (int)Math.Round(height * scale));
            var thumbRelPath = $"thumbs/{sha256[..2]}/{sha256}_t.jpg"; // 相对 attachments/ 的完整相对路径（Modules/04 §6.1 + AD-067）

            using var resized = bitmap.Resize(new SKImageInfo(thumbWidth, thumbHeight), SKFilterQuality.Medium); // 长边缩放（双线性档位）
            using var image = (resized ?? bitmap).Encode(SKEncodedImageFormat.Jpeg, ThumbQuality); // JPEG q85（AD-067）
            if (image is null)
            {
                return (width, height, null); // 编码失败：原图登记有效，缩略图置空
            }

            var thumbPath = Path.Combine(attachmentsDir, thumbRelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(thumbPath)!);
            await using var thumbStream = File.Create(thumbPath); // 缩略图磁盘文件即缓存，一次生成永久复用
            image.SaveTo(thumbStream);                            // SKData 同步写盘（缩略图 ≤256px，IO 可忽略）
            return (width, height, thumbRelPath);
        }
        catch (IOException)
        {
            return (null, null, null); // 磁盘异常：不阻断登记（与解码失败同口径）
        }
    }

    /// <summary>按主键回读资源行（导入事务提交后取最终状态；行缺失抛 AssetMissing）。</summary>
    private static async Task<AssetDto> ReadAssetAsync(SqliteConnection conn, long assetId)
    {
        var row = await conn.QuerySingleOrDefaultAsync<(long Id, string RelPath, string Sha256, long ByteSize,
            long? Width, long? Height, string? ThumbRelPath, long RefCount, string CreatedAt)>(
            "SELECT id, rel_path, sha256, byte_size, width, height, thumb_rel_path, ref_count, created_at " +
            "FROM AssetFile WHERE id = @assetId", new { assetId });
        if (row == default((long, string, string, long, long?, long?, string?, long, string)))
        {
            throw new MojingException(ErrorCode.AssetMissing, $"资源 #{assetId} 登记失败（行缺失）。");
        }

        return new AssetDto(row.Id, row.RelPath, row.Sha256, row.ByteSize,
            row.Width is null ? null : (int)row.Width, row.Height is null ? null : (int)row.Height,
            row.ThumbRelPath, row.RefCount, ChapterRepository.ParseUtc(row.CreatedAt));
    }

    /// <inheritdoc />
    public async Task<AssetDto?> GetAsync(long assetId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var row = await db.ReadAsync(conn =>
            conn.QuerySingleOrDefaultAsync<(long Id, string RelPath, string Sha256, long ByteSize,
                long? Width, long? Height, string? ThumbRelPath, long RefCount, string CreatedAt)?>(
                "SELECT id, rel_path, sha256, byte_size, width, height, thumb_rel_path, ref_count, created_at " +
                "FROM AssetFile WHERE id = @assetId", new { assetId }));
        if (row is null || row == default((long, string, string, long, long?, long?, string?, long, string)))
        {
            return null; // 不存在返回 null（展示层处理）
        }

        var r = row.Value;
        return new AssetDto(r.Id, r.RelPath, r.Sha256, r.ByteSize,
            r.Width is null ? null : (int)r.Width, r.Height is null ? null : (int)r.Height,
            r.ThumbRelPath, r.RefCount, ChapterRepository.ParseUtc(r.CreatedAt));
    }

    /// <inheritdoc />
    /// <remarks>步骤：读行校验 ref_count=0 → 单事务删登记行 → 事务外物理删除原图与缩略图（缺失忽略）。</remarks>
    public async Task DeleteIfUnreferencedAsync(long assetId, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // 前置校验：行存在且确为孤儿（ref_count=0）；被引用资源拒绝删除（Modules/04 §6.4 绝不自动删）
        var row = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<(string RelPath, string? ThumbRelPath, long RefCount)?>(
            "SELECT rel_path, thumb_rel_path, ref_count FROM AssetFile WHERE id = @assetId", new { assetId }));
        if (row is null)
        {
            throw new MojingException(ErrorCode.AssetMissing, $"资源 #{assetId} 不存在，可能已被清理。");
        }
        if (row.Value.RefCount != 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument,
                $"资源仍被 {row.Value.RefCount} 处引用，禁止删除；请先移除引用后再执行孤儿清理。");
        }

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 删除登记行单事务
            await conn.ExecuteAsync("DELETE FROM AssetFile WHERE id = @assetId", new { assetId }, tx);
            tx.Commit();
        });

        // 事务外物理删除：原图 + 缩略图（文件缺失/占用仅忽略，登记行已删不影响一致性）
        var attachmentsDir = AttachmentsRoot(db);
        foreach (var rel in new[] { row.Value.RelPath, row.Value.ThumbRelPath })
        {
            if (string.IsNullOrEmpty(rel))
            {
                continue; // 无缩略图/空路径跳过
            }
            try
            {
                var path = Path.Combine(attachmentsDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // 物理文件删除失败（占用/权限）：登记行已删，残留文件由下次孤儿清理兜底
            }
        }
    }
}
