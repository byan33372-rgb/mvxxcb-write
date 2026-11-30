using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Migrations;
using Mojing.Data.Storage;

namespace Mojing.Data.Services;

/// <summary>
/// 备份与恢复服务（IBackupService 实现；Database/06 全流程 + AD-051 红线）。
/// 主要职责：VACUUM INTO 一致性快照 + attachments 整树 + manifest.json 打包为 ZIP 落位 backups/；
/// 恢复走"解压暂存 → 验 manifest → 逐文件 SHA-256 → 库校验 → 两阶段还原 → foreign_key_check"。
/// 所属 Mojing.Data；被 ProjectService（迁移前/恢复前备份）与数据管理页调用。
/// </summary>
/// <remarks>
/// 硬红线（AD-051）：备份必须用 SQLite 官方一致性方式（VACUUM INTO 主方案），禁止直接复制正在写入的库文件；
/// 产物只能是 ZIP 容器（project.chajian + attachments/… + manifest.json），落位前用户看不到不完整备份。
/// manifest.json 字段权威定义见 Database/06 §1.1（JSON 无注释格式，字段说明以该文档与本类 DTO 为准）。
/// </remarks>
public sealed class BackupService : IBackupService
{
    /// <summary>备份保留份数上限（Database/06 §5：默认 20 份，可配置留待设置页接入）。</summary>
    private const int MaxKeepBackups = 20;

    /// <summary>manifest 清单格式版本（v1=1；恢复端不识别即拒绝，Database/06 §1.1）。</summary>
    private const int ManifestVersion = 1;

    private readonly IProjectDbProvider _provider;            // 当前项目库
    private readonly AppPaths _paths;                          // 数据根（tmp/ 定位）
    private readonly IOperationLogService _opLog;              // 操作日志（成功/失败均记）
    private readonly ILogWriter _log;                          // 应用日志
    private readonly IProjectSessionController? _session;      // 覆盖式恢复前关闭当前项目（可空：独立使用场景）

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="paths">数据根提供方。</param>
    /// <param name="opLog">操作日志服务。</param>
    /// <param name="log">应用日志器。</param>
    /// <param name="session">项目会话控制器（覆盖式恢复需要先释放库句柄；缺省时覆盖恢复抛 RestoreFailed）。</param>
    public BackupService(IProjectDbProvider provider, AppPaths paths, IOperationLogService opLog, ILogWriter log,
        IProjectSessionController? session = null)
    {
        _provider = provider;
        _paths = paths;
        _opLog = opLog;
        _log = log;
        _session = session;
    }

    /// <summary>软件版本号（Directory.Build.props 单一来源；写入 manifest.app_version 仅作展示排查，Database/06 §9）。</summary>
    private static string AppVersion => typeof(BackupService).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    // ============ manifest.json DTO（字段名经 SnakeCaseLower 序列化为 Database/06 §1.1 权威命名） ============

    private sealed record BackupManifest(
        [property: JsonPropertyName("manifest_version")] int ManifestVersion,
        [property: JsonPropertyName("project_id")] long ProjectId,
        [property: JsonPropertyName("project_name")] string ProjectName,
        [property: JsonPropertyName("backed_up_at")] DateTime BackedUpAt,      // ISO-8601 UTC
        [property: JsonPropertyName("app_version")] string AppVersion,
        [property: JsonPropertyName("schema_version")] int SchemaVersion,      // 库 user_version
        [property: JsonPropertyName("db_file")] ManifestDbFile DbFile,
        [property: JsonPropertyName("attachment_count")] int AttachmentCount,
        [property: JsonPropertyName("attachment_total_bytes")] long AttachmentTotalBytes,
        [property: JsonPropertyName("files")] List<ManifestFileEntry> Files);

    private sealed record ManifestDbFile(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size_bytes")] long SizeBytes,
        [property: JsonPropertyName("sha256")] string Sha256);

    private sealed record ManifestFileEntry(
        [property: JsonPropertyName("path")] string Path,      // 容器内相对路径，'/' 分隔
        [property: JsonPropertyName("size_bytes")] long SizeBytes,
        [property: JsonPropertyName("sha256")] string Sha256);

