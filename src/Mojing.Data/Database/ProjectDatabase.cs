using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Mojing.Core;

namespace Mojing.Data.Database;

/// <summary>
/// 单项目 SQLite 库连接管理（单库单项目，AD-043；读写收敛至本类串行化，Security/02 §1 事务纪律）。
/// 主要职责：连接初始化 PRAGMA（WAL/外键/同步级别/忙超时）、内部单写连接 + 信号量写串行化、独立读连接（WAL 下读写互不阻塞）。
/// 所属 Mojing.Data；被 ProjectService/BackupService/PreferenceService/OperationLogService 与迁移管线共用。
/// </summary>
/// <remarks>
/// 连接级/不可入事务的 PRAGMA 由连接初始化统一执行，禁止写入迁移脚本（Database/05 §1）；
/// 连接串禁用连接池（Pooling=false），保证删除项目/恢复覆盖时库文件句柄即时释放。
/// </remarks>
public sealed class ProjectDatabase : IAsyncDisposable
{
    /// <summary>写操作互斥信号量：全应用同一时刻仅一个写事务入口（Security/02 §1 读写串行化纪律）。</summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>
    /// 读操作互斥信号量（v0.7.1 交接全量验证修复）：Microsoft.Data.Sqlite 的连接对象非线程安全——
    /// 同一连接上并发命令在开/关时会并发增删连接内部的命令表，触发 List.RemoveAt 越界
    /// （ArgumentOutOfRangeException；实机 Preference.Get 偶发 InternalError，app-20261117.log 实证）。
    /// 故共享读连接上的所有读操作必须串行化；WAL 的读写并发收益由「读连接与写连接互不阻塞」保留。
    /// </summary>
    private readonly SemaphoreSlim _readGate = new(1, 1);

    /// <summary>连接惰性初始化互斥锁（防止并发首访重复建连接）。</summary>
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private SqliteConnection? _writeConnection; // 单写连接：所有写事务串行经过它
    private SqliteConnection? _readConnection;  // 独立读连接：WAL 模式下与写连接并发不阻塞
    private bool _disposed;                     // 幂等释放标记：多次 Dispose 安全（防御双重 using 与显式释放并存）

    /// <summary>库文件绝对路径（项目唯一标识，AD-043）。</summary>
    public string DbPath { get; }

    /// <summary>
    /// 构造项目库门面；连接在首次读写时惰性打开（避免构造即碰磁盘，便于先校验后使用）。
    /// </summary>
    /// <param name="dbPath">库文件绝对路径（&lt;项目名&gt;.chajian）。</param>
    public ProjectDatabase(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
    }

    /// <summary>
    /// 创建并初始化一条连接：打开后依次执行连接级 PRAGMA。
    /// </summary>
    /// <remarks>
    /// PRAGMA 清单（Database/05 §1 + Security/02 §1）：journal_mode=WAL（崩溃恢复兜底 + 读写并发）；
    /// foreign_keys=ON（外键约束生效，全库一律）；synchronous=NORMAL（WAL 推荐档，兼顾安全与性能）；
    /// busy_timeout=3000（SQLITE_BUSY 兜底等待，Security/02 §1）。
    /// </remarks>
    private static async Task<SqliteConnection> OpenInitializedConnectionAsync(string dbPath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // 禁用连接池：删库/覆盖恢复需要文件句柄立即释放
        };
        var conn = new SqliteConnection(builder.ToString());
        await conn.OpenAsync();

