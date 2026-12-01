using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 设定库词条服务（Architecture/04 §3 权威签名）：词条 CRUD、别名、属性字段、类型化语义关系、弱引用参见、
/// 图片集、收藏与出场查询的统一入口。
/// </summary>
/// <remarks>
/// 红线：①Create 按类型批量插入 EntryFieldDefinition 预置模板字段值行（Modules/04 §3.3，空值行，作者可增删）；
/// ②AddRelation 同向+反向去重（M0 §5 双向一致性四规则）；③GetRelations/GetAppearance 查询即 from+to 双向合并展示；
/// ④删除=单事务 DELETE Entry（DB 级联）+删除前影响面查询返回；⑤写操作提交后广播 EntriesChangedMessage（AD-066 批量签名）。
/// 关系图（Modules/05）与本服务的关系：图侧对数据完全只读，关系增删改的唯一入口在本服务。
/// </remarks>
public interface IEntryService
{
    /// <summary>
    /// 搜索词条（entry_fts 全文 + 名称/别名 LIKE 合并，Modules/04 §10；name 命中优先排序）。
    /// </summary>
    /// <param name="keyword">关键词（空白返回空集）。</param>
    /// <param name="entryType">类型过滤（null=全部；非法值按全部处理）。</param>
    /// <returns>命中词条列表（最多 200 条）。</returns>
    Task<IReadOnlyList<EntryDto>> SearchAsync(string keyword, string? entryType, CancellationToken ct);

    /// <summary>按名称精确查找（同名候选消歧数据源，Modules/04 §9；返回全部同名词条）。</summary>
    Task<IReadOnlyList<EntryDto>> FindByNameAsync(string name, CancellationToken ct);

    /// <summary>
    /// 装载词条详情（详情页八区载荷：基本信息+别名+字段+图片+关系+链接+出场统计）。
    /// </summary>
    /// <exception cref="MojingException">词条不存在（EntryNotFound）。</exception>
    Task<EntryDetailDto> GetDetailAsync(int entryId, CancellationToken ct);

    /// <summary>
    /// 新建词条：插入 Entry 行 + 按类型预置模板字段（EntryFieldValue 空值行）+ 同步 entry_fts，单事务。
    /// 同名词条允许并存（仅返回由调用方经 FindByNameAsync 提示，Modules/04 §9.1）。
    /// </summary>
    /// <param name="entryType">类型文本（六类枚举名；非法值抛 InvalidArgument）。</param>
    /// <param name="name">词条名（空白拒绝）。</param>
    /// <param name="summary">一句话摘要（可空）。</param>
    /// <returns>新词条主键。</returns>
    Task<int> CreateAsync(string entryType, string name, string summary, CancellationToken ct);

    /// <summary>
    /// 更新基本信息（name/summary/detail_text 传 null 表示该列不变）。重命名不回改既有 Mention.matched_text（Modules/04 §9.4）。
    /// </summary>
    Task UpdateAsync(int entryId, string? name, string? summary, string? detailText, CancellationToken ct);

    /// <summary>
    /// 删除词条（单事务 DELETE Entry，DB 级联清理别名/字段值/关系/链接/提及/图片关联；
    /// 删除前在事务内查询影响面随返回值交 UI 确认展示）。
    /// </summary>
    Task<EntryDeleteImpactDto> DeleteAsync(int entryId, CancellationToken ct);

    /// <summary>
    /// 新增别名（UNIQUE(entry_id, alias_text)，重复抛 InvalidArgument；单字别名可登记但排除自动扫描，AD-025 Q2）。
    /// </summary>
    Task<int> AddAliasAsync(int entryId, string aliasText, CancellationToken ct);

    /// <summary>删除别名行（别名不存在抛 InvalidArgument）。</summary>
    Task RemoveAliasAsync(int aliasId, CancellationToken ct);

    /// <summary>
    /// 保存字段值（upsert：UNIQUE(entry_id, field_id)；定义 entry_type 须与词条一致；Number/Bool 新写入即时校验，Modules/04 §3.2）。
    /// </summary>
    Task SaveFieldAsync(int entryId, int definitionId, string valueText, CancellationToken ct);

    /// <summary>
    /// 新增类型化语义关系（同向+反向去重：已存在同 rel_type 的 (A,B) 或 (B,A) 行时抛 InvalidArgument；
    /// 自环 from=to 抛 InvalidArgument，与 DB CHECK 双保险）。
    /// </summary>
    /// <param name="relType">关系类型文本（开放词表；Custom 时 relText 必填）。</param>
    /// <param name="relText">关系说明（可空）。</param>
    /// <param name="bidirectional">是否对称关系。</param>
    /// <returns>新关系行主键。</returns>
    Task<int> AddRelationAsync(int fromEntryId, int toEntryId, string relType, string relText, bool bidirectional, CancellationToken ct);

    /// <summary>删除语义关系行（不存在抛 InvalidArgument）。</summary>
    Task RemoveRelationAsync(int relationId, CancellationToken ct);

    /// <summary>装载词条的全部语义关系（idx_relation_from/to 双索引查询 from+to 双向合并）。</summary>
    Task<IReadOnlyList<EntryRelationDto>> GetRelationsAsync(int entryId, CancellationToken ct);

    /// <summary>
    /// 出场查询（入口 A，Modules/04 §8.1）：Confirmed 提及按卷章序排序；includeCandidates=true 时附带候选（标注待确认）。
    /// Ignored 永不计入。
    /// </summary>
    Task<IReadOnlyList<MentionDto>> GetAppearanceAsync(int entryId, bool includeCandidates, CancellationToken ct);

    /// <summary>
    /// 添加词条图片：经 IAssetService.ImportAsync 导入资源（sha256 去重 + 缩略图 + 引用计数）后登记 EntryImage 行。
    /// </summary>
    /// <param name="sourcePath">用户原始图片路径（服务内部复制进项目 attachments/，导入完成即与原文件脱钩）。</param>
    /// <returns>EntryImage 行主键。</returns>
    Task<int> AddImageAsync(int entryId, string sourcePath, CancellationToken ct);

    /// <summary>删除词条图片行（引用计数−1；归 0 转孤儿登记，不自动删物理文件，Modules/04 §6.3）。</summary>
    Task RemoveImageAsync(int entryImageId, CancellationToken ct);

    /// <summary>图片集重排（同事务批量更新 sort_order 为 0..N-1 连续值；同词条内唯一）。</summary>
    Task ReorderImagesAsync(int entryId, IReadOnlyList<int> imageIdsInOrder, CancellationToken ct);

    /// <summary>更新图注（行内编辑失焦保存）。</summary>
    Task UpdateImageCaptionAsync(int entryImageId, string caption, CancellationToken ct);

    /// <summary>设置/取消收藏（favorite 0/1，AD-048；广播 FavoriteChanged）。</summary>
    Task SetFavoriteAsync(int entryId, bool favorite, CancellationToken ct);

    /// <summary>
    /// 新增弱引用参见（UNIQUE(from_entry_id, to_entry_id) 去重；自环拒绝；无类型语义仅导航，Modules/04 §7.2）。
    /// </summary>
    Task<int> AddLinkAsync(int fromEntryId, int toEntryId, string note, CancellationToken ct);

    /// <summary>删除参见链接行（不存在抛 InvalidArgument）。</summary>
    Task RemoveLinkAsync(int linkId, CancellationToken ct);
}
