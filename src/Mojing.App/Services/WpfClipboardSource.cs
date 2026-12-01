using Mojing.Core.Services;

namespace Mojing.App.Services;

/// <summary>
/// WPF 剪贴板取值实现（Mojing.Core.Services.IClipboardSource 的 App 层实现）。
/// 存在原因：WPF 剪贴板读取必须在 STA 线程完成（M0 §1.6），而 Mojing.Core/Data 禁止引用 WPF——
/// 由 App/UI 层实现本接口注入，导入/摘录服务只消费取值结果，不触碰视图技术栈（Architecture/03 §3）。
/// 本类必须在 UI（STA）线程上被调用；调用方（VM 命令）天然处于 UI 线程。
/// </summary>
public sealed class WpfClipboardSource : IClipboardSource
{
    /// <summary>取剪贴板 CF_HTML 片段（含头部；Clipboard.GetText(TextDataFormat.Html) 原样返回）；无 HTML 片段为 null。</summary>
    public string? GetHtml()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.Html)
                ? System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.Html)
                : null;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // 剪贴板被其他进程短暂占用：返回 null 由服务端按"无内容"话术处理，不让异常冒泡打断导入链路
            return null;
        }
    }

    /// <summary>取剪贴板 Unicode 纯文本；不存在为 null。</summary>
    public string? GetPlainText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.UnicodeText)
                ? System.Windows.Clipboard.GetText()
                : null;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null; // 同上：占用期静默为空
        }
    }
}
