using Mojing.Core.Enums;

namespace Mojing.Core.Algorithms;

/// <summary>
/// 故事时间排序键解析契约（Architecture/04 §2 权威签名；A07 时间线）。
/// 实现要求：纯算法零 IO（不查库、不读文件）；解析失败返回哨兵 0 = 未锚定待定区（AD-026）。
/// </summary>
public interface ITimeKeyResolver
{
    /// <summary>
    /// 解析时间原文为十六位分段排序键（M0 §1.1：era_seq×10^12+(year+500000)×10^6+month_band×10^4+day_pos×10^2+tie_seq）。
    /// 相对时间（"三年后""次日"）必须提供锚点键（由服务层查库传入），否则返回哨兵 0（AD-026 强制锚点）。
    /// </summary>
    /// <param name="storyTimeRaw">时间原文（原样保留口径，解析不回写原文）。</param>
    /// <param name="anchorKey">锚点事件的排序键；null 或 ≤0 视为未锚定。</param>
    /// <returns>排序键；解析失败/缺锚点返回 0（待定区哨兵）。</returns>
    long Resolve(string? storyTimeRaw, long? anchorKey);
}

/// <summary>
/// 排序键解析器（<see cref="ITimeKeyResolver"/> 实现，M0 §1.1/§1.2 定稿算法）。
/// 主要职责：六类时间输入统一折算为 16 位分段键——公历精确日 / 虚构纪元年份 / 相对锚点偏移 / 模糊档位 / 仅先后（OrderOnly 递增段）/ 解析失败哨兵。
/// 所属 Mojing.Core；被 Mojing.Data 的 TimelineService 调用（锚点键与纪元序由服务查库传入，本类零 IO）。
/// </summary>
/// <remarks>
/// 分段上限（M0 §1.1 核算）：era_seq 0..9999、年段 0..999999（偏移 +500000 支持 ±50 万年）、月带 1..12、位次 1..31、tie_seq 0..99；
/// 整体 &lt; 10^16 恒落在 long 内。越界一律钳制不抛异常（只排序不校验原则）。
/// </remarks>
public sealed class TimeKeyResolver : ITimeKeyResolver
{
    /// <summary>纪元段位权（era_seq × 10^12）。</summary>
    public const long EraScale = 1_000_000_000_000L;

    /// <summary>年段位权（(year+500000) × 10^6）。</summary>
    public const long YearScale = 1_000_000L;

    /// <summary>月带位权（month_band × 10^4）。</summary>
    public const long MonthScale = 10_000L;

    /// <summary>日位次位权（day_pos × 10^2）。</summary>
    public const long DayScale = 100L;

    /// <summary>未锚定待定区哨兵键（AD-026：key=0 恒 NOT NULL，置灰置顶）。</summary>
    public const long UnanchoredKey = 0L;

    /// <summary>纪元段上限（9999 × 10^12 &lt; 10^16）。</summary>
    public const long MaxEraSeq = 9999L;

    /// <summary>年段上限（偏移后 999999 × 10^6 &lt; 10^12）。</summary>
    public const long MaxYearSegment = 999999L;

    /// <summary>tie_seq 上限（同位次微调 0..99）。</summary>
    public const int MaxTieSeq = 99;

    /// <summary>相对时间偏移越界（锚点偏移后 ≤0）同样落待定区。</summary>
    private const long MinKeyFloor = 1L;

    /// <summary>
    /// 组装十六位分段键（各段越界钳制；供服务层与拖动定序复用）。
    /// </summary>
    /// <param name="eraSeq">纪元序（StoryEra.sort_order，越界钳 0..9999）。</param>
    /// <param name="year">虚构/公历年份（内部 +500000 偏移后钳 0..999999）。</param>
    /// <param name="monthBand">月带（钳 0..12）。</param>
    /// <param name="dayPos">日位次（钳 0..31）。</param>
    /// <param name="tieSeq">同位次微调（钳 0..99）。</param>
    /// <returns>16 位分段排序键（恒 ≥0）。</returns>
    public static long Compose(long eraSeq, long year, long monthBand, long dayPos, int tieSeq)
    {
        // 各段钳制保证整体 < 10^16（M0 §1.1 核算），防止作者输入越界值撑爆排序语义
        var eraSegment = Math.Clamp(eraSeq, 0, MaxEraSeq) * EraScale;
        var yearSegment = Math.Clamp(year + 500_000, 0, MaxYearSegment) * YearScale; // 年段下限钳 0（M0 §1.1）
        var monthSegment = Math.Clamp(monthBand, 0, 12) * MonthScale;
        var daySegment = Math.Clamp(dayPos, 0, 31) * DayScale;
        var tieSegment = Math.Clamp(tieSeq, 0, MaxTieSeq);
        return eraSegment + yearSegment + monthSegment + daySegment + tieSegment;
    }

