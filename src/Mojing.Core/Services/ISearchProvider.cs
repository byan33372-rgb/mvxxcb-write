namespace Mojing.Core.Services;

/// <summary>
/// 单域搜索 Provider（Architecture/04 §3 + Modules/11 §6；每域一个实现，注册进聚合服务，
/// 新增域 = 新增 Provider，不改聚合逻辑）。签名偏差登记：原契约 SearchAsync(string, SearchOptions)
/// 与章内正文搜索既有 SearchHitDto 冲突，实现期统一改为 GlobalSearchQuery → GlobalSearchHitDto（任务指令裁决）。
/// </summary>
public interface ISearchProvider
{
    /// <summary>本 Provider 负责的搜索域（聚合服务按域枚举分发与去重）。</summary>
    SearchDomain Domain { get; }

    /// <summary>
    /// 域内检索：返回前 query.Limit 条命中（域内排序 = 名称/别名/标题命中 &gt; 内容命中，Modules/11 §4）。
    /// 实现须全异步、参数化 SQL；FTS 查询词双引号转义为子串字面量（禁止当查询语法，Modules/11 §3）。
    /// </summary>
    /// <param name="query">查询（Keyword 已由聚合服务去空白；Domains/IncludeAlias/ExactMatch/Limit 语义见记录定义）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="MojingException">未打开项目（InvalidArgument）；数据访问异常统一转译中文话术。</exception>
    Task<IReadOnlyList<GlobalSearchHitDto>> SearchAsync(GlobalSearchQuery query, CancellationToken ct);
}
