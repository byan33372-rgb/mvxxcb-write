using Dapper;
using Mojing.Core;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 软件设置 KV 服务（Preference 表唯一来源；Development/03 §1 配置读取约定，无旁路 ini/json）。
/// 主要职责：项目库内 Preference 表的读与 upsert 写（单事务）。
/// 所属 Mojing.Data；键名约定 &lt;域&gt;.&lt;键&gt;（如 editor.fontSize、ui.leftWidth，Architecture/02 §3）。
/// </summary>
/// <remarks>
/// Preference 属于【项目库内】的表——必须先打开项目；未打开时抛 InvalidArgument（IPreferenceService 契约）。
/// </remarks>
public sealed class PreferenceService : IPreferenceService
{
    private readonly IProjectDbProvider _provider; // 当前项目库

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    public PreferenceService(IProjectDbProvider provider)
    {
        _provider = provider;
    }

    /// <summary>
    /// 读取键值；键不存在返回 null（与空串区分）。
    /// </summary>
    /// <param name="key">键名，约定 &lt;域&gt;.&lt;键&gt; 格式。</param>
    /// <returns>键值文本；键不存在为 null。</returns>
    /// <exception cref="MojingException">未打开项目或键名为空（InvalidArgument）。</exception>
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        var db = RequireOpenProject(key); // 前置校验：已打开项目 + 键名非空
        // 读连接执行（WAL 下与写并发）；参数化查询禁止拼接
        return await db.ReadAsync(conn =>
            conn.QuerySingleOrDefaultAsync<string?>(
                "SELECT value_text FROM Preference WHERE key = @key",
                new { key }));
    }

    /// <summary>
    /// 写入/覆盖键值（upsert，单事务）。
    /// </summary>
    /// <param name="key">键名（&lt;域&gt;.&lt;键&gt;）。</param>
    /// <param name="value">值文本；数值/布尔由调用方序列化为字符串（与库内 TEXT 存储一致）。</param>
    /// <exception cref="MojingException">未打开项目或键名为空（InvalidArgument）。</exception>
    public async Task SetAsync(string key, string value, CancellationToken ct)
    {
        var db = RequireOpenProject(key);
        var now = DateTime.UtcNow.ToString("O"); // ISO-8601 UTC 时间戳（AD-004）
        await db.WriteAsync(async conn =>
        {
            // 单事务 upsert：同键存在则更新值与时间戳，不存在则插入（Security/02 §1 单行写=机制①）
            await conn.ExecuteAsync(
                """
                INSERT INTO Preference (key, value_text, created_at, updated_at)
                VALUES (@key, @value, @now, @now)
                ON CONFLICT(key) DO UPDATE SET value_text = @value, updated_at = @now
                """,
                new { key, value = value ?? string.Empty, now });
        });
    }

    /// <summary>
    /// 前置校验：必须已打开项目且键名非空。
    /// </summary>
    /// <param name="key">键名（校验非空）。</param>
    /// <returns>当前项目库（校验通过）。</returns>
    /// <exception cref="MojingException">未打开项目或键名为空 → InvalidArgument。</exception>
    private ProjectDatabase RequireOpenProject(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "设置键名不能为空。");
        }

        var db = _provider.Current;
        if (db is null)
        {
            // Preference 在项目库内，未打开项目时无法读写（IPreferenceService 契约）
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开项目，无法读写项目设置。");
        }

        return db;
    }
}