    /// <inheritdoc />
    public long Resolve(string? storyTimeRaw, long? anchorKey)
        => Resolve(storyTimeRaw, anchorKey, eraSeq: 0); // 契约签名缺纪元上下文，按无纪元（era_seq=0）解析；带纪元走三参重载

    /// <summary>
    /// 带纪元序解析（TimelineService 实际入口）：纪元段由服务层查库取得 sort_order 后传入。
    /// 相对时间忽略 eraSeq——锚点键自带纪元段，偏移在其上叠加（跨纪元推算被 M0"只排序不校验"原则禁止，故直接继承锚点）。
    /// </summary>
    /// <param name="storyTimeRaw">时间原文；null/空白 = 仅先后关系（OrderOnly）。</param>
    /// <param name="anchorKey">锚点事件键（相对时间必需；OrderOnly 递增段也以它为基准）。</param>
    /// <param name="eraSeq">当前纪元序（非相对路径使用）。</param>
    /// <returns>排序键；失败返回哨兵 0（待定区，AD-026）。</returns>
    public long Resolve(string? storyTimeRaw, long? anchorKey, long eraSeq)
    {
        var anchor = anchorKey is > 0 ? anchorKey.Value : 0L; // 归一化锚点：≤0 一律视为未锚定

        // 空白原文 = 仅先后关系（OrderOnly）：以锚点为基准取递增段（+1），无锚点落待定区
        if (string.IsNullOrWhiteSpace(storyTimeRaw))
        {
            return anchor > 0 ? anchor + 1 : UnanchoredKey;
        }

        var raw = storyTimeRaw.Trim();

        // ---- 相对时间（强制锚点，AD-026）：解析成功但无锚点 → 哨兵 0 ----
        if (TryParseRelative(raw, out var relativeOffset))
        {
            if (anchor <= 0)
            {
                return UnanchoredKey; // 相对时间拒绝/缺失锚定 → 待定区（M0 §1.1 红线）
            }
            // 锚点 + 偏移：N 年→+N×10^6、N 月→+N×10^4、N 日→+N×10^2（M0 §1.1）
            var shifted = anchor + relativeOffset;
            return shifted < MinKeyFloor ? UnanchoredKey : shifted; // 退到 ≤0（如"十年前"越过时间原点）落待定区
        }

        // ---- 精确/模糊时间 → 各段拆解后组装（纪元段用调用方传入的 eraSeq） ----
        if (!TryParseAbsolute(raw, out var parsed))
        {
            return UnanchoredKey; // 解析失败（无法识别的时间文本）→ 待定区（AD-026：不猜测默认日期）
        }

        return Compose(eraSeq, parsed.Year, parsed.MonthBand, parsed.DayPos, tieSeq: 0); // tie_seq 由拖动定序服务侧调整，解析恒 0
    }

    /// <summary>
    /// 判断原文是否为相对时间表达（"N 年后""次日"等）——供服务层决定精度是否继承锚点（M0 §3.1 第 3 类）。
    /// 纯算法零 IO；空白原文恒 false（走 OrderOnly 分支）。
    /// </summary>
    public static bool IsRelative(string? storyTimeRaw)
        => !string.IsNullOrWhiteSpace(storyTimeRaw) && TryParseRelative(storyTimeRaw.Trim(), out _);

