using System.Text.Json;
using Dapper;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Migrations;
using Mojing.Data.Search;
using Mojing.Data.Storage;

namespace Mojing.Data.Services;

/// <summary>
/// 项目生命周期服务（IProjectService 实现）。
/// 主要职责：新建/打开/关闭项目库、最近项目登记（recents.json）、项目删除（路径校验防穿越）；
/// 打开时负责 quick_check/foreign_key_check 校验与迁移触发（含迁移前 PreMigration 备份）。
/// 所属 Mojing.Data；同时实现内部 <see cref="IProjectDbProvider"/>/<see cref="IProjectSessionController"/> 供本层服务复用。
/// </summary>
/// <remarks>
/// 建库流程走 Security/02 §1 机制②（tmp/ 暂建 → 迁移校验 → 整体移入 projects/），不留半成品项目目录。
/// </remarks>
public sealed class ProjectService : IProjectService, IProjectDbProvider, IProjectSessionController
{
    /// <summary>recents.json 最多保留的最近项目条数（超出从旧到新淘汰）。</summary>
    private const int MaxRecentItems = 20;

    private readonly AppPaths _paths;              // 数据根（会话内冻结）
    private readonly ILogWriter _log;              // 应用日志
    private readonly MigrationRunner _migrations;  // 迁移管线
    private ProjectDatabase? _current;             // 当前打开的项目库；null=未打开
    private string _currentName = string.Empty;    // 当前项目展示名（recents 登记/备份命名用）

    /// <summary>软件设置 KV 服务（随当前项目库走；未打开项目时其方法抛 InvalidArgument）。</summary>
    public IPreferenceService Preferences { get; }

    /// <summary>备份与恢复服务（随当前项目库走；恢复覆盖前经 <see cref="IProjectSessionController"/> 关闭连接）。</summary>
    public IBackupService Backup { get; }

    /// <summary>操作日志服务（随当前项目库走）。</summary>
    public IOperationLogService OpLog { get; }

    /// <param name="paths">数据根提供方（会话内冻结）。</param>
    /// <param name="log">应用日志器（数据根 logs/）。</param>
    public ProjectService(AppPaths paths, ILogWriter log)
    {
        _paths = paths;
        _log = log;
        _migrations = new MigrationRunner();
        OpLog = new OperationLogService(this, log);
        Backup = new BackupService(this, _paths, OpLog, log, this);
        Preferences = new PreferenceService(this);
    }

    /// <inheritdoc />
    ProjectDatabase? IProjectDbProvider.Current => _current; // 内部契约：当前库

    /// <inheritdoc />
    public Task<ProjectInfoDto> CreateAsync(string name, CancellationToken ct)
        => CreateAsync(name, null, ct);

    /// <summary>
    /// 新建项目：tmp/ 暂建空库 → Migrate_0001 → 校验 → 写 Project/WritingGoal 种子行 → 移入目标目录。
    /// v0.7.1：支持自选父目录（parentDir），可创建到任意磁盘；跨卷时用复制+清理暂存。
    /// </summary>
    /// <param name="name">项目名；实现侧清洗非法字符后用作目录/库文件名（Security/01 §3 路径注入防护）。</param>
    /// <param name="parentDir">自选父目录（绝对路径，须存在）；null/空白 = 数据根 projects/。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>新项目信息（含完整库路径与 schema 版本）。</returns>
    /// <exception cref="MojingException">名称为空/含非法字符、同名项目已存在、保存位置无效（InvalidArgument）；建库/迁移失败（DbOpenFailed/MigrationFailed）。</exception>
    public async Task<ProjectInfoDto> CreateAsync(string name, string? parentDir, CancellationToken ct)
    {
        // ① 清洗项目名：非法字符/保留名/超长截断（AppPaths.SanitizeProjectName）
        var safeName = AppPaths.SanitizeProjectName(name);
        if (safeName.Length == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "项目名不能为空，且不能只包含特殊字符。");
        }

