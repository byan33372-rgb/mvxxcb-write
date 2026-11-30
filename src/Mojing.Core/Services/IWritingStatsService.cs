using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 写作统计服务契约（Architecture/04 §2 权威签名；A07 统计页，Modules/08 定稿）。
/// 只读聚合 DailyWritingStat/Chapter 缓存列（字数口径非空白字符 AD-007），不重复计算；
/// 写目标单行 upsert；目标变更不回算历史统计（历史恒为当时真实记录）。
/// DailyWritingStat 行由编辑器保存事务原子写入（A04 承载事务边界），本服务不写该表。
/// </summary>
public interface IWritingStatsService
{
    /// <summary>读取项目写作目标（WritingGoal 恒一行 id=1；行缺失时惰性初始化默认行）。</summary>
    Task<WritingGoalDto> GetGoalAsync(CancellationToken ct);

    /// <summary>
    /// 保存写作目标（单行 upsert；三字段非负、全书目标 &lt;10^9 防误输入；同事务刷新 updated_at）。
    /// </summary>
    /// <exception cref="MojingException">目标为负 / 超 10^9 上限（InvalidArgument）。</exception>
    Task<WritingGoalDto> SaveGoalAsync(WritingGoalDto goal, CancellationToken ct);

    /// <summary>
    /// 每日统计（S-02/S-04）：按日期范围取 DailyWritingStat 行（三分并列口径 AD-041），
    /// 并计算连续写作天数——chapters_touched&gt;0 即写作日（AD-062），截至今天、今天未写作则截至昨天，中断归零。
    /// </summary>
    /// <param name="range">日期范围（两端含；From &gt; To 时抛参数异常）。</param>
    /// <exception cref="MojingException">范围非法（InvalidArgument）。</exception>
    Task<DailyStatsDto> GetDailyAsync(DateRange range, CancellationToken ct);

    /// <summary>
    /// 章节统计（S-03）：各章/各卷字数、平均章长（分母=非空章节）、已完成章平均、四态完成分布、更新时间。
    /// 一次聚合查询取数，其他模块复用同一接口禁止自算（M8 §6 口径统一原则）。
    /// </summary>
    Task<ChapterStatsDto> GetChapterStatsAsync(CancellationToken ct);

    /// <summary>
    /// 目标进度（S-01）：目标字数/当前字数（Σ word_count 非删除章）/剩余/进度百分比/计划完成日期倒推每日应写目标。
    /// 进度按净口径（与 Product/02 §4 注 4 一致）；今日达成=当日 words_net ≥ daily_target_words。
    /// </summary>
    Task<WritingProgressDto> GetProgressAsync(CancellationToken ct);
}
