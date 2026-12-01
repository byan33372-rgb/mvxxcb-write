using Mojing.Core.Algorithms;
using Mojing.Core.Enums;
using Xunit;

namespace Mojing.Tests.Story;

/// <summary>
/// 排序键解析器用例（Quality 计划 TC-T01：全序正确性 + 解析失败入哨兵）。
/// 覆盖：公历精确日 / 中文纪元年份 / 仅年 / 模糊档（M0 §1.2 归档表）/ 相对锚点偏移（含缺锚点拒绝）/
/// 仅先后（OrderOnly 递增段）/ 解析失败哨兵 0 / 混排单调性 / 精度归类。
/// 纯算法零 IO：不建库、不开连接，直接驱动 <see cref="TimeKeyResolver"/>。
/// </summary>
public sealed class TimeKeyResolverTests
{
    private static readonly long NoAnchor = 0L; // 未锚定哨兵（AD-026：key=0 = 待定区）

    // ============ 精确时间（Exact） ============

    /// <summary>TC-T01-A：公历精确日「2026年3月8日」→ 年段(2026+500000)×10^6 + 月带 3×10^4 + 位次 8×10^2。</summary>
    [Fact]
    public void ExactGregorianDate_ComposesSegmentedKey()
    {
        var resolver = new TimeKeyResolver();

        // 手算基准：502026×10^6 + 30000 + 800 = 502026030800
        Assert.Equal(502_026_030_800L, resolver.Resolve("2026年3月8日", null));

        // 纪元段叠加（era_seq=2）：2×10^12 + 纪元内键
        Assert.Equal(2_502_026_030_800L, resolver.Resolve("2026年3月8日", null, eraSeq: 2));
    }

    /// <summary>TC-T01-B：中文纪元年份「三年三月」→ 年=3、月带 3、位次月中 15（Month 精度）。</summary>
    [Fact]
    public void ChineseEraYearMonth_MapsMidMonthPosition()
    {
        var resolver = new TimeKeyResolver();

        // 手算基准：500003×10^6 + 30000 + 1500 = 500003031500
        Assert.Equal(500_003_031_500L, resolver.Resolve("三年三月", null));
    }

    /// <summary>TC-T01-C：中文月日「三年三月八日」按精确日解析（3,8）。</summary>
    [Fact]
    public void ChineseMonthDay_MapsExactDay()
    {
        var resolver = new TimeKeyResolver();

        // 500003×10^6 + 30000 + 800 = 500003030800
        Assert.Equal(500_003_030_800L, resolver.Resolve("三年三月八日", null));
    }

    // ============ 模糊时间（M0 §1.2 归档表定稿值） ============

    /// <summary>TC-T01-D：模糊档定稿映射——深秋→(10,15)、冬→(11,25)、年初→(1,1)、仅年→年中(6,15)。</summary>
    [Fact]
    public void FuzzyWords_MapToArchivedBands()
    {
        var resolver = new TimeKeyResolver();

        // 裸模糊词：年段 = (0+500000)×10^6 = 500000×10^6
        Assert.Equal(1_500_000_101_500L, resolver.Resolve("深秋", null, eraSeq: 1)); // 1×10^12 + 500000×10^6 + 10×10^4 + 15×10^2
        Assert.Equal(500_000_112_500L, resolver.Resolve("冬", null));               // 500000×10^6 + 11×10^4 + 25×10^2
        Assert.Equal(500_000_010_100L, resolver.Resolve("年初", null));             // 500000×10^6 + 1×10^4 + 1×10^2

        // 带年份模糊：「2025年冬」→ 纪元段 1×10^12 + 年段 502025×10^6 + 11×10^4 + 25×10^2
        Assert.Equal(1_502_025_112_500L, resolver.Resolve("2025年冬", null, eraSeq: 1));

        // 仅年：X年 → 年中 (6,15)
        Assert.Equal(502_026_061_500L, resolver.Resolve("2026年", null));
    }

    // ============ 相对时间（强制锚点，AD-026） ============

    /// <summary>TC-T01-E：相对偏移——N 年→+N×10^6、N 月→+N×10^4、次日→+1×10^2；缺锚点一律哨兵 0。</summary>
    [Fact]
    public void RelativeOffsets_AddToAnchor_MissingAnchorFallsToSentinel()
    {
        var resolver = new TimeKeyResolver();
        const long anchor = 502_026_030_800L; // 2026年3月8日（无纪元段）

        Assert.Equal(anchor + 3_000_000L, resolver.Resolve("三年后", anchor));       // N 年 → +N×10^6
        Assert.Equal(anchor + 30_000L, resolver.Resolve("三个月后", anchor));        // N 月 → +N×10^4
        Assert.Equal(anchor + 100L, resolver.Resolve("次日", anchor));               // 次日 → +1×10^2
        Assert.Equal(anchor, resolver.Resolve("当日", anchor));                      // 当日 → 同锚点键
        Assert.Equal(anchor - 3_000_000L, resolver.Resolve("三年前", anchor));       // 回溯偏移

        // 强制锚点：缺锚点的相对时间全部落待定区（M0 §1.1 红线）
        Assert.Equal(NoAnchor, resolver.Resolve("三年后", null));
        Assert.Equal(NoAnchor, resolver.Resolve("次日", null));
        Assert.Equal(NoAnchor, resolver.Resolve("十年前", null)); // 无锚点
        Assert.Equal(NoAnchor, resolver.Resolve("十年前", 500L)); // 偏移后 ≤0 落待定区
    }

