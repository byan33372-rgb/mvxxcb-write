using System.Text;

namespace Mojing.Core.Diagnostics;

/// <summary>
/// 文本文件日志实现（Docs/Development/03 统一日志机制）。
/// 线程安全：内部锁串行追加；按天滚动、启动与滚动时清理 7 天前旧文件。
/// </summary>
public sealed class FileLogWriter : ILogWriter
{
    private readonly string _logDirectory;   // 日志目录（数据根/logs），由组装根注入
    private readonly object _lock = new();   // 多线程写同一文件的串行保护
    private readonly bool _debugEnabled;     // Debug 级开关（生产默认关）
    private bool _cleanedOnce;               // v1.0.17：启动后首次写入做一次日志治理

    /// <param name="logDirectory">日志目录；不存在时首次写入自动创建。</param>
    /// <param name="debugEnabled">是否输出 Debug 级（默认 false）。</param>
    public FileLogWriter(string logDirectory, bool debugEnabled = false)
    {
        _logDirectory = logDirectory;
        _debugEnabled = debugEnabled;
    }

    /// <inheritdoc />
    public void Debug(string module, string message)
    {
        if (_debugEnabled) return;          // 生产关闭 Debug 级，避免日志膨胀
        Write("DEBUG", module, message, null);
    }

    /// <inheritdoc />
    public void Info(string module, string message) => Write("INFO", module, message, null);

    /// <inheritdoc />
    public void Warn(string module, string message, Exception? ex = null) => Write("WARN", module, message, ex);

    /// <inheritdoc />
    public void Error(string module, string message, Exception? ex = null) => Write("ERROR", module, message, ex);

    /// <summary>
    /// 统一写入口：按天确定文件名 → 锁内追加一行 → 偶尔触发旧文件清理。
    /// 失败静默（日志系统自身异常不允许拖垮业务，吞掉并放弃本次写入）。
    /// v0.6.3（P2-3）：带异常的行附加完整堆栈（排障定位调用点，此前只有异常类型与消息）。
    /// </summary>
    private void Write(string level, string module, string message, Exception? ex)
    {
        try
        {
            var now = DateTime.Now;                                  // 本地时间（日志面向用户排查，非库内 UTC 口径）
            var fileName = $"app-{now:yyyyMMdd}.log";                // 按天滚动
            Directory.CreateDirectory(_logDirectory);                // 幂等创建
            var line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{module}] {message}";

            var sb = new StringBuilder(line);
            for (var e = ex; e is not null; e = e.InnerException)    // 内层异常链逐层展开，排查不丢根因
            {
                sb.AppendLine();
                sb.Append("    -> ").Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            if (ex is not null)
            {
                // P2-3：附加最内层异常堆栈（根因调用点；缩进两空格与消息块区分）。
                var stack = ex.GetBaseException().StackTrace;
                if (!string.IsNullOrWhiteSpace(stack))
                {
                    sb.AppendLine();
                    sb.Append(stack);
                }
            }
            sb.AppendLine();

            lock (_lock) File.AppendAllText(Path.Combine(_logDirectory, fileName), sb.ToString(), Encoding.UTF8);

            if (!_cleanedOnce)
            {
                _cleanedOnce = true;
                CleanupOldLogs();
                EnforceSizeCap(); // v1.0.17：启动首写即做保留期 + 总量双治理
            }
            else if (now.Hour == 0 && now.Minute < 5)
            {
                CleanupOldLogs();
                EnforceSizeCap();
            }
        }
        catch
        {
            // 日志写入失败必须静默：任何情况下不允许日志系统把业务拖垮（Architecture/06 §3 精神）。
        }
    }

    /// <summary>
    /// v1.0.17：日志总量硬上限（默认 20MB）——超过则按日期删最旧文件直到达标。
    /// 与 7 天保留策略并行：活跃用户单日量大时靠此兜底，避免数据根无限膨胀。
    /// </summary>
    private void EnforceSizeCap(long maxTotalBytes = 20L * 1024 * 1024)
    {
        try
        {
            var files = Directory.GetFiles(_logDirectory, "app-*.log")
                .Select(f => new FileInfo(f))
                .OrderBy(f => f.Name, StringComparer.Ordinal) // 文件名含日期，序即时间序
                .ToList();
            long total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= maxTotalBytes) break;
                try { total -= f.Length; f.Delete(); } catch { }
            }
        }
        catch
        {
            // 清理失败静默：下次跨天/启动窗口再试
        }
    }

    /// <summary>删除 7 天前的日志文件（保留策略，Architecture/01 §5）。</summary>
    private void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-7).Date;              // 保留最近 7 天
            foreach (var f in Directory.GetFiles(_logDirectory, "app-*.log"))
            {
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f)[4..], "yyyyMMdd",
                        null, System.Globalization.DateTimeStyles.None, out var d) && d < cutoff)
                {
                    File.Delete(f);                                  // 旧日志删除失败不影响本次写日志
                }
            }
        }
        catch
        {
            // 清理失败静默：下一次跨天窗口会再试。
        }
    }
}