        string projectDir;
        string dbPath;
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            projectDir = _paths.GetProjectDirectory(safeName);
            dbPath = _paths.GetProjectDbPath(safeName);
        }
        else
        {
            string parent;
            try
            {
                parent = Path.GetFullPath(parentDir);
            }
            catch (Exception)
            {
                throw new MojingException(ErrorCode.InvalidArgument, "保存位置路径无效，请重新选择。");
            }
            if (!Directory.Exists(parent))
            {
                throw new MojingException(ErrorCode.InvalidArgument, "所选保存位置不存在，请重新选择。");
            }
            projectDir = Path.Combine(parent, safeName);
            dbPath = Path.Combine(projectDir, safeName + AppPaths.DbExtension);
        }

        if (Directory.Exists(projectDir) || File.Exists(dbPath))
        {
            // 同名项目已存在：要求用户换名（IProjectService 契约；"重名追加序号"为 UI 层职责）
            throw new MojingException(ErrorCode.InvalidArgument, $"已存在同名项目「{safeName}」，请换一个项目名或保存位置。");
        }

        // ② tmp/ 内暂建：项目创建任何一步失败都只清理暂存目录，projects/ 下不留半成品（Security/02 §1 机制②）
        var stagingDir = Path.Combine(_paths.TmpRoot, $"newproj_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var stagingDbPath = Path.Combine(stagingDir, safeName + AppPaths.DbExtension);
            var db = new ProjectDatabase(stagingDbPath); // 首次连接时 SQLite 自动创建空库文件
            try
            {
                // ③ 全新空库执行迁移：暂存库无数据可备份，PreMigration 钩子传 null（Security/02 机制②的暂存目录即是保护）
                await db.WriteAsync(conn => _migrations.RunPendingAsync(conn, null, ct));

                // ④ 迁移后强制校验（Security/02 §2）：quick_check 必须通过才允许移入正式目录
                await EnsureQuickCheckAsync(db);

                var now = DateTime.UtcNow.ToString("O"); // 种子行时间戳：ISO-8601 UTC（AD-004）

                // ⑤ 写种子数据（Database/05 §2：Migrate_0001 只建结构，Project 行与 WritingGoal(id=1) 由创建流程写入）
                await db.WriteAsync(async conn =>
                {
                    await using var tx = ProjectDatabase.BeginImmediate(conn); // 两表种子行必须同事务，避免出现无目标行的半状态
                    await conn.ExecuteAsync(
                        "INSERT INTO Project (name, description, created_at, updated_at) VALUES (@name, '', @now, @now)",
                        new { name = safeName, now });
                    await conn.ExecuteAsync(
                        "INSERT INTO WritingGoal (id, created_at, updated_at) VALUES (1, @now, @now)", // id=1 恒一行
                        new { now });
                    tx.Commit();
                });

                // ⑥ 建项目目录骨架：attachments/ + backups/（Security/03 §1；随目录一起移入正式位）
                Directory.CreateDirectory(AppPaths.GetAttachmentsDirectory(stagingDir));
                Directory.CreateDirectory(AppPaths.GetBackupsDirectory(stagingDir));
            }
            finally
            {
                try
                {
                    await db.DisposeAsync(); // 先释放句柄再移动目录（Windows 下打开句柄会阻塞 rename）；幂等释放，异常路径同样释放
                }
                catch (Exception dex)
                {
                    _log.Warn("Project", "暂建库连接释放失败（不影响后续清理）", dex); // 释放失败不掩盖原始业务异常
                }
            }

            // 同卷 rename 原子落位；跨卷（用户自选其它磁盘）改为递归复制 + 清理暂存
            if (string.Equals(Path.GetPathRoot(stagingDir), Path.GetPathRoot(projectDir), StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(stagingDir, projectDir);
            }
            else
            {
                CopyDirectoryRecursive(stagingDir, projectDir);
                CleanupDirectoryQuiet(stagingDir);
            }
        }
        catch (Exception ex)
        {
            CleanupDirectoryQuiet(stagingDir); // 失败清理暂存目录，不留半成品项目
            if (ex is MojingException)
            {
                throw; // 业务异常保持错误码原样上抛
            }
            _log.Error("Project", $"新建项目失败：{safeName}", ex);
            throw new MojingException(ErrorCode.DbOpenFailed, $"新建项目失败，请检查磁盘空间与权限后重试。", ex);
        }

        // ⑦ 登记最近列表并返回
        await PinRecentAsync(dbPath, ct);
        _log.Info("Project", $"新建项目成功：{safeName}");
        return new ProjectInfoDto(dbPath, safeName, DateTime.UtcNow, MigrationRunner.LatestVersion);
    }

    /// <summary>
    /// 打开项目：quick_check + foreign_key_check → 版本裁决 → 低版本先 PreMigration 备份再逐迁移 → 迁移后全量校验 → 登记最近列表。
    /// </summary>
    /// <param name="dbPath">库文件绝对路径。</param>
    /// <returns>项目信息（含迁移后的 schema 版本）。</returns>
    /// <exception cref="MojingException">文件不存在（DbOpenFailed）；完整性失败（DbIntegrityFailed）；库版本过高（DbVersionTooNew）；迁移失败（MigrationFailed）。</exception>
    public async Task<ProjectInfoDto> OpenAsync(string dbPath, CancellationToken ct)
    {
        var fullDbPath = Path.GetFullPath(dbPath);
        if (!File.Exists(fullDbPath))
        {
            throw new MojingException(ErrorCode.DbOpenFailed, "项目库文件不存在，可能已被移动或删除。");
        }

        if (_current is not null)
        {
            if (string.Equals(_current.DbPath, fullDbPath, StringComparison.OrdinalIgnoreCase))
            {
                // 重复打开同一项目：幂等返回，不重建连接
                return await BuildProjectInfoAsync(_current, ct);
            }
            await CloseAsync(ct); // 打开新项目前先关闭当前项目（单项目会话模型）
        }

        var db = new ProjectDatabase(fullDbPath); // 连接惰性打开；以下任一步失败都须释放（尾部 catch 兜底）
        try
        {
            // ---- 启动快速检查（Security/02 §2 顺序固定：quick_check → user_version → foreign_key_check）----
            await EnsureQuickCheckAsync(db); // 第 1 步：quick_check 不过=库损坏，拒绝打开（不做无效校验）

            var version = await db.ReadAsync(MigrationRunner.GetUserVersionAsync); // 第 2 步：版本裁决
            MigrationRunner.EnsureVersionSupported(version);                       // 过高 → DbVersionTooNew，文件不被修改

            await EnsureForeignKeyCheckAsync(db); // 第 3 步：外键检查非空 → 引用损坏，拒绝打开

            // ---- 迁移管线（user_version 低于最新）----
            if (version < MigrationRunner.LatestVersion)
            {
                // 迁移前强制 PreMigration 备份（AD-036；Database/05 §3 第 2 步）：失败中止打开
                var backupResult = await Backup.BackupNowAsync(BackupType.PreMigration, ct);
                if (!backupResult.Success)
                {
                    throw new MojingException(ErrorCode.BackupFailed,
                        $"升级前的自动备份失败，已中止打开：{backupResult.Message}");
                }

                // 备份已在上方完成，迁移钩子传 null 避免重复备份
                var migrated = await db.WriteAsync(conn => _migrations.RunPendingAsync(conn, null, ct));
                await OpLogQuietAsync(OpCategory.Migration, "Schema", null, "Migrate",
                    $"项目结构迁移完成，v{version}→v{migrated}"); // 迁移成功必记（Security/02 §6）

                // 迁移完成后强制全量检查（Security/02 §2：integrity_check + foreign_key_check）
                await EnsureIntegrityCheckAsync(db);
                await EnsureForeignKeyCheckAsync(db);
            }

            var name = await db.ReadAsync(async conn =>
                await conn.QuerySingleOrDefaultAsync<string>("SELECT name FROM Project LIMIT 1")) // 单库单项目恒一行
                ?? Path.GetFileNameWithoutExtension(fullDbPath); // 兜底：种子行缺失时用文件名展示

            _current = db;         // 校验/迁移全部通过，接管连接供业务使用（此后释放责任移交 CloseAsync/Dispose）
            _currentName = name;

            // ---- chapter_fts 回填/自愈（批次 5，B6）：旧库索引为空或与章节数不一致时整体重建 ----
            // 非致命：失败只记警告，不影响项目打开（搜索自动回退 LIKE）。
            try
            {
                await db.WriteAsync(conn => ChapterFtsSync.EnsureBackfilledAsync(conn));
            }
            catch (Exception ex)
            {
                _log.Warn("Project", $"chapter_fts 回填失败（搜索将回退 LIKE）：{ex.Message}");
            }

            await PinRecentAsync(fullDbPath, ct); // 打开成功登记最近列表
            await OpLogQuietAsync(OpCategory.System, "Project", null, "Open",
                "启动检查通过，项目已打开"); // System 类：启动完整性检查结论（Security/02 §6）
            _log.Info("Project", $"打开项目成功：{name}（v{version}）");

            return new ProjectInfoDto(fullDbPath, name, DateTime.UtcNow, version);
        }
        catch
        {
            await db.DisposeAsync(); // 校验/迁移失败：释放本次连接，不留句柄
            throw;
        }
    }

    /// <summary>
    /// 读取最近项目列表（recents.json，按 LastOpenedUtc 倒序；文件不存在视为空列表）。
    /// </summary>
    public async Task<IReadOnlyList<RecentProjectDto>> GetRecentAsync(CancellationToken ct)
    {
        var items = await LoadRecentsAsync();
        // Exists 实时计算：UI 据此显示"文件缺失"态（RecentProjectDto 契约）
        return items.Items
            .OrderByDescending(i => i.LastOpenedUtc)
            .Select(i => new RecentProjectDto(i.DbPath, i.Name, i.LastOpenedUtc, File.Exists(i.DbPath)))
            .ToList();
    }

    /// <summary>
    /// 刷新某项目的最近打开时间戳（打开成功后调用；文件不存在时不新增）。
    /// </summary>
    public async Task PinRecentAsync(string dbPath, CancellationToken ct)
    {
        var fullDbPath = Path.GetFullPath(dbPath);
        if (!File.Exists(fullDbPath))
        {
            return; // 契约：文件不存在时不新增条目
        }

        // 展示名取当前打开项目名；非当前项目（如外部路径打开历史）回落库文件名
        var name = _current is not null && string.Equals(_current.DbPath, fullDbPath, StringComparison.OrdinalIgnoreCase)
            ? _currentName
            : Path.GetFileNameWithoutExtension(fullDbPath);

        var recents = await LoadRecentsAsync();
        recents.Items.RemoveAll(i => string.Equals(i.DbPath, fullDbPath, StringComparison.OrdinalIgnoreCase)); // 同路径去重（置顶刷新）
        recents.Items.Insert(0, new RecentItem(fullDbPath, name, DateTime.UtcNow)); // 新条目置顶
        if (recents.Items.Count > MaxRecentItems)
        {
            recents.Items.RemoveRange(MaxRecentItems, recents.Items.Count - MaxRecentItems); // 超限从尾部淘汰
        }
        await SaveRecentsAsync(recents);
    }

    /// <summary>
    /// 从 recents.json 移除指定条目（"文件缺失"态条目的手动移除入口）；
    /// 条目不存在时静默成功（契约幂等语义），仅在实际移除时才写回文件，避免无谓磁盘写入。
    /// </summary>
    public async Task RemoveRecentAsync(string dbPath, CancellationToken ct)
    {
        var fullDbPath = Path.GetFullPath(dbPath); // 与 PinRecentAsync 登记口径一致：归一化后比对

        var recents = await LoadRecentsAsync();
        var removed = recents.Items.RemoveAll(
            i => string.Equals(i.DbPath, fullDbPath, StringComparison.OrdinalIgnoreCase)); // 大小写不敏感（Windows 路径同口径）
        if (removed == 0)
        {
            return; // 契约：条目不存在时静默成功，不报错不写回
        }

        await SaveRecentsAsync(recents); // 有实际移除才落盘
    }

    /// <summary>
    /// 删除项目：删除库文件（含 -wal/-shm）+ attachments/ + backups/；仅限数据根 projects/ 内路径（防穿越）。
    /// </summary>
    /// <exception cref="MojingException">路径越出数据根 projects/（InvalidArgument）；文件被占用（DbOpenFailed）。</exception>
    public async Task DeleteAsync(string dbPath, CancellationToken ct)
    {
        var fullDbPath = Path.GetFullPath(dbPath);
        var projectsRoot = Path.GetFullPath(_paths.ProjectsRoot)
                           + Path.DirectorySeparatorChar; // 前缀补分隔符，防 "projects_x" 形似前缀误放行

        // 路径校验防穿越：删除目标必须位于数据根 projects/ 内（GetFullPath 归一化后再比对）
        if (!fullDbPath.StartsWith(projectsRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "只能删除数据目录内 projects/ 下的项目。");
        }

        var projectDir = Path.GetDirectoryName(fullDbPath);
        if (string.IsNullOrEmpty(projectDir))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "项目路径无效。");
        }

        if (_current is not null && string.Equals(_current.DbPath, fullDbPath, StringComparison.OrdinalIgnoreCase))
        {
            await CloseAsync(ct); // 删除前先释放当前项目的库文件句柄
        }

        var errors = new List<string>();
        try
        {
            // 库文件三件套（主库 + WAL + SHM）一并删除，避免残留半库（Security/02 §3 WAL 残留说明）
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                if (File.Exists(fullDbPath + suffix))
                {
                    File.Delete(fullDbPath + suffix);
                }
            }
        }
        catch (Exception ex)
        {
            throw new MojingException(ErrorCode.DbOpenFailed, "项目库文件被占用，无法删除。请关闭占用程序后重试。", ex);
        }

        // 附件/备份整树删除（IProjectService 契约：删库+attachments+backups）
        foreach (var dir in new[] { AppPaths.GetAttachmentsDirectory(projectDir), AppPaths.GetBackupsDirectory(projectDir) })
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex)
                {
                    errors.Add(Path.GetFileName(dir)); // 记录删除失败的子目录名，汇总提示
                    _log.Warn("Project", $"删除项目子目录失败：{dir}", ex);
                }
            }
        }

        // 项目目录仅剩用户私有文件时保留（Security/03 §3：软件不清理非自有文件）；已空则顺手移除
        if (errors.Count == 0 && Directory.Exists(projectDir) && !Directory.EnumerateFileSystemEntries(projectDir).Any())
        {
            try
            {
                Directory.Delete(projectDir);
            }
            catch (Exception ex)
            {
                _log.Warn("Project", $"空项目目录删除失败：{projectDir}", ex); // 空目录残留无害，下次删除项目时再试
            }
        }

        // v0.7.2 修复：删除后同步移除最近项目登记（此前 recents.json 仍保留已删路径，
        // 工作台出现"文件缺失"残留卡片；删除当前打开的项目后前端也无法感知状态变化）
        await RemoveRecentAsync(fullDbPath, ct);

        // 库文件已删除，OperationLog 无处落库（表随库走）→ 项目删除动作写应用日志留痕
        _log.Info("Project", $"项目已删除：{Path.GetFileNameWithoutExtension(fullDbPath)}{(errors.Count > 0 ? $"（部分目录删除失败：{string.Join(",", errors)}）" : "")}");
        await Task.CompletedTask;
    }

    /// <summary>关闭当前项目：释放连接、状态复位。未打开时为无操作（契约）。</summary>
    public async Task CloseAsync(CancellationToken ct)
    {
        if (_current is null)
        {
            await Task.CompletedTask; // 未打开=无操作
            return;
        }

        await _current.DisposeAsync(); // 释放读写连接与 -wal/-shm 句柄
        _current = null;
        _currentName = string.Empty;
        _log.Info("Project", "项目已关闭");
    }

    /// <summary>覆盖式恢复落位前由 BackupService 调用：释放当前项目句柄（IProjectSessionController）。</summary>
    Task IProjectSessionController.CloseCurrentAsync(CancellationToken ct) => CloseAsync(ct);

    /// <summary>构造项目信息（重复打开同一项目时的返回值）。</summary>
    private async Task<ProjectInfoDto> BuildProjectInfoAsync(ProjectDatabase db, CancellationToken ct)
    {
        var version = await db.ReadAsync(MigrationRunner.GetUserVersionAsync);
        return new ProjectInfoDto(db.DbPath, _currentName, DateTime.UtcNow, version);
    }

    /// <summary>quick_check 强制校验：不过 → DbIntegrityFailed（检查顺序第 1 步，Security/02 §2）。</summary>
    private static async Task EnsureQuickCheckAsync(ProjectDatabase db)
    {
        var result = await db.ReadAsync(conn =>
            conn.QueryFirstOrDefaultAsync<string>("PRAGMA quick_check")); // 返回 "ok" 或逐条问题行
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MojingException(ErrorCode.DbIntegrityFailed,
                "项目数据完整性检查未通过，文件可能已损坏。请从最近一次正常备份恢复。");
        }
    }

    /// <summary>integrity_check 强制校验（迁移完成后全量，Security/02 §2）：不过 → DbIntegrityFailed。</summary>
    private static async Task EnsureIntegrityCheckAsync(ProjectDatabase db)
    {
        var result = await db.ReadAsync(conn =>
            conn.QueryFirstOrDefaultAsync<string>("PRAGMA integrity_check")); // 全量校验；返回 "ok" 或问题行
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MojingException(ErrorCode.DbIntegrityFailed,
                "结构升级后的数据完整性检查未通过。请通过『数据管理 → 备份与恢复』使用升级前备份恢复。");
        }
    }

    /// <summary>foreign_key_check 强制校验：非空结果=外键引用损坏 → DbIntegrityFailed。</summary>
    private static async Task EnsureForeignKeyCheckAsync(ProjectDatabase db)
    {
        // PRAGMA foreign_key_check 返回 (table, rowid, parent, fkid) 行集；空集=通过
        var violations = await db.ReadAsync(conn =>
            conn.QueryAsync("PRAGMA foreign_key_check"));
        if (violations.Any())
        {
            throw new MojingException(ErrorCode.DbIntegrityFailed,
                "数据外键引用检查未通过，存在损坏的关联数据。请从最近一次正常备份恢复。");
        }
    }

    /// <summary>尽力写一条 OperationLog（失败仅记应用日志，不打断主流程）。</summary>
    private async Task OpLogQuietAsync(OpCategory category, string objectType, long? objectId, string action, string summary)
    {
        try
        {
            await OpLog.LogAsync(category, objectType, objectId, action, summary, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warn("Project", $"操作日志写入失败：{action}", ex); // 日志失败不影响项目生命周期主流程
        }
    }

    /// <summary>静默删除目录（暂存清理专用；失败仅记日志，不掩盖原始异常）。</summary>
    private void CleanupDirectoryQuiet(string dir)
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
            _log.Warn("Project", $"暂存目录清理失败：{dir}", ex); // 残留暂存目录由下次启动 tmp 清扫兜底
        }
    }

    /// <summary>跨卷落位：递归复制目录（文件句柄已释放；失败由外层统一清理暂存与半成品）。</summary>
    private static void CopyDirectoryRecursive(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectoryRecursive(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    // ============ recents.json 读写 ============
    //
    // recents.json 文件格式（数据根根目录，JSON UTF-8）：
    //   version        : 格式版本，恒 1，不识别时按空列表重建
    //   items          : 最近项目条目数组，按 lastOpenedUtc 倒序，最多 20 条
    //     dbPath       : 库文件绝对路径（项目唯一标识，AD-043）
    //     name         : 项目展示名
    //     lastOpenedUtc: 最近一次打开时间，ISO-8601 UTC 文本
    // 字段说明同步维护于本注释块（JSON 无法内嵌注释，Development/02 §6）。

    private sealed record RecentsFile(int Version, List<RecentItem> Items);

    private sealed record RecentItem(string DbPath, string Name, DateTime LastOpenedUtc);

    private static readonly JsonSerializerOptions RecentsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // 字段落盘为 camelCase（与上方注释一致）
        WriteIndented = true,                              // 缩进便于人工排查
    };

    /// <summary>读取 recents.json；文件缺失/损坏时返回空列表结构（不阻断启动，写日志提示）。</summary>
    private async Task<RecentsFile> LoadRecentsAsync()
    {
        var path = Path.Combine(_paths.DataRoot, "recents.json");
        try
        {
            if (!File.Exists(path))
            {
                return new RecentsFile(1, new List<RecentItem>());
            }

            var file = JsonSerializer.Deserialize<RecentsFile>(await File.ReadAllTextAsync(path), RecentsJsonOptions);
            if (file is null || file.Version != 1)
            {
                return new RecentsFile(1, new List<RecentItem>()); // 版本不识别 → 重建（防格式漂移）
            }
            return file;
        }
        catch (JsonException ex)
        {
            _log.Warn("Project", "recents.json 损坏，已按空列表重建", ex);
            return new RecentsFile(1, new List<RecentItem>());
        }
        catch (IOException ex)
        {
            _log.Warn("Project", "recents.json 读取失败，已按空列表重建", ex);
            return new RecentsFile(1, new List<RecentItem>());
        }
    }

    /// <summary>写回 recents.json（覆盖写；失败仅记日志——最近列表非关键数据，不影响业务）。</summary>
    private async Task SaveRecentsAsync(RecentsFile recents)
    {
        var path = Path.Combine(_paths.DataRoot, "recents.json");
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(recents, RecentsJsonOptions));
        }
        catch (IOException ex)
        {
            _log.Warn("Project", "recents.json 写入失败", ex);
        }
    }
}