    // ============ 仅先后关系（OrderOnly 递增段） ============

    /// <summary>TC-T01-F：空白原文 = 仅先后——有锚点取锚点 +1 递增段；无锚点入待定区。</summary>
    [Fact]
    public void OrderOnly_IncrementsPastAnchor()
    {
        var resolver = new TimeKeyResolver();
        const long anchor = 502_026_030_800L;

        Assert.Equal(anchor + 1, resolver.Resolve(null, anchor));
        Assert.Equal(anchor + 1, resolver.Resolve("   ", anchor)); // 空白等价仅先后
        Assert.Equal(NoAnchor, resolver.Resolve(null, null));      // 无锚点 → 待定区
    }

    // ============ 解析失败 → 哨兵 0（AD-026 待定区） ============

    /// <summary>TC-T01-G：无法识别的原文/越界月份一律哨兵 0，不猜测默认日期、不静默丢弃。</summary>
    [Fact]
    public void UnparseableText_FallsToSentinelZero()
    {
        var resolver = new TimeKeyResolver();

        Assert.Equal(NoAnchor, resolver.Resolve("完全无法解析的一句闲话", null));
        Assert.Equal(NoAnchor, resolver.Resolve("13月8日", null));    // 月带越界（>12）
        Assert.Equal(NoAnchor, resolver.Resolve("2026年13月", null)); // 月带越界
        Assert.Equal(NoAnchor, resolver.Resolve("永昌深秋", null));   // 纪元名前缀提不出年份
    }

    // ============ 混排单调性（TC-T01 核心：四类输入统一全序） ============

    /// <summary>
    /// TC-T01-H：精确/模糊/相对/仅先后混排后排序键严格单调递增——
    /// 2025冬 &lt; 2026-3-8 &lt; 三年后(=2029-3-8) &lt; 2029冬 &lt; 仅先后(+1)。
    /// </summary>
    [Fact]
    public void MixedInputs_ProduceStrictlyMonotonicKeys()
    {
        var resolver = new TimeKeyResolver();

        var keys = new List<long>
        {
            resolver.Resolve("2025年冬", null, eraSeq: 1),                       // 1,005,025,112,500
            resolver.Resolve("2026年3月8日", null, eraSeq: 1),                   // 1,005,026,030,800
            resolver.Resolve("三年后", resolver.Resolve("2026年3月8日", null, 1), 1), // 相对锚定 = +3×10^6
            resolver.Resolve("2029年冬", null, eraSeq: 1),                       // 1,005,029,112,500
            resolver.Resolve(null, resolver.Resolve("2029年冬", null, 1), 1),    // 仅先后 = 前者 +1
        };

        for (var i = 1; i < keys.Count; i++)
        {
            Assert.True(keys[i] > keys[i - 1],
                $"第 {i} 个键应严格大于前一个：{keys[i - 1]} !< {keys[i]}");
        }
    }

    // ============ 精度归类（服务层落库 time_precision 的依据） ============

    /// <summary>TC-T01-I：ClassifyPrecision——月日齐全 Exact / 仅月 Month / 模糊词与仅年 Fuzzy / 空白 OrderOnly。</summary>
    [Fact]
    public void ClassifyPrecision_MatchesInputShape()
    {
        Assert.Equal(TimePrecision.Exact, TimeKeyResolver.ClassifyPrecision("2026年3月8日"));
        Assert.Equal(TimePrecision.Month, TimeKeyResolver.ClassifyPrecision("2026年3月"));
        Assert.Equal(TimePrecision.Month, TimeKeyResolver.ClassifyPrecision("三年三月"));
        Assert.Equal(TimePrecision.Fuzzy, TimeKeyResolver.ClassifyPrecision("深秋"));
        Assert.Equal(TimePrecision.Fuzzy, TimeKeyResolver.ClassifyPrecision("三年"));
        Assert.Equal(TimePrecision.OrderOnly, TimeKeyResolver.ClassifyPrecision(null));
        Assert.Equal(TimePrecision.OrderOnly, TimeKeyResolver.ClassifyPrecision("  "));
    }

    // ============ 组装钳制（越界安全） ============

    /// <summary>TC-T01-J：Compose 各段越界钳制——era 99999→9999、年 ±50 万年外钳边、整体仍为合法正键。</summary>
    [Fact]
    public void Compose_ClampsSegmentsIntoSafeRange()
    {
        Assert.Equal(TimeKeyResolver.Compose(9999, 0, 12, 31, 99), TimeKeyResolver.Compose(99999, 0, 12, 31, 99)); // era 钳 9999
        Assert.Equal(TimeKeyResolver.Compose(0, -500_000, 1, 1, 0), TimeKeyResolver.Compose(0, -900_000, 1, 1, 0)); // 年段下限钳 0
        Assert.Equal(TimeKeyResolver.Compose(0, 499_999, 12, 31, 99), TimeKeyResolver.Compose(0, 900_000, 12, 31, 99)); // 年段上限钳 999999
        Assert.True(TimeKeyResolver.Compose(9999, 499_999, 12, 31, 99) < 10_000_000_000_000_000L); // 整体 < 10^16 落 long
    }
}
