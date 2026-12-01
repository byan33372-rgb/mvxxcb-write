using System.Text;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;
using Mojing.Parsing;
using Xunit;

namespace Mojing.Tests.Parsing;

/// <summary>
/// 解析层测试宿主：临时目录程序化构造样本文件，Dispose 整体清理（与 Data 测试宿主同纪律，用例间零串扰）。
/// </summary>
internal sealed class ParserTestHost : IDisposable
{
    /// <summary>本用例专属临时目录。</summary>
    public string RootPath { get; } = Path.Combine(Path.GetTempPath(), $"mojing_parse_{Guid.NewGuid():N}");

    /// <summary>被测解析器注册表（构造即注册 CodePages 编码提供方，GB18030 就绪）。</summary>
    public ParserRegistry Registry { get; } = new();

    public ParserTestHost()
    {
        Directory.CreateDirectory(RootPath);
    }

    /// <summary>程序化写样本文件（测试样本不允许外部资源：全部用例内构造）。</summary>
    public async Task<string> WriteFileAsync(string fileName, byte[] bytes)
    {
        var path = Path.Combine(RootPath, fileName);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    /// <summary>清理整个临时目录（测试残留零落盘）。</summary>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论（目录在系统 temp 下可被系统清理）
        }
    }
}

/// <summary>
/// 解析层核心用例（Quality 测试计划 TC-P01/TC-P03/TC-P06 + 章节切分启用判定）：
/// 空文件拒绝、损坏 ZIP 拒绝、GBK 正确解码、切分启用判定（命中数≥3 且首命中位于前 20%）。
/// </summary>
public sealed class ParserTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// TC-P01_EmptyFileRejected：0 字节与全空白 TXT 均按 FILE_EMPTY 拒绝（M0 §4.2）。
    /// </summary>
    [Fact]
    public async Task EmptyTxtFile_IsRejectedWithFileEmpty()
    {
        using var host = new ParserTestHost();

        // 样本 1：0 字节文件
        var emptyPath = await host.WriteFileAsync("empty.txt", Array.Empty<byte>());
        var ex1 = await Assert.ThrowsAsync<ParseMojingException>(
            () => host.Registry.ParseFileAsync(emptyPath, Ct));
        Assert.Equal(ParseErrorCode.FileEmpty, ex1.ParseCode);

        // 样本 2：全空白文件（空格/换行/全角空格）
        var blankPath = await host.WriteFileAsync("blank.txt", Encoding.UTF8.GetBytes("  \n\n\u3000\t\n"));
        var ex2 = await Assert.ThrowsAsync<ParseMojingException>(
            () => host.Registry.ParseFileAsync(blankPath, Ct));
        Assert.Equal(ParseErrorCode.FileEmpty, ex2.ParseCode);
    }

    /// <summary>
    /// TC-P03_CorruptZipRejected：非 ZIP 内容按 ZipCorrupt 拒绝（M0 §4.2 话术）。
    /// </summary>
    [Fact]
    public async Task CorruptZipFile_IsRejectedWithZipCorrupt()
    {
        using var host = new ParserTestHost();

        // 样本：带 .epub 扩展名的纯文本垃圾字节（非 ZIP 结构）
        var garbage = Encoding.ASCII.GetBytes("this is definitely not a zip archive payload!!");
        var path = await host.WriteFileAsync("broken.epub", garbage);

        var ex = await Assert.ThrowsAsync<ParseMojingException>(
            () => host.Registry.ParseFileAsync(path, Ct));
        Assert.Equal(ParseErrorCode.ZipCorrupt, ex.ParseCode);
        Assert.Contains("压缩包", ex.UserMessage); // M0 §4.2 中文话术
    }

    /// <summary>
    /// TC-P06_GbkCorrectDecoded：GBK 编码文本经探测链（BOM→严格 UTF-8 失败→严格 GB18030）正确解码并切章。
    /// </summary>
    [Fact]
    public async Task GbkEncodedTxt_IsDecodedAndSplit()
    {
        using var host = new ParserTestHost();
        Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding("GB18030"); // GBK/GB2312 均为其子集（M0 §1.1）

        // 样本：GBK 编码的"第X章"小说文本（编码探测链依赖该样本落入步骤 3）
        var text = "第一章 出门\n\n他推开门，往青州的方向走去。\n\n第二章 山道\n\n山道崎岖，马蹄声碎。\n\n第三章 城中\n\n城中灯火，人声鼎沸。";
        var path = await host.WriteFileAsync("gbk.txt", gbk.GetBytes(text));

        var parsed = await host.Registry.ParseFileAsync(path, Ct);

        Assert.Equal("gbk", parsed.Title); // 标题=文件名去扩展名
        Assert.Equal("GB18030", parsed.Diagnostics.EncodingUsed);
        Assert.Equal(3, parsed.Chapters.Count); // 命中 ≥3 且首命中在前 20% → 切分生效
        Assert.Equal("第一章 出门", parsed.Chapters[0].Title);
        Assert.Equal("山道崎岖，马蹄声碎。", parsed.Chapters[1].BodyText);
        Assert.Equal(ParseStatus.Ok, parsed.Diagnostics.Status);
    }

    /// <summary>
    /// 章节切分启用判定（M0 §3）：命中 ≥3 且首命中位于前 20% 才切分；两处命中或首命中靠后 → 整篇单章。
    /// </summary>
    [Fact]
    public async Task ChapterSplit_EnablementRule_IsApplied()
    {
        using var host = new ParserTestHost();

        // 样本 1：3 处"第X章"且首命中在文首 → 切分为 3 章
        var three = "第一章 一\n\n甲\n\n第二章 二\n\n乙\n\n第三章 三\n\n丙";
        var p1 = await host.WriteFileAsync("three.txt", Encoding.UTF8.GetBytes(three));
        var d1 = await host.Registry.ParseFileAsync(p1, Ct);
        Assert.Equal(3, d1.Chapters.Count);

        // 样本 2：仅 2 处命中（<3）→ 整篇单章
        var two = "第一章 一\n\n甲\n\n第二章 二\n\n乙\n\n后记内容若干没有更多标题。";
        var p2 = await host.WriteFileAsync("two.txt", Encoding.UTF8.GetBytes(two));
        var d2 = await host.Registry.ParseFileAsync(p2, Ct);
        Assert.Single(d2.Chapters); // 不命中判定 → 单章

        // 样本 3：命中 ≥3 但首个命中位于全文 20% 之后 → 仍单章（启用判定第二个条件）
        var filler = string.Concat(Enumerable.Repeat("这一段是前置正文，用于把首个标题推到全文后段。", 40));
        var late = filler + "\n第一章 一\n甲\n\n第二章 二\n乙\n\n第三章 三\n丙";
        var p3 = await host.WriteFileAsync("late.txt", Encoding.UTF8.GetBytes(late));
        var d3 = await host.Registry.ParseFileAsync(p3, Ct);
        Assert.Single(d3.Chapters); // 首命中位置超 20% → 不启用切分

        // 样本 4：前置内容（首个命中之前的正文）以文档标题成章，不丢失
        // （章正文加长保证首命中位于全文前 20%，满足启用判定）
        var body1 = new string('甲', 40);
        var body2 = new string('乙', 40);
        var body3 = new string('丙', 40);
        var withLeading = "卷首语：本书讲述青州旧事。\n\n第一章 一\n" + body1 + "\n\n第二章 二\n" + body2 + "\n\n第三章 三\n" + body3;
        var p4 = await host.WriteFileAsync("lead.txt", Encoding.UTF8.GetBytes(withLeading));
        var d4 = await host.Registry.ParseFileAsync(p4, Ct);
        Assert.Equal(4, d4.Chapters.Count); // 前置内容 1 章 + 3 章
        Assert.Equal("lead", d4.Chapters[0].Title); // 前置章节以文档标题为章题
        Assert.Contains("卷首语", d4.Chapters[0].BodyText);
    }

    /// <summary>
    /// 兜底编码链：非 UTF-8 非 GBK 的纯 Latin-1 随机字节走 Replacement 兜底（Degraded）或拒绝；
    /// UTF-8 带 BOM 走 BOM 定码不降级（探测链覆盖验证）。
    /// </summary>
    [Fact]
    public async Task EncodingChain_BomUtf8_TakesPriority()
    {
        using var host = new ParserTestHost();

        // 样本：带 BOM 的 UTF-8（含中文与章节标题）
        var text = "第一章 起点\n\n青州城外的马帮带着盐巴归来。\n\n第二章 转折\n\n风雪突至。\n\n第三章 归途\n\n他们终于回到了城中。";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(text)).ToArray();
        var path = await host.WriteFileAsync("bom.txt", bytes);

        var parsed = await host.Registry.ParseFileAsync(path, Ct);

        Assert.Equal("UTF-8", parsed.Diagnostics.EncodingUsed); // BOM 直接定码
        Assert.Equal(ParseStatus.Ok, parsed.Diagnostics.Status); // 无降级
        Assert.Equal(3, parsed.Chapters.Count);
    }

    /// <summary>
    /// 未知扩展名拒绝（偏差验证）：SourceType 未登记 Unknown，注册表按 InvalidArgument 拒绝而非返回值。
    /// </summary>
    [Fact]
    public async Task UnknownExtension_IsRejectedAtDetection()
    {
        using var host = new ParserTestHost();

        Assert.Throws<Mojing.Core.MojingException>(() => host.Registry.DetectFromFileExtension("novel.docx"));
    }
}
