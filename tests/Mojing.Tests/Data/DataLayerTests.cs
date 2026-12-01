using System.IO.Compression;
using System.Text.Json.Nodes;
using Dapper;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Migrations;
using Mojing.Data.Services;
using Mojing.Data.Storage;
using Xunit;

namespace Mojing.Tests.Data;

/// <summary>
/// 数据底座测试宿主：每个用例独立临时数据根（AppPaths 显式注入），Dispose 时整体清理，用例间零串扰。
/// </summary>
internal sealed class DataTestHost : IDisposable
{
    /// <summary>本用例专属临时数据根（系统临时目录下，防测试并行互踩）。</summary>
    public string RootPath { get; }

    /// <summary>数据根提供方（显式根，跳过默认解析逻辑）。</summary>
    public AppPaths Paths { get; }

    /// <summary>项目生命周期服务（内部自带迁移管线/备份/偏好/操作日志子服务）。</summary>
    public ProjectService Projects { get; }

    /// <summary>迁移管线（迁移幂等性用例直接驱动）。</summary>
    public MigrationRunner Migrations { get; }

    private static readonly CancellationToken Ct = CancellationToken.None;

    public DataTestHost()
    {
        RootPath = Path.Combine(Path.GetTempPath(), $"mojing_tests_{Guid.NewGuid():N}");
        Paths = new AppPaths(RootPath);
        Projects = new ProjectService(Paths, new Mojing.Core.Diagnostics.FileLogWriter(Paths.LogsRoot));
        Migrations = new MigrationRunner();
    }

    /// <summary>清理整个临时数据根（测试残留零落盘）。</summary>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论（句柄偶发占用；目录在系统 temp 下可被系统清理）
        }
    }
}

