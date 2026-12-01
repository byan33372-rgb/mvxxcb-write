using System.Diagnostics;
using System.Text;

namespace Mojing.Core.Diagnostics;

/// <summary>基于 Stopwatch 的文件埋点实现（Quality/01 测量方法条目的落地件）。</summary>
public sealed class FilePerfProbe : IPerfProbe
{
    private readonly string _logDirectory;   // perf-*.log 落盘目录（数据根/logs）
    private readonly object _lock = new();   // 多后台任务并发埋点的串行保护

    /// <param name="logDirectory">性能日志目录；不存在时首次写入自动创建。</param>
    public FilePerfProbe(string logDirectory) => _logDirectory = logDirectory;

    /// <inheritdoc />
    public IDisposable Measure(string name) => new Scope(this, name);   // 作用域结束即落一行

    /// <inheritdoc />
    public void Record(string name, long elapsedMilliseconds, string? detail = null)
        => Write(name, elapsedMilliseconds, detail);

    /// <summary>追加一行 perf 记录；失败静默（与 FileLogWriter 同策略，埋点不允许拖垮业务）。</summary>
    private void Write(string name, long elapsedMs, string? detail = null)
    {
        try
        {
            var now = DateTime.Now;
            Directory.CreateDirectory(_logDirectory);
            var line = $"{now:HH:mm:ss.fff} {name} {elapsedMs}ms{(detail is null ? "" : " | " + detail)}";
            lock (_lock)
                File.AppendAllText(
                    Path.Combine(_logDirectory, $"perf-{now:yyyyMMdd}.log"),  // 与应用日志分离，便于专项分析
                    line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // 埋点失败静默：性能日志不参与正确性。
        }
    }

    /// <summary>测量作用域：构造即启动 Stopwatch，Dispose 时记录耗时（异常路径也会触发 Dispose，using 保证）。</summary>
    private sealed class Scope : IDisposable
    {
        private readonly FilePerfProbe _owner;
        private readonly string _name;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private bool _disposed;                                     // 防 double dispose 重复记录

        public Scope(FilePerfProbe owner, string name) { _owner = owner; _name = name; }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.Write(_name, _sw.ElapsedMilliseconds);
        }
    }
}
