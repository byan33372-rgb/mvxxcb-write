using Mojing.Core.Enums;

namespace Mojing.Core.Services;

/// <summary>
/// 剪贴板取值抽象（Architecture/04 §3 IMaterialImportService.EnqueueClipboardAsync(ct) 的内容来源）。
/// WPF 剪贴板读取必须在 STA 线程完成（M0 §1.6），Mojing.Core/Data 禁止引用 WPF——
/// 由 App/UI 层实现本接口注入（STA 线程上调用 TextDataFormat.Html/UnicodeText 取值），服务层只消费结果。
/// </summary>
public interface IClipboardSource
{
    /// <summary>取剪贴板 HTML 片段（CF_HTML 原文，含头）；不存在为 null。</summary>
    string? GetHtml();

    /// <summary>取剪贴板 Unicode 纯文本；不存在为 null。</summary>
    string? GetPlainText();
}

/// <summary>
/// 导入队列六态上报事件参数（Architecture/04 §3 QueueChanged；状态机见 Modules/03 §3.1）。
/// </summary>
/// <param name="ItemId">队列项主键（服务实例内自增）。</param>
/// <param name="State">当前状态（Queued/Parsing/Succeeded/Failed/Duplicate/Cancelled）。</param>
/// <param name="Progress">进度 0~100（指纹→解析→落库分段上报）。</param>
/// <param name="Message">中文提示（失败话术/重复提示/成功摘要）。</param>
/// <param name="MaterialId">落库成功的素材主键（非成功态为 null）。</param>
/// <param name="ErrorCode">失败错误码名（ParseErrorCode/ErrorCode 枚举名文本；非失败态为 null）。</param>
public sealed record ImportQueueEventArgs(
    long ItemId,
    ImportQueueState State,
    double Progress,
    string? Message,
    long? MaterialId,
    string? ErrorCode);

/// <summary>
/// 导入队列项快照（Modules/03 §11）：供 VM 渲染队列列表。
/// </summary>
/// <param name="ItemId">队列项主键。</param>
/// <param name="FileName">显示名（文件名或"剪贴板"）。</param>
/// <param name="SourceType">来源类型。</param>
/// <param name="State">当前状态。</param>
/// <param name="Progress">进度 0~100。</param>
/// <param name="MaterialId">成功落库的素材主键。</param>
/// <param name="ErrorCode">失败错误码名。</param>
/// <param name="Message">中文提示。</param>
public sealed record ImportQueueItem(
    long ItemId,
    string FileName,
    SourceType SourceType,
    ImportQueueState State,
    double Progress,
    long? MaterialId,
    string? ErrorCode,
    string? Message);

/// <summary>
/// 素材导入队列契约（Architecture/04 §3 权威签名 + Modules/03 §11 快照/取消增量）。
/// 实现：Mojing.Data.Services.MaterialImportService——后台单工作线程串行（AD-042）、
/// 状态机 Queued→Parsing→Succeeded/Failed/Duplicate/Cancelled、落库前零副作用、进度经 QueueChanged 事件上报。
/// </summary>
public interface IMaterialImportService
{
    /// <summary>
    /// 文件入队（Architecture/04 §3）：入列即返回；后台线程完成指纹/重复检测/解析/落库全流水线。
    /// </summary>
    /// <param name="filePath">文件绝对路径。</param>
    /// <param name="ct">入列动作取消令牌（不影响已入列项的解析，取消走 <see cref="CancelAsync"/>）。</param>
    /// <exception cref="MojingException">文件不存在或扩展名无法识别 → InvalidArgument（入队即拒绝，不入列）。</exception>
    Task EnqueueFileAsync(string filePath, CancellationToken ct);

    /// <summary>
    /// 剪贴板入队（Architecture/04 §3 权威签名）：内容经 <see cref="IClipboardSource"/>（UI 层 STA 取值）注入。
    /// </summary>
    /// <param name="ct">入列动作取消令牌。</param>
    /// <exception cref="MojingException">未注入 IClipboardSource 或剪贴板为空 → InvalidArgument/ClipboardEmpty。</exception>
    Task EnqueueClipboardAsync(CancellationToken ct);

    /// <summary>
    /// 剪贴板入队重载（Modules/03 §11）：UI 层已取好内容时直接传入，绕过 IClipboardSource。
    /// </summary>
    /// <param name="html">CF_HTML 原文（含头；无 HTML 片段为 null）。</param>
    /// <param name="plainText">Unicode 纯文本（无则为 null）。</param>
    /// <param name="title">可选拟定标题（null 自动取首行）。</param>
    /// <param name="ct">入列动作取消令牌。</param>
    /// <exception cref="MojingException">html 与 plainText 均为空 → ClipboardEmpty。</exception>
    Task EnqueueClipboardAsync(string? html, string? plainText, string? title, CancellationToken ct);

    /// <summary>队列项当前快照（线程安全副本，供 VM 渲染）。</summary>
    IReadOnlyList<ImportQueueItem> Snapshot();

    /// <summary>
    /// 取消指定队列项（仅 Queued/Parsing 允许，Modules/03 §3.1）：置 Cancelled 令牌，
    /// 解析中断即丢弃内存中间态——落库前不产生任何 DB 副作用。
    /// </summary>
    Task CancelAsync(long itemId, CancellationToken ct);

    /// <summary>队列状态变更事件（六态上报；VM 负责调度回 UI 线程，Modules/03 §3.1）。</summary>
    event EventHandler<ImportQueueEventArgs>? QueueChanged;
}