/// <summary>
/// 数据底座核心用例（Quality/02 测试计划 TC-D01/D02/D05/B01）：
/// 建库迁移、迁移幂等、写事务原子性、备份恢复往返。
/// </summary>
public sealed class DataLayerTests
{
    /// <summary>
    /// TC-D01_FirstCreate：新建项目后 user_version==1、关键表齐全（≥20 张）、连接 foreign_keys=ON、种子行就位。
    /// </summary>
    [Fact]
    public async Task FirstCreate_ProducesSchemaV1WithAllTables()
    {
        using var host = new DataTestHost();

        var info = await host.Projects.CreateAsync("测试小说", CancellationToken.None);

        // 库文件与目录骨架就位（Security/03 §3：库 + attachments + backups）
        Assert.True(File.Exists(info.DbPath), "库文件应已创建");
        Assert.True(Directory.Exists(Path.Combine(Path.GetDirectoryName(info.DbPath)!, "attachments")), "attachments 目录应存在");
        Assert.True(Directory.Exists(Path.Combine(Path.GetDirectoryName(info.DbPath)!, "backups")), "backups 目录应存在");
        Assert.Equal(1, info.SchemaVersion);

        await using var db = new ProjectDatabase(info.DbPath);

        // user_version == 1（Database/05 §1）
        Assert.Equal(1, await db.ReadAsync(MigrationRunner.GetUserVersionAsync));

        // 关键表存在（Database/02 全表 + §10 新表 + FTS 虚表；计数 ≥20 达标即通过）
        var tables = (await db.ReadAsync(conn =>
            conn.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table'"))).ToList();
        Assert.True(tables.Count >= 20, $"表数量应 ≥20，实际 {tables.Count}");
        foreach (var table in new[]
                 {
                     "Project", "Volume", "Chapter", "ManuscriptVersion", "Annotation",
                     "Material", "MaterialExcerpt", "MaterialTag", "MaterialTagLink", "MaterialExcerptTagLink",
                     "Entry", "EntryAlias", "EntryFieldDefinition", "EntryFieldValue", "AssetFile",
                     "EntryImage", "EntryLink", "EntryRelation", "Mention",
                     "StoryEra", "StoryArc", "TimelineEvent", "TimelineEventLink",
                     "PlotCard", "CardLink", "Foreshadow", "ForeshadowEntryLink", "PlotCardEventLink",
                     "WritingGoal", "DailyWritingStat", "Preference", "BackupRecord", "OperationLog",
                     "EntryTag", "EntryTagLink", "material_fts", "entry_fts", "chapter_fts",
                 })
        {
            Assert.Contains(table, tables);
        }

        // 连接级 PRAGMA：外键开启（ProjectDatabase 初始化职责）
        Assert.Equal(1, await db.ReadAsync(conn => conn.ExecuteScalarAsync<int>("PRAGMA foreign_keys")));

        // 迁移只建结构；种子行由创建流程写入（Database/05 §2）
        Assert.Equal(1, await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Project")));
        Assert.Equal("测试小说",
            await db.ReadAsync(conn => conn.ExecuteScalarAsync<string>("SELECT name FROM Project LIMIT 1")));
        Assert.Equal(1L,
            await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>("SELECT id FROM WritingGoal LIMIT 1")));

        // 显式索引齐全（Database/04 §2 共 20 + Database/02 §10 新增 2 = 22 个）
        var indexes = (await db.ReadAsync(conn =>
            conn.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'idx_%'"))).ToList();
        Assert.Equal(22, indexes.Count);
    }

    /// <summary>
    /// TC-D02_MigrationIdempotent：对已是最新版本的库重复执行迁移管线，不报错、user_version 不变、对象数量不变。
    /// </summary>
    [Fact]
    public async Task MigrationRerun_IsIdempotent()
    {
        using var host = new DataTestHost();
        var info = await host.Projects.CreateAsync("幂等测试", CancellationToken.None);
        await using var db = new ProjectDatabase(info.DbPath);

        // 第一次重复执行（库已 v1）：应直接返回当前版本，无迁移动作
        var first = await db.WriteAsync(conn => host.Migrations.RunPendingAsync(conn, null, CancellationToken.None));
        Assert.Equal(1, first);

        // 基准对象计数（表 + 索引）
        var tableCount = await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'"));
        var indexCount = await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index'"));

        // 再次重复执行：user_version 不变、对象数量不变（不重复建表、不报错）
        var second = await db.WriteAsync(conn => host.Migrations.RunPendingAsync(conn, null, CancellationToken.None));
        Assert.Equal(1, second);
        Assert.Equal(tableCount, await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'")));
        Assert.Equal(indexCount, await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index'")));

        // 版本高于支持 → 拒绝并抛 DbVersionTooNew（Database/05 §5）
        var tooNew = await Assert.ThrowsAsync<MojingException>(() => db.ReadAsync(async conn =>
        {
            MigrationRunner.EnsureVersionSupported(99); // 模拟高版本库的裁决结果
            return 99;
        }));
        Assert.Equal(ErrorCode.DbVersionTooNew, tooNew.Code);
    }

    /// <summary>
    /// TC-D05_SaveTransactionAtomic：写 Chapter 中途异常 → 事务回滚，无半更新残留，连接可继续正常写入。
    /// </summary>
    [Fact]
    public async Task MidTransactionFailure_RollsBackCompletely()
    {
        using var host = new DataTestHost();
        var info = await host.Projects.CreateAsync("事务测试", CancellationToken.None);
        await using var db = new ProjectDatabase(info.DbPath);

        var now = DateTime.UtcNow.ToString("O"); // 库内时间戳统一 ISO-8601 UTC（AD-004）

        // 写事务中途抛异常：首条 INSERT 必须随之回滚（Security/02 §1 机制① 单事务）
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // BEGIN IMMEDIATE 写事务
            await conn.ExecuteAsync(
                "INSERT INTO Chapter (title, body_text, created_at, updated_at) VALUES (@title, @body, @now, @now)",
                new { title = "第一章", body = "半提交正文", now });
            await conn.ExecuteAsync(
                "UPDATE Project SET description = @d WHERE id = 1", new { d = "半提交更新" });
            throw new InvalidOperationException("模拟保存中途异常"); // 触发回滚
        }));

        // 回滚断言：Chapter 无半插入、Project 无半更新
        Assert.Equal(0L, await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Chapter")));
        Assert.Equal(string.Empty, await db.ReadAsync(conn =>
            conn.ExecuteScalarAsync<string>("SELECT description FROM Project WHERE id = 1")));

        // 回滚后连接仍可用：正常事务写入成功
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn);
            await conn.ExecuteAsync(
                "INSERT INTO Chapter (title, body_text, created_at, updated_at) VALUES (@title, @body, @now, @now)",
                new { title = "第一章", body = "完整正文", now });
            tx.Commit();
        });
        Assert.Equal(1L, await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Chapter")));
    }

    /// <summary>
    /// TC-B01_BackupRoundtrip：写入数据 → BackupNowAsync → RestoreAsync 到新目录 → Project 表/Preference 行数一致，
    /// 附件文件与 schema 版本随行还原。
    /// </summary>
    [Fact]
    public async Task BackupThenRestore_KeepsDataConsistent()
    {
        using var host = new DataTestHost();
        var info = await host.Projects.CreateAsync("备份测试", CancellationToken.None);
        await host.Projects.OpenAsync(info.DbPath, CancellationToken.None); // 打开后各服务才有当前库

        // ---- 写入少量数据：2 条 Preference + 1 章 + 1 个附件文件 ----
        await host.Projects.Preferences.SetAsync("test.key1", "值一", CancellationToken.None);
        await host.Projects.Preferences.SetAsync("test.key2", "值二", CancellationToken.None);
        var now = DateTime.UtcNow.ToString("O");
        await using (var db = new ProjectDatabase(info.DbPath))
        {
            await db.WriteAsync(async conn =>
            {
                await using var tx = ProjectDatabase.BeginImmediate(conn);
                await conn.ExecuteAsync(
                    "INSERT INTO Chapter (title, body_text, word_count, created_at, updated_at) VALUES (@t, @b, 2, @now, @now)",
                    new { t = "第一章", b = "正文", now });
                tx.Commit();
            });
        }
        var attachmentsDir = AppPaths.GetAttachmentsDirectory(Path.GetDirectoryName(info.DbPath)!);
        Directory.CreateDirectory(Path.Combine(attachmentsDir, "ab"));
        await File.WriteAllTextAsync(Path.Combine(attachmentsDir, "ab", "abcd1234.png"), "fake-png",
            CancellationToken.None);

        // ---- 立即备份（Manual；VACUUM INTO + ZIP + manifest 流程）----
        var backup = await host.Projects.Backup.BackupNowAsync(BackupType.Manual, CancellationToken.None);
        Assert.True(backup.Success, $"备份应成功：{backup.Message}");
        Assert.NotNull(backup.FilePath);
        Assert.False(string.IsNullOrEmpty(backup.Sha256));
        Assert.True(backup.SizeBytes > 0);
        Assert.EndsWith(".chajian.bak", backup.FilePath); // Database/06 §1 命名规则

        // 备份登记行应存在（BackupRecord status='Ok'）
        var listed = await host.Projects.Backup.ListAsync(CancellationToken.None);
        Assert.Contains(listed, r => r.Id > 0 && r.FileExists);

        // ---- 恢复到新目录（原项目不动）----
        var restoreTarget = Path.Combine(host.RootPath, "restored_target");
        await host.Projects.Backup.RestoreAsync(backup.FilePath!, restoreTarget, CancellationToken.None);

        // 恢复出的库：Project 行数 / Preference 行数 / 章节数 / schema 版本 / 附件文件逐项一致
        var restoredDbPath = Path.Combine(restoreTarget, "备份测试.chajian");
        Assert.True(File.Exists(restoredDbPath), "恢复后的库文件应存在");
        await using var restored = new ProjectDatabase(restoredDbPath);
        Assert.Equal(1L, await restored.ReadAsync(c => c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Project")));
        Assert.Equal(2L, await restored.ReadAsync(c => c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Preference")));
        Assert.Equal(1L, await restored.ReadAsync(c => c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Chapter")));
        Assert.Equal(1, await restored.ReadAsync(MigrationRunner.GetUserVersionAsync));
        Assert.True(File.Exists(Path.Combine(restoreTarget, "attachments", "ab", "abcd1234.png")),
            "附件文件应随备份还原");
    }

    /// <summary>
    /// RemoveRecentAsync 契约（本轮 Core 新增接口）：移除已登记条目后列表不再包含；
    /// 未登记路径与同路径重复移除均静默成功（幂等，不抛错、不写坏 recents.json）。
    /// </summary>
    [Fact]
    public async Task RemoveRecentAsync_RemovesEntryAndIsIdempotent()
    {
        using var host = new DataTestHost();
        var info = await host.Projects.CreateAsync("最近移除测试", CancellationToken.None);
        await host.Projects.OpenAsync(info.DbPath, CancellationToken.None); // 打开即登记最近列表

        // 移除前：条目在列（Create/Open 两步 PinRecent 登记）
        Assert.Contains(await host.Projects.GetRecentAsync(CancellationToken.None),
            r => string.Equals(r.DbPath, info.DbPath, StringComparison.OrdinalIgnoreCase));

        await host.Projects.RemoveRecentAsync(info.DbPath, CancellationToken.None); // 移除
        Assert.DoesNotContain(await host.Projects.GetRecentAsync(CancellationToken.None),
            r => string.Equals(r.DbPath, info.DbPath, StringComparison.OrdinalIgnoreCase));

        // 幂等：同路径再次移除、未登记路径移除均静默成功
        await host.Projects.RemoveRecentAsync(info.DbPath, CancellationToken.None);
        await host.Projects.RemoveRecentAsync(Path.Combine(host.RootPath, "未登记.chajian"), CancellationToken.None);
        Assert.Empty(await host.Projects.GetRecentAsync(CancellationToken.None)); // 列表保持空（无脏条目回写）
    }

    /// <summary>
    /// TC-B04_ManifestTamperRejected：备份 → 手工篡改包内 manifest.json 的 project.chajian sha256 →
    /// RestoreAsync 在"逐文件 SHA-256 校验"步中止（RestoreFailed），当前项目数据零触碰（两阶段还原未开始即拒）。
    /// </summary>
    [Fact]
    public async Task TamperedManifest_IsRejectedAndCurrentProjectUntouched()
    {
        using var host = new DataTestHost();
        var info = await host.Projects.CreateAsync("篡改测试", CancellationToken.None);
        await host.Projects.OpenAsync(info.DbPath, CancellationToken.None);

        // 写入一行业务数据作为"当前项目未变"的判据
        await using (var db = new ProjectDatabase(info.DbPath))
        {
            await db.WriteAsync(conn => conn.ExecuteAsync(
                "INSERT INTO Chapter (title, body_text, created_at, updated_at) VALUES ('原章节', '原正文', @now, @now)",
                new { now = DateTime.UtcNow.ToString("O") }));
        }

        var backup = await host.Projects.Backup.BackupNowAsync(BackupType.Manual, CancellationToken.None);
        Assert.True(backup.Success, $"备份应成功：{backup.Message}");

        // ---- 手工篡改备份包内 manifest.json：库快照 sha256（files[0] 与 db_file 字段）改为全 0 ----
        await TamperManifestSha256Async(backup.FilePath!);

        // ---- 恢复（覆盖当前项目，targetDir=null）：哈希校验必须先于任何落位动作中止 ----
        var ex = await Assert.ThrowsAsync<MojingException>(
            () => host.Projects.Backup.RestoreAsync(backup.FilePath!, null, CancellationToken.None));
        Assert.Equal(ErrorCode.RestoreFailed, ex.Code); // Database/06 §6 第 4 步：任一文件哈希不符即 RestoreFailed
        Assert.Contains("与清单不一致", ex.UserMessage); // 话术指向"包可能已损坏"

        // 当前项目数据未变：原章节行原样存在（篡改只发生在暂存校验段，未进入覆盖流程）
        await using var checkDb = new ProjectDatabase(info.DbPath);
        Assert.Equal(1L, await checkDb.ReadAsync(c => c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Chapter")));
        Assert.Equal("原正文",
            await checkDb.ReadAsync(c => c.ExecuteScalarAsync<string>("SELECT body_text FROM Chapter LIMIT 1")));
    }

    /// <summary>
    /// 篡改备份包 manifest.json（ZipArchive Update 模式：读旧条目 → 改 sha256 → 删旧写新），
    /// 模拟"包被改动但容器结构仍合法"的场景；改写 files[0]（=库快照）与 db_file 两处 sha256。
    /// </summary>
    private static async Task TamperManifestSha256Async(string backupPath)
    {
        const string zeroSha = "0000000000000000000000000000000000000000000000000000000000000000";
        using var zipStream = new FileStream(backupPath, FileMode.Open, FileAccess.ReadWrite);
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")
            ?? throw new InvalidOperationException("备份包缺少 manifest.json，样本构造有误");

        string tampered;
        using (var reader = new StreamReader(entry.Open()))
        {
            var node = JsonNode.Parse(await reader.ReadToEndAsync())
                ?? throw new InvalidOperationException("manifest.json 解析失败，样本构造有误");
            node["files"]![0]!["sha256"] = zeroSha; // files[] 首条=库快照（恢复校验唯一依据）
            node["db_file"]!["sha256"] = zeroSha;   // 主清单字段同步改写，确保哈希校验必然首处命中
            tampered = node.ToJsonString();
        }

        entry.Delete(); // Update 模式改写条目 = 删除旧条目 + 写入篡改后的同名条目
        var newEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
        await using (var writer = new StreamWriter(newEntry.Open()))
        {
            await writer.WriteAsync(tampered);
        }
    }
}