    /// <summary>manifest 反序列化选项：大小写不敏感匹配权威 snake_case 字段，缺失字段由校验逻辑逐项裁决。</summary>
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 立即执行一次备份（Manual/AutoExit/PreMigration/PreRestore 四类共用入口）。
    /// 流程：VACUUM INTO 临时库 → 收集 attachments → 写 manifest.json（逐文件 SHA-256）→ 容器复核 → 原子落位 backups/ →
    /// 写 BackupRecord → 滚动清理超限旧份。任何一步失败清理临时件并返回失败结果，不留半份备份。
    /// </summary>
    /// <param name="type">备份类型（决定 BackupRecord.backup_type 与清理策略）。</param>
    /// <returns>备份结果（失败时 FilePath/Sha256 为 null，Message 含中文原因）。</returns>
    /// <exception cref="MojingException">未打开项目（InvalidArgument）。</exception>
    public async Task<BackupResult> BackupNowAsync(BackupType type, CancellationToken ct)
    {
        var db = _provider.Current;
        if (db is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开项目，无法备份。");
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var projectDir = Path.GetDirectoryName(db.DbPath)!;
        var backupsDir = AppPaths.GetBackupsDirectory(projectDir);
        var attachmentsDir = AppPaths.GetAttachmentsDirectory(projectDir);

        // 备份命名取库内 Project.name（Database/06 §1），清洗为安全文件名
        var projectName = await db.ReadAsync(async conn =>
            await conn.QuerySingleOrDefaultAsync<string>("SELECT name FROM Project LIMIT 1"))
            ?? Path.GetFileNameWithoutExtension(db.DbPath);
        var safeName = AppPaths.SanitizeProjectName(projectName);
        if (safeName.Length == 0)
        {
            safeName = "项目"; // 极端情况：项目名清洗后为空，回落通用名
        }

        var tmpZip = Path.Combine(_paths.TmpRoot, $"backup_{Guid.NewGuid():N}.tmp");          // 临时容器（步骤 1）
        var tmpVacuum = Path.Combine(_paths.TmpRoot, $"backup_vacuum_{Guid.NewGuid():N}.tmp"); // VACUUM INTO 快照（步骤 2）

        try
        {
            // ---- 步骤 2：VACUUM INTO 生成库一致性快照（AD-051 主方案；WAL 下不中断业务、不含 -wal 残留）----
            // 目标路径必须不存在（SQLite 约束，Guid 命名保证）；参数化传入路径
            await db.ReadAsync(async conn =>
                await conn.ExecuteAsync("VACUUM INTO @vacuumPath", new { vacuumPath = tmpVacuum }));
            if (!File.Exists(tmpVacuum))
            {
                throw new MojingException(ErrorCode.BackupFailed, "数据库快照生成失败，请稍后重试。");
            }

            // ---- 步骤 3/4：收集附件清单与逐文件哈希（manifest 逐文件 SHA-256 为恢复校验唯一依据）----
            var dbSha256 = await ComputeFileSha256Async(tmpVacuum, ct);
            var dbSize = new FileInfo(tmpVacuum).Length;
            var fileEntries = new List<ManifestFileEntry> { new("project.chajian", dbSize, dbSha256) }; // files[] 首条=库快照

            var attachmentCount = 0;
            var attachmentTotalBytes = 0L;
            if (Directory.Exists(attachmentsDir))
            {
                foreach (var absPath in Directory.EnumerateFiles(attachmentsDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    // 容器内路径一律 '/' 分隔（Database/06 §9），与 AssetFile.rel_path 完全一致
                    var relPath = Path.GetRelativePath(attachmentsDir, absPath).Replace('\\', '/');
                    fileEntries.Add(new ManifestFileEntry(relPath, new FileInfo(absPath).Length,
                        await ComputeFileSha256Async(absPath, ct)));
                    attachmentCount++;
                    attachmentTotalBytes += new FileInfo(absPath).Length;
                }
            }

            var manifest = new BackupManifest(
                ManifestVersion,
                await db.ReadAsync(conn => conn.ExecuteScalarAsync<long?>("SELECT id FROM Project LIMIT 1")) ?? 0,
                projectName,
                DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc), // backed_up_at 一律 UTC（Database/06 §1）
                AppVersion,
                await db.ReadAsync(MigrationRunner.GetUserVersionAsync),
                new ManifestDbFile("project.chajian", dbSize, dbSha256),
                attachmentCount,
                attachmentTotalBytes,
                fileEntries);

            // ---- 步骤 5：逐成员写入 ZIP 容器（临时文件 CreateNew，Guid 命名无冲突）----
            using (var zipStream = new FileStream(tmpZip, FileMode.CreateNew))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                // 库快照成员
                var dbEntry = zip.CreateEntry("project.chajian", CompressionLevel.Optimal);
                await using (var entryStream = dbEntry.Open())
                await using (var source = new FileStream(tmpVacuum, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await source.CopyToAsync(entryStream, ct);
                }

                // 附件整树（含缩略图，目录结构保持相对路径）
                foreach (var file in fileEntries.Where(f => f.Path != "project.chajian"))
                {
                    var entry = zip.CreateEntry(file.Path, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await using var source = new FileStream(
                        Path.Combine(attachmentsDir, file.Path.Replace('/', Path.DirectorySeparatorChar)),
                        FileMode.Open, FileAccess.Read, FileShare.Read); // FileShare.Read：允许导入并发读到瞬时状态
                    await source.CopyToAsync(entryStream, ct);
                }

                // manifest 由内存组装后一次性写入，写入后不再修改（Database/06 §1.1）
                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using (var entryStream = manifestEntry.Open())
                await using (var writer = new StreamWriter(entryStream))
                {
                    await writer.WriteAsync(JsonSerializer.Serialize(manifest, ManifestJsonOptions).AsMemory(), ct);
                }
            }

            // ---- 步骤 6：容器复核（Database/06 §3 第 6 步：成员计数一致 + 内嵌库 quick_check 必须 ok）----
            await VerifyContainerAsync(tmpZip, fileEntries.Count + 1, ct); // +1=manifest.json 自身

            var containerSha256 = await ComputeFileSha256Async(tmpZip, ct); // 容器整体哈希（双保险：整体+逐文件）
            var containerSize = new FileInfo(tmpZip).Length;

            // ---- 步骤 7：原子改名落位 backups/（同卷 rename；时间戳为本地时间便于用户识别）----
            Directory.CreateDirectory(backupsDir);
            var finalName = $"{safeName}_backup_{DateTime.Now:yyyyMMdd_HHmmss}";
            var seq = 2;
            while (File.Exists(Path.Combine(backupsDir, finalName + ".chajian.bak")))
            {
                finalName = $"{safeName}_backup_{DateTime.Now:yyyyMMdd_HHmmss}_{seq}"; // 同一秒多次备份追加 _2 序号
                seq++;
                if (seq > 99)
                {
                    throw new MojingException(ErrorCode.BackupFailed, "同秒备份冲突过多，请稍后重试。");
                }
            }
            var placedPath = Path.Combine(backupsDir, finalName + ".chajian.bak");
            File.Move(tmpZip, placedPath); // 同卷原子 rename 落位

            // ---- 步骤 8：事务内插入 BackupRecord（登记与文件共存亡：登记失败删已落位文件）----
            try
            {
                await db.WriteAsync(async conn =>
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO BackupRecord (backup_type, file_path, file_sha256, file_size, status, note, created_at)
                        VALUES (@type, @filePath, @sha256, @size, 'Ok', '', @createdAt)
                        """,
                        new
                        {
                            type = type.ToString(),                 // 枚举名文本（TEXT CHECK 锁定四值）
                            filePath = finalName + ".chajian.bak",   // backups/ 内文件名（相对定位，跨机迁移不失配）
                            sha256 = containerSha256,               // 容器整体 SHA-256（十六进制小写）
                            size = containerSize,
                            createdAt = DateTime.UtcNow.ToString("O"),
                        });
                });
            }
            catch (Exception ex)
            {
                TryDeleteFileQuiet(placedPath); // 登记失败：删除已落位备份，二者共存亡
                throw new MojingException(ErrorCode.BackupFailed, "备份登记失败，已回滚本次备份。", ex);
            }

            // ---- 步骤 9：滚动清理超限旧份（保留最近 20 份 + 类型保护）----
            var cleaned = await CleanupRetentionAsync(db, backupsDir, ct);

            sw.Stop();
            await _opLog.LogAsync(OpCategory.Backup, "Backup", null, "Backup",
                $"{type} 备份成功，大小 {containerSize / 1024.0 / 1024.0:F1} MB，用时 {sw.Elapsed.TotalSeconds:F1}s"
                + (cleaned > 0 ? $"，清理旧备份 {cleaned} 份" : ""), ct); // 备份成功必记（Security/02 §6）
            return new BackupResult(true, placedPath, containerSha256, containerSize,
                $"备份成功，用时 {sw.Elapsed.TotalSeconds:F1}s");
        }
        catch (OperationCanceledException)
        {
            await _opLog.LogAsync(OpCategory.Backup, "Backup", null, "Backup", "备份已取消", CancellationToken.None);
            throw; // 取消按异步纪律原样上抛（临时件由 finally 清理）
        }
        catch (MojingException ex)
        {
            _log.Error("Backup", $"备份失败：{ex.UserMessage}", ex);
            await _opLog.LogAsync(OpCategory.Backup, "Backup", null, "Backup",
                $"备份失败：{ex.UserMessage}", CancellationToken.None); // 备份失败必记
            return new BackupResult(false, null, null, 0, ex.UserMessage);
        }
        catch (Exception ex)
        {
            _log.Error("Backup", "备份失败（未分类异常）", ex);
            await _opLog.LogAsync(OpCategory.Backup, "Backup", null, "Backup",
                "备份失败，请稍后重试", CancellationToken.None);
            return new BackupResult(false, null, null, 0, $"备份失败：{ex.Message}。请稍后重试，或检查磁盘空间。");
        }
        finally
        {
            TryDeleteFileQuiet(tmpVacuum); // 完成后立即校验并移入 ZIP，失败即删（Database/06 §2）
            TryDeleteFileQuiet(tmpZip);    // 落位成功时此文件已不存在（Move），失败路径兜底清理
        }
    }

    /// <summary>
    /// 列出备份历史（BackupRecord 全部状态行 + 磁盘存在性标记，按 CreatedAtUtc 倒序）。
    /// </summary>
    /// <exception cref="MojingException">未打开项目（InvalidArgument）。</exception>
    public async Task<IReadOnlyList<BackupRecordDto>> ListAsync(CancellationToken ct)
    {
        var db = _provider.Current;
        if (db is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开项目，无法读取备份历史。");
        }

        var projectDir = Path.GetDirectoryName(db.DbPath)!;
        var backupsDir = AppPaths.GetBackupsDirectory(projectDir);

        var rows = await db.ReadAsync(async conn => (await conn.QueryAsync<BackupRecordRow>(
            """
            SELECT id, backup_type, file_path, file_sha256, file_size, created_at
            FROM BackupRecord
            ORDER BY created_at DESC
            """)).ToList());

        return rows.Select(r => new BackupRecordDto(
                r.id,
                Enum.TryParse<BackupType>(r.backup_type, out var t) ? t : BackupType.Manual, // 未知值兜底显示，不阻断列表
                r.file_path,
                DateTime.Parse(r.created_at, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(), // ISO-8601 UTC 文本还原（AD-004）
                r.file_size,
                r.file_sha256,
                BackupFileExists(backupsDir, r.file_path))) // 存在性实时计算（非法路径返回 false）
            .ToList();
    }

    /// <summary>
    /// 从备份恢复：解压暂存 → 验 manifest → 逐文件 SHA-256 → 库校验（quick/integrity）→ 两阶段还原 → foreign_key_check。
    /// targetDir 为 null 时覆盖当前项目目录（调用方必须先完成模态确认；恢复前强制 PreRestore 备份）；
    /// 失败时当前项目不受影响（抛 RestoreFailed）。
    /// </summary>
    /// <param name="backupPath">备份包（.chajian.bak）绝对路径。</param>
    /// <param name="targetDir">恢复目标目录；null=覆盖当前项目。</param>
    /// <exception cref="MojingException">各类失败均 RestoreFailed（清单损坏/版本过高/哈希不符/库损坏/目标占用等）。</exception>
    public async Task RestoreAsync(string backupPath, string? targetDir, CancellationToken ct)
    {
        if (!File.Exists(backupPath))
        {
            throw new MojingException(ErrorCode.RestoreFailed, "备份文件不存在，请重新选择。");
        }

        var containerSha256 = await ComputeFileSha256Async(backupPath, ct); // 来源哈希（日志脱敏记录用，元数据不受红线约束）
        var restoreDir = Path.Combine(_paths.TmpRoot, $"restore_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(restoreDir); // 恢复暂存（全程不触碰当前项目文件，Database/06 §6 第 2 步）

        try
        {
            // ---- 第 1~2 步：解压整容器到暂存目录（非 ZIP/结构损坏 → RestoreFailed）----
            BackupManifest manifest;
            using (var zipStream = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                var manifestEntry = zip.GetEntry("manifest.json")
                    ?? throw new MojingException(ErrorCode.RestoreFailed, "备份文件已损坏：缺少 manifest 清单。");
                try
                {
                    using var reader = new StreamReader(manifestEntry.Open());
                    manifest = JsonSerializer.Deserialize<BackupManifest>(await reader.ReadToEndAsync(ct), ManifestJsonOptions)
                        ?? throw new JsonException("manifest 为空");
                }
                catch (JsonException ex)
                {
                    throw new MojingException(ErrorCode.RestoreFailed, "备份文件已损坏：manifest 清单无法解析。", ex);
                }

                // ---- 第 3 步：验证 manifest（必填字段 → 版本兼容 → schema_version ≤ 支持版本）----
                ValidateManifest(manifest);

                // ---- 第 4 步：逐文件校验 sha256（files[] 是校验唯一依据；任一不符即中止并指出首个不符项）----
                foreach (var file in manifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    ValidateEntryPath(file.Path); // 防穿越 + Windows 保留名（Database/06 §9）

                    var entry = zip.GetEntry(file.Path)
                        ?? throw new MojingException(ErrorCode.RestoreFailed,
                            $"备份文件已损坏：缺少清单内文件 {file.Path}。");
                    // 解压落位：库快照在暂存根，附件统一落在暂存 attachments/ 子树（与还原落位的目录约定一致）
                    var destPath = file.Path == "project.chajian"
                        ? Path.Combine(restoreDir, "project.chajian")
                        : Path.Combine(restoreDir, "attachments", file.Path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);

                    var actualSha = await ComputeFileSha256Async(destPath, ct);
                    if (!string.Equals(actualSha, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new MojingException(ErrorCode.RestoreFailed,
                            $"备份校验失败：文件 {file.Path} 与清单不一致，备份可能已损坏。");
                    }
                }
            }

            // ---- 第 5 步：对解压出的库执行 quick_check + integrity_check（均须 ok）----
            var extractedDb = Path.Combine(restoreDir, "project.chajian");
            if (!File.Exists(extractedDb))
            {
                throw new MojingException(ErrorCode.RestoreFailed, "备份文件已损坏：缺少数据库文件。");
            }
            await using (var checkDb = new ProjectDatabase(extractedDb))
            {
                var quick = await checkDb.ReadAsync(conn => conn.QueryFirstOrDefaultAsync<string>("PRAGMA quick_check"));
                if (!string.Equals(quick, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MojingException(ErrorCode.RestoreFailed, "备份中的数据库完整性校验未通过，请选择其他备份。");
                }
                var integrity = await checkDb.ReadAsync(conn => conn.QueryFirstOrDefaultAsync<string>("PRAGMA integrity_check"));
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MojingException(ErrorCode.RestoreFailed, "备份中的数据库完整性校验未通过，请选择其他备份。");
                }
            }

            if (targetDir is null)
            {
                await RestoreOverwriteAsync(extractedDb, containerSha256, ct); // 覆盖当前项目（两阶段替换）
            }
            else
            {
                await RestoreToNewDirectoryAsync(extractedDb, manifest, targetDir, containerSha256, ct); // 恢复到新目录，原项目不动
            }

            // ---- 第 10 步：收尾——暂存目录由 finally 清理（恢复正常结束，Security/02 §3.1）----
        }
        finally
        {
            TryDeleteDirectoryQuiet(restoreDir); // 暂存清理；失败由下次启动 tmp 清扫兜底
        }
    }

    /// <summary>
    /// 完整性检查：quick_check + foreign_key_check（毫秒级，启动用）；full=true 追加 integrity_check 全量。
    /// </summary>
    /// <exception cref="MojingException">未打开项目（InvalidArgument）。</exception>
    public async Task<IntegrityReport> RunIntegrityCheckAsync(bool full, CancellationToken ct)
    {
        var db = _provider.Current;
        if (db is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开项目，无法执行完整性检查。");
        }

        var issues = new List<string>();

        // 检查顺序固定（Security/02 §2）：quick_check → foreign_key_check →（可选）integrity_check
        var quickResults = await db.ReadAsync(conn => conn.QueryAsync<string>("PRAGMA quick_check"));
        foreach (var line in quickResults.Where(r => !string.Equals(r, "ok", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add($"quick_check 未通过：{line}"); // 检查引擎输出为结果行，直接列入明细
        }

        var fkRows = await db.ReadAsync(conn => conn.QueryAsync<FkViolationRow>("PRAGMA foreign_key_check"));
        issues.AddRange(fkRows.Select(v =>
            $"外键引用异常：表 {v.table} 行 {v.rowid} 的父表 {v.parent} 约束 #{v.fkid} 缺失")); // 逐条列出，供日志与 UI

        if (full && issues.Count == 0) // 前置失败不执行后者（避免在损坏库上做无效校验）
        {
            var integrityResults = await db.ReadAsync(conn => conn.QueryAsync<string>("PRAGMA integrity_check"));
            issues.AddRange(integrityResults
                .Where(r => !string.Equals(r, "ok", StringComparison.OrdinalIgnoreCase))
                .Select(r => $"integrity_check 未通过：{r}"));
        }

        await _opLog.LogAsync(OpCategory.System, "Schema", null, "Check",
            $"完整性检查{(issues.Count == 0 ? "通过" : $"发现 {issues.Count} 项问题")}{(full ? "（全量）" : "（快速）")}", ct);
        return new IntegrityReport(issues.Count == 0, issues, DateTime.UtcNow);
    }

    // ============ 覆盖式恢复（Database/06 §6 第 7~9 步） ============

    /// <summary>
    /// 覆盖当前项目目录：PreRestore 备份 → 关闭当前项目 → 旧件改名 .old → 新件落位 → foreign_key_check → 删 .old。
    /// 中途失败回滚（.old 还原），承诺"失败不动当前项目"。
    /// </summary>
    /// <param name="extractedDb">暂存区已校验的库快照绝对路径。</param>
    /// <param name="containerSha256">来源备份容器哈希（审计日志用）。</param>
    private async Task RestoreOverwriteAsync(string extractedDb, string containerSha256, CancellationToken ct)
    {
        var db = _provider.Current
            ?? throw new MojingException(ErrorCode.RestoreFailed, "尚未打开项目，无法覆盖恢复。请先打开项目或指定恢复目标目录。");
        if (_session is null)
        {
            throw new MojingException(ErrorCode.RestoreFailed, "覆盖恢复需要关闭当前项目，当前会话不支持。");
        }

        var projectDir = Path.GetDirectoryName(db.DbPath)!;
        var currentDbPath = db.DbPath;
        var attachmentsDir = AppPaths.GetAttachmentsDirectory(projectDir);

        // ---- 第 7 步：PreRestore 备份（强制；当前库 quick_check 通过才可执行，损坏时跳过并明确提示）----
        var currentQuick = await db.ReadAsync(conn => conn.QueryFirstOrDefaultAsync<string>("PRAGMA quick_check"));
        if (string.Equals(currentQuick, "ok", StringComparison.OrdinalIgnoreCase))
        {
            var preResult = await BackupNowAsync(BackupType.PreRestore, ct);
            if (!preResult.Success)
            {
                throw new MojingException(ErrorCode.RestoreFailed,
                    $"恢复前的当前数据备份失败，已中止恢复：{preResult.Message}");
            }
        }
        else
        {
            _log.Warn("Backup", "当前数据已损坏，跳过恢复前备份，仅以所选备份覆盖。"); // Security/02 话术原则
        }

        // ---- 关闭当前项目释放库文件句柄（两阶段替换的前提）----
        await _session.CloseCurrentAsync(ct);

        var dbOld = currentDbPath + ".old";       // 旧库暂存名（Windows 三步改名法，Security/02 §1 机制②）
        var attachmentsOld = attachmentsDir + ".old"; // 旧附件整树暂存名
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 清理上次中断可能残留的 .old（启动清扫外的兜底）
            TryDeleteFileQuiet(dbOld);
            TryDeleteFileQuiet(dbOld + "-wal");
            TryDeleteFileQuiet(dbOld + "-shm");
            TryDeleteDirectoryQuiet(attachmentsOld);

            // 关闭后的 -wal/-shm 残留必须先清：新库同名落位后若被旧 WAL 覆盖打开，数据将不一致（Security/02 §3）
            TryDeleteFileQuiet(currentDbPath + "-wal");
            TryDeleteFileQuiet(currentDbPath + "-shm");

            // ---- 第 8 步：两阶段还原落位 ----
            File.Move(currentDbPath, dbOld); // ① 旧库改名暂存
            if (Directory.Exists(attachmentsDir))
            {
                Directory.Move(attachmentsDir, attachmentsOld); // ① 旧附件整树改名暂存
            }

            File.Move(extractedDb, currentDbPath); // ② 新库落位（Move：暂存目录随后整体清理）
            Directory.CreateDirectory(attachmentsDir);
            CopyDirectory(Path.Combine(Path.GetDirectoryName(extractedDb)!, "attachments"), attachmentsDir); // ② 附件整树落位

            // ---- 第 9 步：恢复后校验 foreign_key_check（非空项列入日志并提示）----
            await using (var restoredDb = new ProjectDatabase(currentDbPath))
            {
                var violations = await restoredDb.ReadAsync(conn => conn.QueryAsync("PRAGMA foreign_key_check"));
                if (violations.Any())
                {
                    foreach (var v in violations.Take(5)) // 非空项列入日志（截取前 5 条防刷屏）
                    {
                        _log.Warn("Backup", $"恢复后外键检查异常：{v}");
                    }
                    throw new MojingException(ErrorCode.RestoreFailed, "恢复后的数据外键检查未通过，已中止。");
                }
            }

            // 成功：删除旧件暂存（.old 三件套 + 旧附件树）
            TryDeleteFileQuiet(dbOld);
            TryDeleteFileQuiet(dbOld + "-wal");
            TryDeleteFileQuiet(dbOld + "-shm");
            TryDeleteDirectoryQuiet(attachmentsOld);

            stopwatch.Stop();
            // 第 10 步：写 OperationLog(Restore)（库已替换，直接对新库插入审计行）
            await using (var logDb = new ProjectDatabase(currentDbPath))
            {
                await logDb.WriteAsync(async conn =>
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO OperationLog (logged_at, category, object_type, object_id, action, summary)
                        VALUES (@at, 'Restore', 'Backup', NULL, 'Restore', @summary)
                        """,
                        new
                        {
                            at = DateTime.UtcNow.ToString("O"),
                            summary = $"覆盖恢复成功，来源 sha256={containerSha256[..12]}…，用时 {stopwatch.Elapsed.TotalSeconds:F1}s", // 哈希可自由记录（Security/02 §5 第 5 条）
                        });
                });
            }
        }
        catch (MojingException)
        {
            await RollbackOverwriteAsync(currentDbPath, dbOld, attachmentsDir, attachmentsOld);
            throw; // 业务异常（含上面抛出的 RestoreFailed）先回滚再上抛
        }
        catch (Exception ex)
        {
            await RollbackOverwriteAsync(currentDbPath, dbOld, attachmentsDir, attachmentsOld);
            throw new MojingException(ErrorCode.RestoreFailed,
                "恢复过程中失败，当前项目已还原为恢复前状态。请检查磁盘空间与文件占用后重试。", ex);
        }
    }