    /// <summary>
    /// 分类时间精度（TimelineService 落库 time_precision 用；相对时间精度由服务层继承锚点，不在本方法）。
    /// 纯算法：与 <see cref="TryParseAbsolute"/> 同一套解析，不产生第二次歧义。
    /// </summary>
    /// <param name="storyTimeRaw">时间原文。</param>
    /// <returns>精度枚举；空白原文返回 OrderOnly（DB CHECK 仅锁 Exact/Month/Fuzzy，落库前由服务层映射为 Fuzzy）。</returns>
    public static TimePrecision ClassifyPrecision(string? storyTimeRaw)
    {
        if (string.IsNullOrWhiteSpace(storyTimeRaw))
        {
            return TimePrecision.OrderOnly; // 仅先后关系（M6 §3.1 第 5 类；DB 落 Fuzzy + UI 徽标）
        }

        if (TryParseRelative(storyTimeRaw.Trim(), out _))
        {
            return TimePrecision.Fuzzy; // 相对时间静态分类为模糊；实际精度由服务层继承锚点事件
        }

        if (!TryParseAbsolute(storyTimeRaw.Trim(), out var parsed))
        {
            return TimePrecision.Fuzzy; // 解析失败落待定区，精度存 Fuzzy 不参与轴定位
        }

        return parsed switch
        {
            { Kind: ParsedKind.ExactDate } => TimePrecision.Exact,   // 年月日齐全（或月日无年）
            { Kind: ParsedKind.MonthOnly } => TimePrecision.Month,   // 精确到月
            _ => TimePrecision.Fuzzy,                                // 模糊档/仅年
        };
    }

    // ==================== 相对时间解析 ====================

    /// <summary>
    /// 识别相对时间表达并折算为对锚点键的数值偏移（M0 §1.1：N 年→+N×10^6、N 月→+N×10^4、N 日→+N×10^2）。
    /// 支持固定词（次日/翌日/当日等）与"N 年/月/日(个/天)后|前"；匹配失败返回 false（交由绝对时间解析兜底）。
    /// </summary>
    private static bool TryParseRelative(string raw, out long offset)
    {
        offset = 0;

        // 固定词：无数字的常用相对表达（"次日"= +1 日位次；"当日"= 与锚点同键）
        switch (raw)
        {
            case "次日" or "翌日" or "隔日" or "第二日" or "第二天":
                offset = DayScale;
                return true;
            case "当日" or "同日":
                offset = 0;
                return true;
        }

        // 数字型："N年后 / N个月后 / N日后 / N天前 / N个月前" 等；先把"个月""天"归一为"月""日"再匹配后缀
        var normalized = raw.Replace("个月", "月", StringComparison.Ordinal)
                            .Replace("天", "日", StringComparison.Ordinal);
        foreach (var (unit, scale) in new[]
                 {
                     (Unit: "年", Scale: YearScale),
                     (Unit: "月", Scale: MonthScale),
                     (Unit: "日", Scale: DayScale),
                 })
        {
            // 后缀式："N年后"（正向偏移）与 "N年前"（回溯偏移）
            if (normalized.EndsWith(unit + "后", StringComparison.Ordinal)
                && TryParseNumber(normalized[..^2], out var futureCount) && futureCount > 0)
            {
                offset = futureCount * scale;
                return true;
            }
            if (normalized.EndsWith(unit + "前", StringComparison.Ordinal)
                && TryParseNumber(normalized[..^2], out var pastCount) && pastCount > 0)
            {
                offset = -pastCount * scale;
                return true;
            }
        }

        return false; // 非相对表达：交给绝对时间解析器
    }

    // ==================== 绝对时间解析 ====================

    /// <summary>解析产出的档位种类（精度分类依据）。</summary>
    private enum ParsedKind
    {
        /// <summary>年+月+日 齐全（公历精确日）。</summary>
        ExactDate,

        /// <summary>精确到月（day_pos 取月中 15）。</summary>
        MonthOnly,

        /// <summary>模糊档（季节词/年初/仅年等）。</summary>
        Fuzzy,
    }

    /// <summary>绝对时间解析结果（year 可为 0 = 未给年份；月带/位次已折算到 M0 §1.2 归档值）。</summary>
    private readonly record struct ParsedTime(long Year, long MonthBand, long DayPos, ParsedKind Kind);

