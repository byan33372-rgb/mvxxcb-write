using System.Globalization;

namespace Mojing.App.Modules.Statistics;

// =====================================================================================
// 统计页图表行 VM（UI/UX 重构专项新增）：自绘柱状图/横条图/折线标注点的轻量展示行。
// 红线：无第三方图表库（Modules/08 轻量红线）——柱高/条宽/标注坐标全部由 VM 预计算，
// 视图仅按绑定渲染 Rectangle/Polyline/Canvas 定位，禁止在 XAML 后置代码里做任何数值运算。
// =====================================================================================

/// <summary>
/// 近 14 天柱状图行 VM：一行 = 一个自然日。柱高按"当日新增字数"等比预计算；
/// 悬浮提示（原生 ToolTip）展示该日三分口径明细（AD-041），禁止第三方 Tooltip 库。
/// </summary>
public sealed class DailyBarRowVm
{
    /// <param name="statDate">统计日（本地日）。</param>
    /// <param name="wordsAdded">当日新增字数（净正增量累计）。</param>
    /// <param name="wordsDeleted">当日删除字数（净负增量累计）。</param>
    /// <param name="wordsNet">当日净变化（= 新增 − 删除，可为负）。</param>
    /// <param name="chaptersTouched">当日保存过的章节去重数（AD-062 写作日判定依据）。</param>
    /// <param name="maxWords">14 天窗口内的峰值字数（柱高等比基准；调用方保证 ≥1 防除零）。</param>
    /// <param name="barAreaHeight">柱形可用高度（像素；与视图柱形区高度常量保持一致）。</param>
    public DailyBarRowVm(DateOnly statDate, long wordsAdded, long wordsDeleted, long wordsNet,
        int chaptersTouched, long maxWords, double barAreaHeight)
    {
        StatDate = statDate;
        WordsAdded = wordsAdded;
        WordsDeleted = wordsDeleted;
        WordsNet = wordsNet;
        ChaptersTouched = chaptersTouched;

        // 柱高等比换算：新增 0 字显示 2px 灰色基点（诚实表达"当日无新增"，不画假柱）；
        // 非零按 wordsAdded/maxWords 占满可用高度，下限 4px 保证肉眼可辨
        if (wordsAdded <= 0)
        {
            BarHeight = 2;
            IsZeroDay = true;
        }
        else
        {
            BarHeight = Math.Max(4.0, wordsAdded / (double)Math.Max(maxWords, 1) * barAreaHeight);
            IsZeroDay = false;
        }
    }

    /// <summary>统计日（本地日）。</summary>
    public DateOnly StatDate { get; }

    /// <summary>当日新增字数（净正增量累计）。</summary>
    public long WordsAdded { get; }

    /// <summary>当日删除字数（净负增量累计）。</summary>
    public long WordsDeleted { get; }

    /// <summary>当日净变化（可为负）。</summary>
    public long WordsNet { get; }

    /// <summary>当日保存过的章节去重数。</summary>
    public int ChaptersTouched { get; }

    /// <summary>柱形高度（像素，VM 预计算；视图 Rectangle 直接绑定）。</summary>
    public double BarHeight { get; }

    /// <summary>当日是否零新增（true=2px 灰色基点 + 分隔色渲染；false=主操作色柱）。</summary>
    public bool IsZeroDay { get; }

    /// <summary>柱下日期标注（MM-dd 短格式，坐标数字用等宽字体由视图控制）。</summary>
    public string DateText => StatDate.ToString("MM-dd", CultureInfo.InvariantCulture);

    /// <summary>悬浮提示明细（原生 ToolTip 内容；三分口径逐项列明，口径纪律 AD-041）。</summary>
    public string TooltipText => WordsAdded <= 0
        ? $"{StatDate:yyyy-MM-dd}：当日无保存记录"
        : $"{StatDate:yyyy-MM-dd}\n新增 {WordsAdded:N0} 字 / 删除 {WordsDeleted:N0} 字\n净变化 {WordsNet:+0;-0;0} 字 · 保存章节 {ChaptersTouched} 个";
}

/// <summary>
/// 章节字数分布横条图行 VM：一行 = 一个章节。条宽按该章字数占"分布内最大章节字数"等比预计算。
/// 前 20 章展示 + 其余折叠（溢出折叠由 VM 层控制，视图不感知截断规则）。
/// </summary>
public sealed class ChapterDistRowVm
{
    /// <summary>横条图条形可用宽度（像素；与视图条形区最大宽度常量保持一致）。</summary>
    public const double MaxBarWidth = 260;

    /// <param name="title">章节标题。</param>
    /// <param name="wordCount">章节字数（非空白字符口径 AD-007，直读缓存列）。</param>
    /// <param name="maxWords">参与分布的章节中的最大字数（调用方保证 ≥1 防除零）。</param>
    public ChapterDistRowVm(string title, int wordCount, long maxWords)
    {
        Title = title;
        WordCount = wordCount;
        // 条宽等比换算：字数为 0 的章节不画条（显示"0 字"文本），避免渲染假条
        BarWidth = wordCount <= 0 ? 0 : Math.Max(4.0, wordCount / (double)Math.Max(maxWords, 1) * MaxBarWidth);
    }

    /// <summary>章节标题（过长由视图 TextTrimming 截断）。</summary>
    public string Title { get; }

    /// <summary>章节字数（缓存列直读）。</summary>
    public int WordCount { get; }

    /// <summary>条形宽度（像素，VM 预计算；0 = 该章零字数不渲染条形）。</summary>
    public double BarWidth { get; }

    /// <summary>字数文本（千位分隔 + "字"后缀）。</summary>
    public string WordsText => $"{WordCount:N0} 字";
}

/// <summary>
/// 折线图数值标注点 VM：Canvas 绝对定位（Canvas.Left/Top 由 ItemContainerStyle 绑定）。
/// 每个点 = 一个"数值文本"，悬浮在折线点上方；固定宽度 + 居中对齐实现视觉对中。
/// </summary>
/// <param name="x">标注中心 X（像素，已含画布边距）。</param>
/// <param name="y">标注顶部 Y（像素；已按"越界上移"策略钳制）。</param>
/// <param name="text">标注文本（当日净变化，含正负号）。</param>
public sealed record ChartLabelVm(double X, double Y, string Text)
{
    /// <summary>Canvas.Left 绑定值（中心 X − 半宽；半宽与视图固定文本宽度的一半一致）。</summary>
    public double Left => X - ChartLabelHalfWidth;

    /// <summary>标注文本固定半宽（像素；视图 TextBlock 宽度 = 2 × 本值）。</summary>
    public const double ChartLabelHalfWidth = 30;
}
