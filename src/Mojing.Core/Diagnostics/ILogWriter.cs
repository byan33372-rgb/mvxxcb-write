namespace Mojing.Core.Diagnostics;

/// <summary>
/// 轻量文本日志接口（Docs/Architecture/01 §5）。
/// 落盘位置由组装根注入（数据根 logs/ 目录）；按天滚动 app-YYYYMMDD.log，保留 7 天。
/// 红线：调用方禁止把正文内容写入日志；引用正文时截断 ≤20 字符并以 […] 标注（Security/02 日志脱敏）。
/// </summary>
public interface ILogWriter
{
    /// <summary>调试信息（默认实现可按开关关闭；用于排查，不进用户视野）。</summary>
    void Debug(string module, string message);

    /// <summary>常规信息（启动诊断行、阶段完成标记等）。</summary>
    void Info(string module, string message);

    /// <summary>警告（可恢复的异常状况，如扫描批量写超时后重试）。</summary>
    void Warn(string module, string message, Exception? ex = null);

    /// <summary>错误（必须含模块名与完整异常，供 D 审查与用户反馈排查）。</summary>
    void Error(string module, string message, Exception? ex = null);
}