    /// <summary>
    /// 解析精确/模糊时间为各段数值：支持「X年M月D日」「X年M月」「X年模糊词」「模糊词」「M月D日」与仅年（M0 §1.2 归档表）。
    /// 年份数字支持阿拉伯数字与中文数字（含"永昌三年"这类纪元名前缀——取"年"字前的尾数字段为年）。
    /// </summary>
    private static bool TryParseAbsolute(string raw, out ParsedTime parsed)
    {
        parsed = default;

        // ---- ① 模糊档优先：以模糊词结尾（词前允许任意年份数字/纪元名前缀），最长词先试避免"初春"被"春"截胡 ----
        foreach (var (word, monthBand, dayPos) in FuzzyWords)
        {
            if (!raw.EndsWith(word, StringComparison.Ordinal))
            {
                continue;
            }

            var yearPrefix = raw[..^word.Length]; // 词前剩余部分（"三年深秋"→"三年"；"深秋"→""）
            if (yearPrefix.Length > 0 && yearPrefix[^1] == '年')
            {
                yearPrefix = yearPrefix[..^1]; // "2025年冬"→"2025"：剥掉年份后的"年"分隔字（与②分支同口径）
            }
            if (yearPrefix.Length == 0)
            {
                parsed = new ParsedTime(0, monthBand, dayPos, ParsedKind.Fuzzy); // 裸模糊词：无年份语义
                return true;
            }
            if (TryExtractTrailingNumber(yearPrefix, out var year))
            {
                parsed = new ParsedTime(year, monthBand, dayPos, ParsedKind.Fuzzy); // "X年深秋"→(X,10,15)（M0 §1.2）
                return true;
            }
            return false; // 前缀存在但提不出数字（如"永昌深秋"无年份）→ 待定区，不猜测
        }

        // ---- ② 含"年"分隔：年段 + 月日段（"2026年3月8日" / "三年三月" / "三年"仅年） ----
        var yearIndex = raw.IndexOf('年', StringComparison.Ordinal);
        if (yearIndex >= 0)
        {
            if (!TryExtractTrailingNumber(raw[..yearIndex], out var year))
            {
                return false; // "年"前无可用年份数字（纯纪元名不带年份）→ 待定区
            }
            return TryParseMonthDay(raw[(yearIndex + 1)..], year, out parsed);
        }

        // ---- ③ 无"年"：仅「M月D日」形态（年份缺失记 0） ----
        return TryParseMonthDay(raw, 0, out parsed);
    }

    /// <summary>
    /// 解析"年"后的月日段：「M月D日」「M月D」→ Exact；「M月」→ Month；空串 → 仅年（年中 6/15，M0 §1.2）；其余失败。
    /// </summary>
    private static bool TryParseMonthDay(string rest, long year, out ParsedTime parsed)
    {
        parsed = default;
        rest = rest.Trim();
        if (rest.Length == 0)
        {
            parsed = new ParsedTime(year, 6, 15, ParsedKind.Fuzzy); // 仅年 → 年中档（M0 §1.2：X年→(6,15)）
            return true;
        }

        // 月份数字（支持中文/阿拉伯），其后必须是"月"
        var monthCount = CountLeadingNumber(rest);
        if (monthCount.Count <= 0 || monthCount.Value is < 1 or > 12
            || rest[monthCount.Count] != '月')
        {
            return false; // 月份缺位/越界（13月）→ 待定区（不猜测）
        }

        var tail = rest[(monthCount.Count + 1)..];
        if (tail.Length == 0)
        {
            parsed = new ParsedTime(year, monthCount.Value, 15, ParsedKind.MonthOnly); // 「X年M月」→ 月中位次 15
            return true;
        }

        // 日数字（可省略"日"字）：1..31（历法语义只排序不校验，2月30日不判非法，M0 原则）
        var dayCount = CountLeadingNumber(tail);
        if (dayCount.Count <= 0 || dayCount.Value is < 1 or > 31)
        {
            return false;
        }
        var remainder = tail[dayCount.Count..].Trim();
        if (remainder.Length > 0 && remainder != "日")
        {
            return false; // 日后还有无法识别的尾巴 → 待定区
        }

        parsed = new ParsedTime(year, monthCount.Value, dayCount.Value, ParsedKind.ExactDate);
        return true;
    }

