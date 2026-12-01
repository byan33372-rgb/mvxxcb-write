namespace Mojing.Core.Services;

/// <summary>项目信息（跨项目视图：一个 .chajian 库文件即一个项目，AD-043）。</summary>
public sealed record ProjectInfoDto(
    /// <summary>库文件绝对路径（项目唯一标识）。</summary>
    string DbPath,
    /// <summary>项目名（取自 Project 表或文件名）。</summary>
    string Name,
    /// <summary>项目创建时间（ISO-8601 UTC 文本转出的 DateTime）。</summary>
    DateTime CreatedAtUtc,
    /// <summary>当前库 user_version（打开时迁移后的版本号）。</summary>
    int SchemaVersion);

/// <summary>最近项目条目（recents.json 登记，按 LastOpenedUtc 倒序展示）。</summary>
public sealed record RecentProjectDto(
    /// <summary>库文件绝对路径。</summary>
    string DbPath,
    /// <summary>项目名。</summary>
    string Name,
    /// <summary>最近一次打开时间。</summary>
    DateTime LastOpenedUtc,
    /// <summary>库文件当前是否存在（false 时 UI 显示"文件缺失"态，点击可移除条目）。</summary>
    bool Exists);

/// <summary>
/// 项目生命周期服务（阶段 1 核心契约，实现在 Mojing.Data）。
/// 职责：新建/打开/关闭项目库、最近项目登记、项目删除；打开时负责 quick_check 校验与迁移触发。
/// </summary>
public interface IProjectService
{
    /// <summary>
    /// 新建项目：在数据根 projects/&lt;项目名&gt;/ 下生成 &lt;名称&gt;.chajian 空库（执行 Migrate_0001）+ attachments/ + backups/ 目录。
    /// </summary>
    /// <param name="name">项目名；用作目录/文件名，实现侧必须清洗非法字符（Security/01 §3 路径注入防护）。</param>
    /// <returns>新项目信息（含完整库路径与 schema 版本）。</returns>
    /// <exception cref="MojingException">名称为空/含非法字符（InvalidArgument）；同名库已存在（InvalidArgument）；建库失败（DbOpenFailed/MigrationFailed）。</exception>
    Task<ProjectInfoDto> CreateAsync(string name, CancellationToken ct);

    /// <summary>
    /// 新建项目到自选父目录（v0.7.1）：在 parentDir/&lt;项目名&gt;/ 下生成库文件与目录骨架；
    /// parentDir 为空时等价于默认数据根 projects/（便于“自选磁盘位置”）。
    /// </summary>
    /// <param name="name">项目名（同样经非法字符清洗）。</param>
    /// <param name="parentDir">父目录绝对路径（必须存在且可写）；null/空白 = 默认位置。</param>
    /// <param name="ct">取消令牌。</param>
    Task<ProjectInfoDto> CreateAsync(string name, string? parentDir, CancellationToken ct);

    /// <summary>
    /// 打开项目：校验 quick_check + foreign_key_check → user_version 低于最新则【PreMigration 备份 → 逐迁移】→ 登记最近列表。
    /// 校验失败进入只读保护并抛 DbIntegrityFailed（Architecture/01 §6 启动流程）。
    /// </summary>
    /// <param name="dbPath">库文件绝对路径。</param>
    /// <returns>项目信息（含迁移后的 schema 版本）。</returns>
    /// <exception cref="MojingException">文件不存在（DbOpenFailed）；完整性失败（DbIntegrityFailed）；库版本过高（DbVersionTooNew）；迁移失败（MigrationFailed）。</exception>
    Task<ProjectInfoDto> OpenAsync(string dbPath, CancellationToken ct);

    /// <summary>读取最近项目列表（recents.json，按 LastOpenedUtc 倒序；不存在的文件仍返回并标记 Exists=false）。</summary>
    Task<IReadOnlyList<RecentProjectDto>> GetRecentAsync(CancellationToken ct);

    /// <summary>刷新某项目的最近打开时间戳（打开成功后调用；文件不存在时不新增）。</summary>
    Task PinRecentAsync(string dbPath, CancellationToken ct);

    /// <summary>
    /// 从最近项目列表移除条目（欢迎页"文件缺失"态条目的手动移除入口；条目不存在时静默成功，幂等）。
    /// </summary>
    /// <param name="dbPath">要移除的库文件绝对路径（与登记口径一致：归一化后忽略大小写比对）。</param>
    Task RemoveRecentAsync(string dbPath, CancellationToken ct);

    /// <summary>
    /// 删除项目：删除该项目的库文件 + attachments/ + backups/（仅限数据根内路径，路径校验防穿越）。
    /// 调用方（VM）必须先完成"输入项目名确认"（Architecture/06 §5 危险操作矩阵）。
    /// </summary>
    /// <exception cref="MojingException">路径越出数据根（InvalidArgument）；文件被占用（DbOpenFailed）。</exception>
    Task DeleteAsync(string dbPath, CancellationToken ct);

    /// <summary>关闭当前项目：Flush 由编辑器先行完成；此处释放连接、状态复位。未打开时为无操作。</summary>
    Task CloseAsync(CancellationToken ct);
}
