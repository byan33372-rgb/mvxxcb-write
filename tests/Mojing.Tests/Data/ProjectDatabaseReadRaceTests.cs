using Dapper;
using Mojing.Data.Database;

namespace Mojing.Tests.Data;

/// <summary>
/// 回归（v0.7.1 交接全量验证）：ReadAsync 在共享读连接上并发执行曾触发
/// Microsoft.Data.Sqlite 内部 List.RemoveAt 越界（SqliteConnection.RemoveCommand 竞态），
/// 实机表现为桥接 Preference.Get 偶发 InternalError（app-20261117.log 04:22:21 实证）。
/// 修复后读操作经读信号量串行化；本用例并发冲击不应抛出任何异常。
/// </summary>
public sealed class ProjectDatabaseReadRaceTests
{
    [Fact]
    public async Task ConcurrentReads_AreSerialized_NoException()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mj-readrace-{Guid.NewGuid():N}.chajian");
        try
        {
            await using var db = new ProjectDatabase(path);

            // 高强度并发读同一连接（混合 Dapper 行查询与标量查询，动作内随机微延迟扩大
            // 命令开/关重叠窗口）：未修复时 Microsoft.Data.Sqlite 连接命令表并发增删
            // 会抛 ArgumentOutOfRangeException；修复后全部正常返回。
            var rng = new Random(20261117);
            var tasks = Enumerable.Range(0, 1200).Select(_ => Task.Run(async () =>
            {
                var delay = rng.Next(0, 4);
                if (delay > 0)
                {
                    await Task.Delay(delay);
                }
                var v = await db.ReadAsync(async conn =>
                    await conn.QueryFirstOrDefaultAsync<long>("SELECT 41 + 1;"));
                Assert.Equal(42L, v);
            }));
            await Task.WhenAll(tasks);
        }
        finally
        {
            try { File.Delete(path); } catch { /* 临时文件清理失败不影响结论 */ }
        }
    }
}
