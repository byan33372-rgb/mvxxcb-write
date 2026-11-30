namespace Mojing.Core.Services;

/// <summary>
/// 全局搜索 12 域枚举（Modules/11 §2；实现期新增枚举，待 Architecture/04 §2 补登记）。
/// 正文/素材/词条为 FTS 或降级 LIKE 域，其余域恒 LIKE 顺序扫描（AD-042 允许）。
/// </summary>
public enum SearchDomain
{
    /// <summary>正文（Chapter.body_text）。</summary>
    ChapterBody,

    /// <summary>章节标题（Volume.title + Chapter.title）。</summary>
    ChapterTitle,

    /// <summary>批注（Annotation.note_text）。</summary>
    Annotation,

    /// <summary>素材（Material + MaterialExcerpt；摘录命中标注"摘录"）。</summary>
    Material,

    /// <summary>人物词条（Entry type=Character）。</summary>
    EntryCharacter,

    /// <summary>地点词条（Entry type=Location）。</summary>
    EntryLocation,

    /// <summary>组织词条（Entry type=Organization）。</summary>
    EntryOrganization,

    /// <summary>物品词条（Entry type=Item）。</summary>
    EntryItem,

    /// <summary>事件词条（Entry type=Event）。</summary>
    EntryEvent,

    /// <summary>概念词条（Entry type=Concept）。</summary>
    EntryConcept,

    /// <summary>剧情卡（PlotCard.title/content）。</summary>
    PlotCard,

    /// <summary>伏笔（Foreshadow.title/note）。</summary>
    Foreshadow,
}

/// <summary>
/// 全局搜索查询（Modules/11 §3；300ms 防抖与取消由 VM 层负责，服务不做防抖）。
/// </summary>
/// <param name="Keyword">关键词（子串字面量；FTS 域内部统一双引号转义，禁止当查询语法）。</param>
/// <param name="Domains">类型筛选；null/空 = 全部 12 域（Modules/11 §3 空选视为全选）。</param>
/// <param name="ExactMatch">精确匹配：FTS 域短语查询；LIKE 域等价包含（界面如实标注）；名称/标题完全相等命中置顶。</param>
/// <param name="IncludeAlias">词条域是否含别名检索（EntryAlias；别名命中在 Context 标注"别名：X"）。</param>
/// <param name="Limit">每域返回上限（分页由 VM 按 Limit 递增重查实现；单域硬上限由调用方约束）。</param>
public sealed record GlobalSearchQuery(
    string Keyword,
    IReadOnlyList<SearchDomain>? Domains,
    bool ExactMatch = false,
    bool IncludeAlias = true,
    int Limit = 20);

/// <summary>
/// 统一搜索命中（Modules/11 §4 结果统一展示；命名冲突说明：既有 SearchHitDto 为章内正文搜索专用，
/// 本 DTO 为全局搜索统一结果，Agent 05 实现期新增，待契约补登记）。
/// </summary>
/// <param name="ObjectId">域内对象主键（章/批注/素材/词条/剧情卡/伏笔 id；卷标题命中为卷 id）。</param>
/// <param name="Domain">所属搜索域。</param>
/// <param name="DomainLabel">域中文标签（正文/章节/批注/素材/人物/地点/组织/物品/事件/概念/剧情卡/伏笔）。</param>
/// <param name="Title">结果名称（章名/素材名/词条名/卡名/伏笔名；跳转展示主文本）。</param>
/// <param name="Context">上下文片段（命中词前后各约 40 字符；摘录命中带"【摘录】"前缀，别名命中带"别名：X"）。</param>
/// <param name="ChapterId">可跳转章节 id（正文/章节/批注域、伏笔埋设章有值；素材/词条/卡域 null）。</param>
/// <param name="Offset">命中起点偏移（正文/批注域有值；UTF-16 char 索引 0 基，AD-007）。</param>
/// <param name="Length">命中长度（正文/批注域有值，UTF-16 char 数）。</param>
public sealed record GlobalSearchHitDto(
    long ObjectId,
    SearchDomain Domain,
    string DomainLabel,
    string Title,
    string Context,
    int? ChapterId,
    int? Offset,
    int? Length);

/// <summary>
/// 单域结果分组（Modules/11 §6 SearchGroupDto 对齐；组头由 VM 按域折叠渲染）。
/// </summary>
/// <param name="Domain">搜索域。</param>
/// <param name="DomainLabel">域中文标签。</param>
/// <param name="Hits">域内命中（域内排序：名称/别名/标题命中 &gt; 内容命中，Modules/11 §4）。</param>
/// <param name="Partial">true = 该域 2s 超时仅得部分结果（Modules/11 §6 单域超时标注）。</param>
public sealed record GlobalSearchGroupDto(
    SearchDomain Domain,
    string DomainLabel,
    IReadOnlyList<GlobalSearchHitDto> Hits,
    bool Partial);

/// <summary>
/// 全局搜索聚合结果（每域一组，按查询 Domains 顺序返回；无命中的勾选域也返回空组便于 UI 渲染）。
/// </summary>
/// <param name="Keyword">本次查询关键词（去空白后）。</param>
/// <param name="Groups">域分组列表。</param>
/// <param name="TotalHits">全部域命中合计（徽标展示用）。</param>
public sealed record GlobalSearchResult(
    string Keyword,
    IReadOnlyList<GlobalSearchGroupDto> Groups,
    int TotalHits);

/// <summary>
/// 全局搜索聚合服务（Architecture/04 §3 AD-039；实现于 Mojing.Data.Search.GlobalSearchService）。
/// 内部注册 12 个 ISearchProvider 并行执行（Task.WhenAll），单域 2s 超时标注部分结果。
/// </summary>
public interface IGlobalSearchService
{
    /// <summary>
    /// 聚合检索：勾选域并行查询、每域取前 Limit 条、统一为 GlobalSearchHitDto 后按域分组返回。
    /// </summary>
    /// <param name="query">查询（关键词/域筛选/精确匹配/含别名/每域上限）。</param>
    /// <param name="ct">取消令牌（贯穿到各 Provider，VM 防抖取消即取消本次查询）。</param>
    /// <exception cref="MojingException">未打开项目或关键词为空白（InvalidArgument）。</exception>
    Task<GlobalSearchResult> SearchAsync(GlobalSearchQuery query, CancellationToken ct);
}

/// <summary>12 域中文标签静态映射（UI 分组头与测试共用，单一出处）。</summary>
public static class SearchDomainLabels
{
    /// <summary>取域中文标签（未登记枚举值回退枚举名，防损坏数据崩溃）。</summary>
    public static string LabelOf(SearchDomain domain) => domain switch
    {
        SearchDomain.ChapterBody => "正文",
        SearchDomain.ChapterTitle => "章节",
        SearchDomain.Annotation => "批注",
        SearchDomain.Material => "素材",
        SearchDomain.EntryCharacter => "人物",
        SearchDomain.EntryLocation => "地点",
        SearchDomain.EntryOrganization => "组织",
        SearchDomain.EntryItem => "物品",
        SearchDomain.EntryEvent => "事件",
        SearchDomain.EntryConcept => "概念",
        SearchDomain.PlotCard => "剧情卡",
        SearchDomain.Foreshadow => "伏笔",
        _ => domain.ToString(),
    };
}