    /// <summary>覆盖恢复回滚：删除已写入的新件，旧件名还原（尽力而为，失败仅记日志）。</summary>
    private async Task RollbackOverwriteAsync(string currentDbPath, string dbOld, string attachmentsDir, string attachmentsOld)
    {
        try
        {
            TryDeleteFileQuiet(currentDbPath);
            TryDeleteFileQuiet(currentDbPath + "-wal");
            TryDeleteFileQuiet(currentDbPath + "-shm");
            TryDeleteDirectoryQuiet(attachmentsDir);
            if (File.Exists(dbOld))
            {
                File.Move(dbOld, currentDbPath); // 旧库还原
            }
            if (Directory.Exists(attachmentsOld) && !Directory.Exists(attachmentsDir))
            {
                Directory.Move(attachmentsOld, attachmentsDir); // 旧附件树还原
            }
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _log.Error("Backup", "覆盖恢复回滚失败，请以恢复前备份兜底", ex); // 兜底指引（Database/06 §7）
        }
    }

    /// <summary>
    /// 恢复到新目录：新建项目目录写入库 + 附件整树 + backups/ 骨架，原项目不动。
    /// </summary>
    private async Task RestoreToNewDirectoryAsync(string extractedDb, BackupManifest manifest, string targetDir,
        string containerSha256, CancellationToken ct)
    {
        var fullTarget = Path.GetFullPath(targetDir);
        if (Directory.Exists(fullTarget))
        {
            throw new MojingException(ErrorCode.RestoreFailed, "目标目录已存在，请选择一个空目录。");
        }

        var safeName = AppPaths.SanitizeProjectName(manifest.ProjectName);
        if (safeName.Length == 0)
        {
            safeName = "项目"; // manifest 项目名异常时回落
        }
        var newDbPath = Path.Combine(fullTarget, safeName + AppPaths.DbExtension);

        try
        {
            Directory.CreateDirectory(fullTarget);
            File.Move(extractedDb, newDbPath); // 库落位
            Directory.CreateDirectory(AppPaths.GetAttachmentsDirectory(fullTarget));
            Directory.CreateDirectory(AppPaths.GetBackupsDirectory(fullTarget));
            CopyDirectory(Path.Combine(Path.GetDirectoryName(extractedDb)!, "attachments"),
                AppPaths.GetAttachmentsDirectory(fullTarget)); // 附件整树还原

            // 恢复后校验：foreign_key_check（第 9 步；新目录库独立打开检查）
            await using (var restoredDb = new ProjectDatabase(newDbPath))
            {
                var violations = await restoredDb.ReadAsync(conn => conn.QueryAsync("PRAGMA foreign_key_check"));
                if (violations.Any())
                {
                    throw new MojingException(ErrorCode.RestoreFailed, "恢复后的数据外键检查未通过，已中止。");
                }
            }

            // OperationLog 写入新库（Restore 类必记；恢复到新目录语义）
            await using (var logDb = new ProjectDatabase(newDbPath))
            {
                await logDb.WriteAsync(async conn =>
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO OperationLog (logged_at, category, object_type, object_id, action, summary)
                        VALUES (@at, 'Restore', 'Backup', NULL, 'Restore', @summary)
                        """,
                        new
                        {
                            at = DateTime.UtcNow.ToString("O"),
                            summary = $"恢复到新目录成功，来源 sha256={containerSha256[..12]}…，项目={safeName}",
                        });
                });
            }
        }
        catch (MojingException)
        {
            TryDeleteDirectoryQuiet(fullTarget); // 失败清理半成品新目录，原项目本就未被触碰
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteDirectoryQuiet(fullTarget);
            throw new MojingException(ErrorCode.RestoreFailed,
                $"恢复到新目录失败：{ex.Message}。当前项目未受影响，请更换目录后重试。", ex);
        }
    }

    // ============ 私有辅助 ============

    /// <summary>manifest 校验：必填字段齐全 → manifest_version 兼容 → schema_version ≤ 支持版本（Database/06 §6 第 3 步）。</summary>
    private void ValidateManifest(BackupManifest manifest)
    {
        if (manifest.ManifestVersion != ManifestVersion)
        {
            throw new MojingException(ErrorCode.RestoreFailed, "备份清单版本不受支持，无法恢复。");
        }
        if (manifest.SchemaVersion > MigrationRunner.LatestVersion)
        {
            // schema_version 兼容性判定（Database/06 §9）：高于支持版本拒绝并提示升级
            throw new MojingException(ErrorCode.RestoreFailed,
                "此备份来自更新版本的茶间，请升级软件后再恢复。");
        }
        if (string.IsNullOrWhiteSpace(manifest.ProjectName) || manifest.Files is null || manifest.Files.Count == 0
            || manifest.DbFile is null || string.IsNullOrWhiteSpace(manifest.DbFile.Sha256))
        {
            throw new MojingException(ErrorCode.RestoreFailed, "备份清单信息不完整，无法恢复。");
        }
    }

    /// <summary>容器内路径校验：拒绝绝对路径/穿越（..）/盘符/空段/Windows 保留名（Database/06 §9）。</summary>
    private static void ValidateEntryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.StartsWith('\\')
            || path.Contains("..") || path.Contains(':')
            || path.Split('/').Any(seg => seg.Length == 0 || seg.Any(char.IsControl)))
        {
            throw new MojingException(ErrorCode.RestoreFailed, $"备份内文件路径非法：{path}。");
        }

        // Windows 保留名检测（主名，忽略大小写与扩展名，CON.txt 同样命中）
        var primary = path.Split('/')[0].Split('.')[0];
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(primary))
        {
            throw new MojingException(ErrorCode.RestoreFailed, $"备份内文件路径使用了 Windows 保留名：{path}。");
        }
    }

    /// <summary>备份登记文件是否存在（backups/ 内；路径含分隔符/穿越等非法内容时返回 false，不中断列表加载）。</summary>
    private static bool BackupFileExists(string backupsDir, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains('/') || filePath.Contains('\\')
            || filePath.Contains("..") || filePath.Contains(':'))
        {
            return false; // 登记路径非法：视为文件缺失，交由对账提示，不让单行脏数据拖垮整个列表
        }
        return File.Exists(Path.Combine(backupsDir, filePath));
    }

    /// <summary>容器复核（Database/06 §3 第 6 步）：成员计数一致 + 内嵌库 quick_check 必须 ok。</summary>
    private async Task VerifyContainerAsync(string tmpZipPath, int expectedEntries, CancellationToken ct)
    {
        using var zipStream = new FileStream(tmpZipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        if (zip.Entries.Count != expectedEntries)
        {
            throw new MojingException(ErrorCode.BackupFailed, "备份容器成员数量与清单不一致，已放弃落位。");
        }

        var checkPath = Path.Combine(_paths.TmpRoot, $"backup_check_{Guid.NewGuid():N}.tmp");
        try
        {
            var dbEntry = zip.GetEntry("project.chajian")
                ?? throw new MojingException(ErrorCode.BackupFailed, "备份容器缺少数据库成员，已放弃落位。");
            dbEntry.ExtractToFile(checkPath, overwrite: true);

            // 复核快照可用性：独立连接 quick_check（backup API 备选方案的强制校验习惯沿用至主方案）
            await using var checkDb = new ProjectDatabase(checkPath);
            var quick = await checkDb.ReadAsync(conn => conn.QueryFirstOrDefaultAsync<string>("PRAGMA quick_check"));
            if (!string.Equals(quick, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new MojingException(ErrorCode.BackupFailed, "备份快照复核未通过，已放弃落位。");
            }
        }
        finally
        {
            TryDeleteFileQuiet(checkPath); // 复核临时件用后即删
        }
    }

    /// <summary>
    /// 保留策略滚动清理（Database/06 §5）：份数超限时从旧到新删除，同一 backup_type 至少保留 1 份；
    /// 删除前复核存在性与 sha256，不一致标记 Missing/Corrupt 并跳过；清理动作写 OperationLog。
    /// </summary>
    /// <returns>实际删除的份数。</returns>
    private async Task<int> CleanupRetentionAsync(ProjectDatabase db, string backupsDir, CancellationToken ct)
    {
        // Ok 状态从旧到新扫描（idx_backup_created）；只清 Ok 行，Missing/Corrupt/Deleted 行保留审计
        var records = (await db.ReadAsync(async conn => (await conn.QueryAsync<BackupRecordRow>(
            "SELECT id, backup_type, file_path, file_sha256, file_size, created_at " +
            "FROM BackupRecord WHERE status = 'Ok' ORDER BY created_at ASC")).ToList()));

        var perTypeCount = records.GroupBy(r => r.backup_type).ToDictionary(g => g.Key, g => g.Count());
        var statusUpdates = new List<(long Id, string Status)>();
        var deleted = 0;

        foreach (var record in records)
        {
            if (records.Count - deleted <= MaxKeepBackups)
            {
                break; // 份数已达标
            }
            if (perTypeCount.TryGetValue(record.backup_type, out var remaining) && remaining <= 1)
            {
                continue; // 类型保护：同一类型至少保留最近 1 份（防关键 PreMigration/PreRestore 被挤掉）
            }

            if (!BackupFileExists(backupsDir, record.file_path))
            {
                // "登记在、文件缺"与"登记路径非法"统一按 Missing 标记（存在性口径一致；不删行，保留审计）
                statusUpdates.Add((record.id, "Missing"));
                deleted++;
                perTypeCount[record.backup_type]--;
                continue;
            }
            var filePath = Path.Combine(backupsDir, record.file_path!); // 已通过 BackupFileExists 路径合法性校验

            var sha = await ComputeFileSha256Async(filePath, ct);
            if (!string.Equals(sha, record.file_sha256, StringComparison.OrdinalIgnoreCase))
            {
                statusUpdates.Add((record.id, "Corrupt")); // 哈希不符：标记并跳过删除
                deleted++;
                perTypeCount[record.backup_type]--;
                continue;
            }

            try
            {
                File.Delete(filePath); // 复核一致才删
                statusUpdates.Add((record.id, "Deleted")); // 保留审计行，仅改状态
                deleted++;
                perTypeCount[record.backup_type]--;
            }
            catch (IOException ex)
            {
                _log.Warn("Backup", $"旧备份文件删除失败（可能被占用），下轮重试：{record.file_path}", ex);
            }
        }

        if (statusUpdates.Count > 0)
        {
            // 状态更新集中单事务（清理本身不是高危操作，批量改状态一次提交）
            await db.WriteAsync(async conn =>
            {
                await using var tx = ProjectDatabase.BeginImmediate(conn);
                foreach (var (id, status) in statusUpdates)
                {
                    await conn.ExecuteAsync("UPDATE BackupRecord SET status = @status WHERE id = @id", new { status, id });
                }
                tx.Commit();
            });

            var realDeleted = statusUpdates.Count(u => u.Status == "Deleted");
            if (realDeleted > 0)
            {
                await _opLog.LogAsync(OpCategory.Backup, "Backup", null, "Cleanup",
                    $"备份保留清理：删除 {realDeleted} 份，标记 {statusUpdates.Count - realDeleted} 份异常", ct); // 清理动作必记
            }
        }

        return statusUpdates.Count(u => u.Status == "Deleted");
    }

    /// <summary>流式计算文件 SHA-256（十六进制小写；不整载内存，Security/03 §4 同口径）。</summary>
    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>递归复制目录（恢复落位用；源不存在时不创建目标）。</summary>
    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            return; // 无附件的备份包：目标保持空目录
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(targetDir, Path.GetRelativePath(sourceDir, dir)));
        }
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(targetDir, Path.GetRelativePath(sourceDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    /// <summary>静默删除文件（清理专用；失败仅记日志，不掩盖主流程异常）。</summary>
    private void TryDeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Backup", $"临时文件清理失败：{Path.GetFileName(path)}", ex); // 残留由启动 tmp 清扫兜底
        }
    }

    /// <summary>静默删除目录（清理专用；失败仅记日志）。</summary>
    private void TryDeleteDirectoryQuiet(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Backup", $"暂存目录清理失败：{dir}", ex);
        }
    }

    /// <summary>BackupRecord 查询行映射（internal 供 ListAsync/清理共用）。</summary>
    private sealed class BackupRecordRow
    {
        public long id { get; set; }
        public string backup_type { get; set; } = string.Empty;
        public string file_path { get; set; } = string.Empty;
        public string file_sha256 { get; set; } = string.Empty;
        public long file_size { get; set; }
        public string created_at { get; set; } = string.Empty;
    }

    /// <summary>foreign_key_check 违规行映射（PRAGMA 列名固定小写）。</summary>
    private sealed class FkViolationRow
    {
        public string table { get; set; } = string.Empty;
        public long rowid { get; set; }
        public string parent { get; set; } = string.Empty;
        public long fkid { get; set; }
    }
}
