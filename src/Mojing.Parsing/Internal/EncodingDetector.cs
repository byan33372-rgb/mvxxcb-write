using System.Text;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;

namespace Mojing.Parsing.Internal;

/// <summary>
/// 一次解码判定的结果。
/// </summary>
/// <param name="Text">解码并清洗后的全文。</param>
/// <param name="EncodingName">实际使用的编码名（诊断用）。</param>
/// <param name="Degraded">是否降级（编码兜底解读）。</param>
/// <param name="Warning">降级警告话术（非降级为 null）。</param>
internal sealed record DecodedText(string Text, string EncodingName, bool Degraded, string? Warning);

/// <summary>
/// TXT/纯文本编码探测链（Archive_M0/05 §1.1 权威底稿）：
/// BOM 定码 → 严格 UTF-8（前 64KB 校验）→ 严格 GB18030 → GB18030+Replacement 兜底（U+FFFD &gt;5% 判乱码拒绝）。
/// </summary>
internal static class EncodingDetector
{
    /// <summary>严格 UTF-8 校验的取样上限（M0 §1.1 步骤 2：前 64KB 逐字节校验）。</summary>
    private const int Utf8ProbeBytes = 64 * 1024;

    /// <summary>兜底解码后 U+FFFD 占比阈值（M0 §1.1 步骤 4：&gt;5% 判为乱码拒绝导入）。</summary>
    private const double MaxReplacementRatio = 0.05;

    /// <summary>
    /// 注册 CodePages 编码提供方（GB18030 在 .NET Core+ 需要它；幂等，重复注册无副作用）。
    /// 依赖 System.Text.Encoding.CodePages 包（AD-015 已批准入列）。
    /// </summary>
    public static void EnsureCodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>
    /// 按探测链解码字节为文本（含行尾归一与控制字符清洗）。
    /// </summary>
    /// <param name="data">原始字节（可为空数组——调用方负责空判定）。</param>
    /// <returns>解码结果；编码兜底时 Degraded=true 且带中文警告。</returns>
    /// <exception cref="ParseMojingException">乱码（U+FFFD 占比超阈值）→ EncodingDetectFailed。</exception>
    public static DecodedText Decode(byte[] data)
    {
        EnsureCodePages(); // 确保编码提供方就绪（GB18030 必需）

        // ---- 步骤 1：BOM 直接定码（长 BOM 优先，防 UTF-32LE 被误判为 UTF-16LE）----
        var byBom = TryDecodeByBom(data);
        if (byBom is not null)
        {
            return byBom;
        }

        // ---- 步骤 2：严格 UTF-8（前 64KB 校验通过则全文按严格 UTF-8 解码）----
        if (LooksLikeStrictUtf8(data))
        {
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return new DecodedText(TextSanitizer.Sanitize(TextSanitizer.NormalizeNewlines(strictUtf8.GetString(data))),
                    "UTF-8", Degraded: false, Warning: null);
            }
            catch (DecoderFallbackException)
            {
                // 前 64KB 通过但后文含非法序列：按 M0 无"UTF-8 残余"分支，落入 GB18030 链继续尝试
            }
        }

        // ---- 步骤 3：严格 GB18030（GBK/GB2312 均为其子集，无需单列）----
        try
        {
            var strictGb = Encoding.GetEncoding("GB18030",
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return new DecodedText(TextSanitizer.Sanitize(TextSanitizer.NormalizeNewlines(strictGb.GetString(data))),
                "GB18030", Degraded: false, Warning: null);
        }
        catch (DecoderFallbackException)
        {
            // 存在非法 GB18030 序列 → 兜底步骤
        }
        catch (ArgumentException)
        {
            // 个别混排字节在严格模式抛 ArgumentException：同走兜底
        }

        // ---- 步骤 4：GB18030 + Replacement 兜底，U+FFFD 占比 >5% 判乱码拒绝 ----
        var looseGb = Encoding.GetEncoding("GB18030"); // 默认 Replacement 兜底
        var text = looseGb.GetString(data);
        int replacement = CountOccurrences(text, '\uFFFD');
        double ratio = text.Length == 0 ? 0 : (double)replacement / text.Length;
        if (ratio > MaxReplacementRatio)
        {
            // 乱码拒绝（M0 §4.2 话术）
            throw new ParseMojingException(ParseErrorCode.EncodingDetectFailed,
                "文件编码无法识别，请确认文件未损坏或另存为 UTF-8。");
        }

        return new DecodedText(TextSanitizer.Sanitize(TextSanitizer.NormalizeNewlines(text)),
            "GB18030(兜底)", Degraded: true, Warning: "编码无法确定，已按 GB18030 解读，请检查是否乱码。");
    }

    /// <summary>按 BOM 定码解码；无 BOM 或 BOM 指向的解码彻底失败时返回 null 走后续链。</summary>
    private static DecodedText? TryDecodeByBom(byte[] data)
    {
        // 依次匹配 UTF-8 / UTF-32LE / UTF-32BE / UTF-16LE / UTF-16BE（长 BOM 在前）
        (byte[] Bom, Encoding Enc, string Name)[] table =
        [
            ([0xEF, 0xBB, 0xBF], new UTF8Encoding(false, true), "UTF-8"),
            ([0xFF, 0xFE, 0x00, 0x00], Encoding.UTF32, "UTF-32LE"),
            ([0x00, 0x00, 0xFE, 0xFF], new UTF32Encoding(true, true), "UTF-32BE"),
            ([0xFF, 0xFE], Encoding.Unicode, "UTF-16LE"),
            ([0xFE, 0xFF], new UnicodeEncoding(true, true), "UTF-16BE"),
        ];

        foreach (var (bom, enc, name) in table)
        {
            if (data.Length >= bom.Length && data.AsSpan(0, bom.Length).SequenceEqual(bom))
            {
                try
                {
                    // 剥 BOM 后按定码解码；随后统一清洗
                    var body = enc.GetString(data, bom.Length, data.Length - bom.Length);
                    return new DecodedText(TextSanitizer.Sanitize(TextSanitizer.NormalizeNewlines(body)),
                        name, Degraded: false, Warning: null);
                }
                catch (DecoderFallbackException)
                {
                    return null; // 带 BOM 但内容损坏：降级走无 BOM 链兜底（宁降级不误杀）
                }
            }
        }

        return null; // 无任何 BOM 命中
    }

    /// <summary>前 64KB 严格 UTF-8 校验（M0 §1.1 步骤 2；用 Decoder.Convert flush:false 容忍截断的多字节尾巴）。</summary>
    private static bool LooksLikeStrictUtf8(byte[] data)
    {
        if (data.Length == 0)
        {
            return false;
        }

        var probe = new UTF8Encoding(false, true).GetDecoder();
        try
        {
            // flush:false：末尾可能是不完整多字节序列，不算非法（M0"逐字节校验"按可完整解码口径）
            var sample = data.AsSpan(0, Math.Min(data.Length, Utf8ProbeBytes)).ToArray();
            probe.Convert(sample, 0, sample.Length, new char[sample.Length], 0, sample.Length,
                flush: false, out _, out _, out _);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false; // 取样段含非法 UTF-8 序列 → 进入 GB18030 链
        }
    }

    /// <summary>统计单字符出现次数（兜底链 U+FFFD 计数用；避免 LINQ 分配）。</summary>
    private static int CountOccurrences(string text, char target)
    {
        int count = 0;
        foreach (var c in text)
        {
            if (c == target)
            {
                count++;
            }
        }

        return count;
    }
}
