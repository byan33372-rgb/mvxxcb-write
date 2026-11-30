using Mojing.Core.Diagnostics;
using Mojing.Core.Services;
using Mojing.Data.Migrations;
using Mojing.Data.Services;
using Mojing.Data.Storage;

namespace Mojing.Tests.Worldview;

/// <summary>
/// 设定库服务层测试宿主：独立临时数据根 + 已打开项目 + 五个服务实例（M4 服务层用例共享装配）。
/// Dispose 时注销扫描服务消息订阅并整体清理临时目录，用例间零串扰。
/// </summary>
internal sealed class WorldviewTestHost : IDisposable
{
    /// <summary>本用例专属临时数据根（系统临时目录下，防测试并行互踩）。</summary>
    public string RootPath { get; }

    /// <summary>数据根提供方（显式根，跳过默认解析逻辑）。</summary>
    public AppPaths Paths { get; }

    /// <summary>项目生命周期服务（打开项目后各服务才有当前库）。</summary>
    public ProjectService Projects { get; }

    /// <summary>词条服务（词条/别名/字段/关系/图片/链接）。</summary>
    public EntryService Entries { get; }

    /// <summary>资源服务（图片导入/去重/孤儿清理）。</summary>
    public AssetService Assets { get; }

    /// <summary>提及扫描服务（防抖时长注入为 80ms，消息路径测试确定性收敛）。</summary>
    public MentionScanService Scanner { get; }

    /// <summary>提及匹配器（扫描服务持有同一实例，直接单测可达）。</summary>
    public MentionMatcher Matcher { get; }

    /// <summary>一致性检查服务（R01~R11 只读）。</summary>
    public EntryConsistencyService Consistency { get; }

    /// <summary>卷章树服务（测试内建章）。</summary>
    public ChapterTreeService Tree { get; }

    /// <summary>章节文档服务（测试内写正文触发保存广播）。</summary>
    public ChapterDocumentService Documents { get; }

    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>创建临时项目并装配全部服务（防抖 80ms 保证消息驱动路径在测试内快速收敛）。</summary>
    public WorldviewTestHost()
    {
        RootPath = Path.Combine(Path.GetTempPath(), $"mojing_wv_{Guid.NewGuid():N}");
        Paths = new AppPaths(RootPath);
        var log = new FileLogWriter(Paths.LogsRoot);
        Projects = new ProjectService(Paths, log);

        // 同步建库并打开（测试宿主构造期完成，用例直接使用）
        var projectName = $"wv{Guid.NewGuid():N}".Substring(0, 12); // ASCII 项目名，避开清洗规则
        var info = Projects.CreateAsync(projectName, Ct).GetAwaiter().GetResult();
        Projects.OpenAsync(info.DbPath, Ct).GetAwaiter().GetResult();

        Matcher = new MentionMatcher();
        Entries = new EntryService(Projects, Projects.OpLog, new AssetService(Projects));
        Assets = new AssetService(Projects);
        Consistency = new EntryConsistencyService(Projects);
        Scanner = new MentionScanService(Projects, Matcher, log, debounceMs: 80); // 防抖缩短，消息路径可确定性等待
        Tree = new ChapterTreeService(Projects, Projects.OpLog, log);
        Documents = new ChapterDocumentService(Projects, Projects.OpLog, log);
    }

    /// <summary>项目库路径（用例内直查 DB 用）。</summary>
    public string DbPath => Db.DbPath;

    /// <summary>当前打开的项目库（ProjectService 经 IProjectDbProvider 显式接口暴露）。</summary>
    public Mojing.Data.Database.ProjectDatabase Db
        => ((Mojing.Data.Services.IProjectDbProvider)Projects).Current
           ?? throw new InvalidOperationException("项目尚未打开");

    /// <summary>清理：注销扫描服务订阅 + 删除整个临时数据根（测试残留零落盘）。</summary>
    public void Dispose()
    {
        Scanner.Dispose();
        try
        {
            Projects.CloseAsync(Ct).GetAwaiter().GetResult();
        }
        catch
        {
            // 关闭失败不影响清理（库句柄随进程退出释放）
        }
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
