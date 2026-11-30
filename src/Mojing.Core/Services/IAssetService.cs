using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 资源文件服务（Architecture/04 §3 权威签名；AD-035/067）：项目 attachments/ 资源的导入、去重、读取与孤儿清理。
/// </summary>
/// <remarks>
/// 存储规则（Security/03 §4 + Modules/04 §6）：内容寻址 sha256 去重——同内容仅存一份物理文件
/// （attachments/&lt;sha 前 2 位&gt;/&lt;sha&gt;.&lt;扩展名&gt;），命中已有资源时引用计数 +1 复用；
/// 缩略图 256px 长边 JPEG q85（AD-067），存 thumbs/&lt;sha 前 2 位&gt;/&lt;sha&gt;_t.jpg，一次生成永久复用。
/// 导入白名单 png/jpg/jpeg/webp/gif、单图 ≤20MB（AD-067）；导入完成即与用户原文件脱钩。
/// 删除红线：ref_count=0（孤儿）才允许物理删除文件与登记行；绝不自动删除仍被引用的资源。
/// </remarks>
public interface IAssetService
{
    /// <summary>
    /// 导入资源：校验白名单/大小 → 计算 sha256 → 命中已有资源则 ref_count+1 复用（不重复落盘），
    /// 否则复制进 attachments/ + 读取宽高 + 生成缩略图 + 登记 AssetFile（ref_count=1），单事务登记。
    /// </summary>
    /// <param name="projectId">项目主键（单库单项目恒 1，仅作存在性校验；ProjectDatabase 无 project_id 列）。</param>
    /// <param name="sourcePath">用户原始文件绝对路径（只读源，服务不修改/不依赖其后续存在）。</param>
    /// <returns>资源 DTO（含 sha256/宽高/缩略图路径/最新引用计数）。</returns>
    /// <exception cref="MojingException">文件不存在/扩展名不在白名单/超 20MB/解码 IO 失败（InvalidArgument/AssetMissing）。</exception>
    Task<AssetDto> ImportAsync(int projectId, string sourcePath, CancellationToken ct);

    /// <summary>
    /// 读取资源 DTO；不存在返回 null（展示层按需处理）。
    /// </summary>
    Task<AssetDto?> GetAsync(long assetId, CancellationToken ct);

    /// <summary>
    /// 孤儿清理：仅当 ref_count=0 时删除登记行 + 物理文件 + 缩略图文件（Modules/04 §6.4 孤儿清单的执行入口；
    /// ref_count≠0 抛 InvalidArgument 拒绝，绝不自动删除被引用资源）。
    /// </summary>
    Task DeleteIfUnreferencedAsync(long assetId, CancellationToken ct);
}
