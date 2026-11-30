namespace Mojing.Core.Diagnostics;

/// <summary>
/// 性能埋点接口（Quality/01：所有性能数据以本埋点为唯一采信来源，禁止编造 CPU/内存/响应时间）。
/// 输出落 logs/perf-YYYYMMDD.log，生产代码零侵入（using 作用域即测量区间）。
/// </summary>
public interface IPerfProbe
{
    /// <summary>开启一个测量作用域；Dispose 时自动记录耗时（毫秒）。用法：using var _ = probe.Measure("打开章节");</summary>
    IDisposable Measure(string name);

    /// <summary>直接记录一条外部测得的耗时（如 UI 线程 Stopwatch 已在 VM 内启动的场景）。</summary>
    void Record(string name, long elapsedMilliseconds, string? detail = null);
}
