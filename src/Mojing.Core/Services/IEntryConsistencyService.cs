using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 设定库一致性检查服务（Architecture/04 §3 权威签名；M10 §2 规则并集 R01~R11）。
/// </summary>
/// <remarks>
/// 只读红线（M10 §4.2）：本接口无任何写方法——全部为只读 SELECT 查询，绝不自动修改任何数据；
/// 每条发现（ConsistencyFinding）的 Evidence 由查询结果直接格式化，保证"提出的问题 = 查到的证据"。
/// 规则清单：R01 重名/R02 别名冲突/R03 失效链接/R04 关系异常/R05 候选积压（阈值默认 20）/
/// R06 必填字段缺失/R07 事件时间缺失/R08 字段冲突（生日&gt;忌日等）/R09 章节关联失效/R10 引用异常/R11 提及偏移越界。
/// </remarks>
public interface IEntryConsistencyService
{
    /// <summary>
    /// 全量检查 R01~R11（检查中心"开始全书检查"；各规则均为索引查询，数千词条 &lt;5s 目标，M10 §7）。
    /// </summary>
    Task<IReadOnlyList<ConsistencyFinding>> CheckAllAsync(CancellationToken ct);

    /// <summary>
    /// 单词条局部检查（词条详情保存后即时路径，M10 §3.1：R01/R02/R05/R06/R08/R10(b) 中与本词条相关的子集，毫秒级）。
    /// </summary>
    Task<IReadOnlyList<ConsistencyFinding>> CheckEntryAsync(int entryId, CancellationToken ct);
}