    /// <summary>模糊档归档表（M0 §1.2 定稿四项 + 常见季节词扩展，均为 Fuzzy 精度）。</summary>
    private static readonly (string Word, long MonthBand, long DayPos)[] FuzzyWords =
    {
        // 顺序即匹配优先级：长词在前，避免"深秋"被"秋"、"年初"被"冬"误配
        ("深秋", 10, 15),  // 指令定稿：深秋→10 月中
        ("深冬", 12, 25),
        ("初春", 2, 5),
        ("初夏", 5, 5),
        ("初秋", 8, 5),
        ("初冬", 11, 5),
        ("年初", 1, 1),    // 指令定稿：年初→(1,1)
        ("年中", 6, 15),
        ("年末", 12, 25),
        ("冬", 11, 25),    // 指令定稿：冬→11 月下旬（跨年缺口由作者显式标注，AD-026）
        ("春", 3, 15),
        ("夏", 6, 15),
        ("秋", 9, 15),
    };

    // ==================== 数字解析 ====================

    /// <summary>中文数字位值映射（含"两"）。</summary>
    private static readonly System.Collections.Generic.Dictionary<char, long> ChineseDigits = new()
    {
        ['零'] = 0, ['〇'] = 0, ['一'] = 1, ['两'] = 2, ['二'] = 2, ['三'] = 3, ['四'] = 4,
        ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9,
    };

    /// <summary>
    /// 解析整段数字（阿拉伯数字或中文数字十/百/千组合，如"三""十二""2026"）。
    /// 混合"三12"这类串不支持（返回 false），防止歧义输入被静默接受。
    /// </summary>
    private static bool TryParseNumber(string text, out long value)
    {
        value = 0;
        text = text.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        // 纯阿拉伯数字路径（含全角转半角）
        var halfWidth = new string(text.Select(c => c switch
        {
            >= '０' and <= '９' => (char)('0' + c - '０'), // 全角数字归一
            _ => c,
        }).ToArray());
        if (halfWidth.All(char.IsAsciiDigit))
        {
            return long.TryParse(halfWidth, out value) && value >= 0;
        }

        // 中文数字路径：十/百/千 位值累加（"十二"→12、"三十"→30、"一百零三"→103）
        long result = 0;
        long current = 0;
        foreach (var ch in halfWidth)
        {
            if (ch == '十')
            {
                result += (current == 0 ? 1 : current) * 10; // "十三"：current=1 时按 1×10 起步
                current = 0;
            }
            else if (ch == '百')
            {
                result += (current == 0 ? 1 : current) * 100;
                current = 0;
            }
            else if (ch == '千')
            {
                result += (current == 0 ? 1 : current) * 1000;
                current = 0;
            }
            else if (ChineseDigits.TryGetValue(ch, out var digit))
            {
                current = current * 10 + digit;
            }
            else
            {
                return false; // 出现非数字字符（含阿拉伯与中文混排）→ 解析失败
            }
        }
        value = result + current;
        return value >= 0;
    }

    /// <summary>从字符串（年份前缀）尾部提取连续数字（阿拉伯或中文数字混合段），前缀其余字符（纪元名）忽略。</summary>
    private static bool TryExtractTrailingNumber(string text, out long value)
    {
        value = 0;
        var start = text.Length;
        while (start > 0 && IsNumberChar(text[start - 1]))
        {
            start--; // 从尾向前吞数字段（"永昌三年"→"三年"）
        }
        return start < text.Length && TryParseNumber(text[start..], out value);
    }

    /// <summary>判断字符是否属于可解析数字（阿拉伯数字或中文数字/位值字）。</summary>
    private static bool IsNumberChar(char ch)
        => char.IsAsciiDigit(ch)
           || (ch >= '０' && ch <= '９')
           || ChineseDigits.ContainsKey(ch)
           || ch is '十' or '百' or '千';

    /// <summary>从字符串头部统计连续数字（供月日解析定位"月"字位置）。</summary>
    private static (long Value, int Count) CountLeadingNumber(string text)
    {
        var end = 0;
        while (end < text.Length && IsNumberChar(text[end]))
        {
            end++;
        }
        return end > 0 && TryParseNumber(text[..end], out var value) ? (value, end) : (0, 0);
    }
}
