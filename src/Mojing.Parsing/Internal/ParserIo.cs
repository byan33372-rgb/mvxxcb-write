using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;

namespace Mojing.Parsing.Internal;

/// <summary>
/// 解析器共享 IO 工具：流式字节读取 + 上限强制（M0 §4.1"分块与上限，超限一律拒绝"）。
/// </summary>
internal static class ParserIo
{
    /// <summary>读取缓冲区大小（1 MB，M0 §4.1 TXT 分块口径；其余格式沿用同一块大小读流）。</summary>
    public const int ChunkSize = 1024 * 1024;

    /// <summary>
    /// 将流全部读入内存，超过 maxBytes 立即抛 FileTooLarge（防大文件拖垮内存）。
    /// </summary>
    /// <param name="stream">输入流（可非可Seek；读取过程累积计数）。</param>
    /// <param name="maxBytes">字节上限（M0 §4.1 各格式上限）。</param>
    /// <param name="limitDisplay">错误话术中的上限显示值（如 "20 MB"）。</param>
    /// <param name="ct">取消令牌（每块读取后检查）。</param>
    /// <returns>全部字节（≤maxBytes）。</returns>
    /// <exception cref="ParseMojingException">超限 → FileTooLarge。</exception>
    public static async Task<byte[]> ReadAllCappedAsync(Stream stream, long maxBytes, string limitDisplay, CancellationToken ct)
    {
        try
        {
            stream.Position = 0; // 统一从头读（调用方传入的流按约定位于起点；可 Seek 时复位防御）
        }
        catch (NotSupportedException)
        {
            // 非 Seek 流（如管道）：按当前位置继续读
        }

        using var buffer = new System.IO.MemoryStream();
        var chunk = new byte[ChunkSize]; // 1 MB 分块：控制单次分配，兼顾取消响应粒度
        while (true)
        {
            ct.ThrowIfCancellationRequested(); // 分块间响应取消（队列 Cancelled 语义）
            int read = await stream.ReadAsync(chunk, ct);
            if (read <= 0)
            {
                break; // 读毕
            }

            if (buffer.Length + read > maxBytes)
            {
                // 超限立即拒绝（M0 §4.1：超限一律拒绝）
                throw new ParseMojingException(ParseErrorCode.FileTooLarge,
                    $"文件超过上限（{limitDisplay}），无法导入。");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// 前置大小校验：可 Seek 流的长度超限直接拒绝（避免先读后判浪费 IO）。
    /// </summary>
    /// <param name="stream">输入流。</param>
    /// <param name="maxBytes">字节上限。</param>
    /// <param name="limitDisplay">话术中的上限显示值。</param>
    public static void EnsureSizeLimit(Stream stream, long maxBytes, string limitDisplay)
    {
        try
        {
            if (stream.CanSeek && stream.Length > maxBytes)
            {
                throw new ParseMojingException(ParseErrorCode.FileTooLarge,
                    $"文件超过上限（{limitDisplay}），无法导入。");
            }
        }
        catch (NotSupportedException)
        {
            // 非 Seek 流无法预判长度：交由 ReadAllCappedAsync 读取期兜底
        }
    }

    /// <summary>全空白判定（含 \n/\t/全角/半角空白）：空文件与全空白文件同按 FILE_EMPTY 拒绝（M0 §4.2）。</summary>
    public static bool IsBlank(string text)
    {
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c) && c != '\u3000')
            {
                return false; // 存在任一非空白字符即非空
            }
        }

        return true;
    }
}
