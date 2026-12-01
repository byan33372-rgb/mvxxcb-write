using System.IO;
using System.IO.Compression;
using System.Text;
using Mojing.Core;

namespace Mojing.Data.Storage;

/// <summary>
/// 正文 BLOB 的 GZip 压缩/解压工具（ManuscriptVersion.body_blob ↔ string，AD-037 全文快照压缩存储）。
/// 主要职责：UTF-8 字节 ↔ GZip 压缩流的编解码；按 compression 标记列兼容 'Raw' 明文旧数据。
/// 所属 Mojing.Data.Storage；被 ChapterDocumentService 的版本读写路径复用。
/// </summary>
/// <remarks>
/// compression 取值域由表 CHECK 锁定为 'GZip'/'Raw'（Database/02）；'Raw' 为未压缩 UTF-8 直存
/// （兼容历史数据与人工排障写入），解压时按标记列分发，禁止猜测。
/// </remarks>
public static class GZipBlob
{
    /// <summary>
    /// 压缩正文为 GZip BLOB（落库前调用；UTF-8 编码后经 GZip 流压缩）。
    /// </summary>
    /// <param name="text">正文全文；null 视为空串。</param>
    /// <returns>GZip 压缩字节（对应 compression='GZip' 行）。</returns>
    public static byte[] Compress(string text)
    {
        var raw = Encoding.UTF8.GetBytes(text ?? string.Empty); // 正文统一 UTF-8（Database/02 列注释）
        using var input = new MemoryStream(raw);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            input.CopyTo(gzip); // 最优压缩比（快照以省体积优先，写入非热路径）
        }
        return output.ToArray();
    }

    /// <summary>
    /// 解压快照 BLOB 为正文全文（读取/对比/恢复统一走本方法，AD-037）。
    /// </summary>
    /// <param name="blob">快照 BLOB 字节。</param>
    /// <param name="compression">压缩标记列（'GZip' 解压 / 'Raw' 明文直读）。</param>
    /// <returns>正文全文。</returns>
    /// <exception cref="MojingException">compression 值非法或 GZip 流损坏（InvalidArgument，含中文话术）。</exception>
    public static string Decompress(byte[] blob, string compression)
    {
        if (string.Equals(compression, "Raw", StringComparison.Ordinal))
        {
            // 'Raw' 明文旧数据兼容：未压缩 UTF-8 直读（Database/02 compression 列注释）
            return Encoding.UTF8.GetString(blob);
        }
        if (!string.Equals(compression, "GZip", StringComparison.Ordinal))
        {
            // 标记列值不在取值域：拒绝猜测，直接报错（防误读损坏数据）
            throw new MojingException(ErrorCode.InvalidArgument, "版本快照的压缩标记无法识别，快照数据可能已损坏。");
        }

        try
        {
            using var input = new MemoryStream(blob);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output); // 解压到内存后统一转 UTF-8 文本
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (InvalidDataException ex)
        {
            // GZip 头/流损坏：转译为统一业务异常（版本历史页按"解压失败"态展示，禁止恢复该快照）
            throw new MojingException(ErrorCode.InvalidArgument, "版本快照数据已损坏，无法解压读取。", ex);
        }
    }
}