        // journal_mode=WAL 返回当前模式行；失败（如只读盘）会抛出，由调用方转译
        using (var wal = conn.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;"; // 连接级 PRAGMA，不可入事务，禁止进迁移脚本
            var mode = (await wal.ExecuteScalarAsync()) as string;
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                conn.Dispose();
                throw new MojingException(ErrorCode.DbOpenFailed, "无法启用数据库 WAL 模式，磁盘可能为只读或被占用。");
            }
        }

        using (var fk = conn.CreateCommand())
        {
            fk.CommandText = "PRAGMA foreign_keys=ON;"; // 外键约束随连接生效（每次连接都要开）
            await fk.ExecuteNonQueryAsync();
        }

        using (var sync = conn.CreateCommand())
        {
            sync.CommandText = "PRAGMA synchronous=NORMAL;"; // WAL 下的推荐持久化档位
            await sync.ExecuteNonQueryAsync();
        }

        using (var busy = conn.CreateCommand())
        {
            busy.CommandText = "PRAGMA busy_timeout=3000;"; // 写锁争用最多等 3 秒，超时按 ConcurrencyConflict 处理
            await busy.ExecuteNonQueryAsync();
        }

        return conn;
    }

    /// <summary>取写连接（惰性初始化；调用方须已持有 <see cref="_writeGate"/> 或在初始化锁内）。</summary>
    private async Task<SqliteConnection> GetWriteConnectionAsync()
    {
        if (_writeConnection is not null)
        {
            return _writeConnection;
        }

        await _initLock.WaitAsync();
        try
        {
            _writeConnection ??= await OpenInitializedConnectionAsync(DbPath);
            return _writeConnection;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>取读连接（惰性初始化；WAL 模式下读连接与写连接并发安全）。</summary>
    private async Task<SqliteConnection> GetReadConnectionAsync()
    {
        if (_readConnection is not null)
        {
            return _readConnection;
        }

        await _initLock.WaitAsync();
        try
        {
            _readConnection ??= await OpenInitializedConnectionAsync(DbPath);
            return _readConnection;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// 读操作入口：在独立读连接上执行（WAL 下与写并发，不受写信号量约束）。
    /// 读连接为共享单连接：经 <see cref="_readGate"/> 串行化，防止并发命令竞态（见字段注释）。
    /// </summary>
    /// <typeparam name="T">返回值类型（标量/行/列表等）。</typeparam>
    /// <param name="action">以连接为参数的只读查询；禁止在内部开写事务。</param>
    /// <returns>查询结果。</returns>
    public async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> action)
    {
        await _readGate.WaitAsync();
        try
        {
            var conn = await GetReadConnectionAsync();
            return await action(conn);
        }
        finally
        {
            _readGate.Release();
        }
    }

    /// <summary>读操作入口（无返回值重载；串行化语义同泛型重载）。</summary>
    public async Task ReadAsync(Func<SqliteConnection, Task> action)
    {
        await _readGate.WaitAsync();
        try
        {
            var conn = await GetReadConnectionAsync();
            await action(conn);
        }
        finally
        {
            _readGate.Release();
        }
    }

    /// <summary>
    /// 写操作入口：信号量串行化后交给单写连接执行。
    /// </summary>
    /// <typeparam name="T">返回值类型。</typeparam>
    /// <param name="action">以写连接为参数的写操作；事务由 action 内部用 <see cref="BeginImmediate"/> 控制。</param>
    /// <returns>操作结果。</returns>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, Task<T>> action)
    {
        await _writeGate.WaitAsync();
        try
        {
            var conn = await GetWriteConnectionAsync();
            return await action(conn);
        }
        finally
        {
            _writeGate.Release(); // 任何分支都释放写锁，防止异常卡死后续写入
        }
    }

    /// <summary>写操作入口（无返回值重载）。</summary>
    public async Task WriteAsync(Func<SqliteConnection, Task> action)
    {
        await _writeGate.WaitAsync();
        try
        {
            var conn = await GetWriteConnectionAsync();
            await action(conn);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// 写事务辅助：在写连接上开启 BEGIN IMMEDIATE 立即事务。
    /// </summary>
    /// <remarks>
    /// 立即事务在 BEGIN 时即取 RESERVED 写锁，避免多语句事务中途锁升级失败（Security/02 §1：写一律 BEGIN IMMEDIATE）。
    /// Microsoft.Data.Sqlite 将 IsolationLevel.Serializable 映射为 BEGIN IMMEDIATE。
    /// </remarks>
    /// <param name="conn">写连接（须来自 <see cref="WriteAsync{T}"/> 注入的连接）。</param>
    /// <returns>事务对象；用 using 包裹，正常 Dispose 提交、异常时回滚。</returns>
    public static SqliteTransaction BeginImmediate(SqliteConnection conn)
    {
        return conn.BeginTransaction(IsolationLevel.Serializable); // 映射为 BEGIN IMMEDIATE（Microsoft.Data.Sqlite 语义）
    }

    /// <summary>
    /// 释放读写连接（幂等：重复调用直接返回）。写信号量期间释放是安全的：先等当前写操作完成再关连接由调用方保证。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return; // 幂等保护：二次释放不抛 ObjectDisposedException
        }
        _disposed = true;

        await _initLock.WaitAsync();
        try
        {
            if (_writeConnection is not null)
            {
                await _writeConnection.DisposeAsync(); // 关闭连接同时释放 -wal/-shm 句柄
                _writeConnection = null;
            }
            if (_readConnection is not null)
            {
                await _readConnection.DisposeAsync();
                _readConnection = null;
            }
        }
        finally
        {
            _initLock.Release();
            _writeGate.Dispose();
            _initLock.Dispose();
        }
    }
}
