using System.Text;
using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Services;

namespace Mojing.Tests.Data;

/// <summary>
/// 稿件导出用例（Quality 计划 TC-EX01）：TXT（卷分隔行可配 + 章标题行 + 正文）与 Markdown（卷 # / 章 ##）
/// 全量导出逐字符校验、GB18030 编码往返、单卷/单章范围导出、目录缺失拒绝。
/// 复用 DataTestHost 临时库基建（每个用例独立数据根与导出目录，互不串扰）。
/// </summary>
public sealed class ExportTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>构造待测服务组：章节树（建卷建章）+ 导出服务。</summary>
    private static (ChapterTreeService Tree, ChapterDocumentService Docs, ExportService Export) BuildServices(DataTestHost host)
    {
        var provider = (IProjectDbProvider)host.Projects;
        var log = new FileLogWriter(host.Paths.LogsRoot);
        return (new ChapterTreeService(provider, host.Projects.OpLog, log),
                new ChapterDocumentService(provider, host.Projects.OpLog, log),
                new ExportService(provider, host.Projects.OpLog));
    }

    /// <summary>打开测试项目（用例公共前置）。</summary>
    private static async Task OpenProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync($"导出测试{Guid.NewGuid():N}", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后各服务才有当前库
    }

    /// <summary>写入章节正文（非空白字符口径计数，AD-007）。</summary>
    private static async Task SaveBodyAsync(ChapterDocumentService docs, int chapterId, string body)
        => await docs.SaveBodyAsync(chapterId, body, TextDiff.CountNonWhitespace(body), Ct);

    /// <summary>
    /// TC-EX01_TXT与Markdown导出逐字符校验：全量 TXT（含卷分隔行与未分卷组）、全量 Markdown、
    /// GB18030 编码往返、单卷与单章范围导出、目录不存在拒绝（MojingException InvalidArgument）。
    /// </summary>
    [Fact]
    public async Task ExportTxtAndMarkdown_ExactContent()
    {
        using var host = new DataTestHost();
        await OpenProjectAsync(host);
        var (tree, docs, export) = BuildServices(host);
        var outDir = Path.Combine(host.RootPath, "export_out"); // 用例专属导出目录（临时数据根内）
        Directory.CreateDirectory(outDir);

        // ---- 数据铺设：两卷 + 一章未分卷（覆盖全部分组形态）----
        var vol1 = await tree.CreateVolumeAsync("第一卷 测试", Ct);
        var ch1 = await tree.CreateChapterAsync(vol1, "第一章 起风", Ct);
        await SaveBodyAsync(docs, ch1, "风起于青萍之末。");
        var ch2 = await tree.CreateChapterAsync(vol1, "第二章 云涌", Ct);
        await SaveBodyAsync(docs, ch2, "云涌于深谷之间。");
        var vol2 = await tree.CreateVolumeAsync("第二卷 归途", Ct);
        var ch3 = await tree.CreateChapterAsync(vol2, "第三章 归帆", Ct);
        await SaveBodyAsync(docs, ch3, "帆影渐近故乡岸。");
        var ch4 = await tree.CreateChapterAsync(null, "番外", Ct); // 未分卷章 → "未分卷"组
        await SaveBodyAsync(docs, ch4, "番外正文内容。");

        // ---- ① 全量 TXT（UTF-8 + 卷分隔行 {0} 占位）：逐字符校验 ----
        var txtPath = Path.Combine(outDir, "全书.txt");
        var txtResult = await export.ExportTxtAsync(null, null, "════ {0} ════", ExportTextEncoding.Utf8, txtPath, Ct);
        var expectedTxt =
            "第一章 起风\n\n风起于青萍之末。" +
            "\n\n第二章 云涌\n\n云涌于深谷之间。" +
            "\n\n════ 第二卷 归途 ════\n\n第三章 归帆\n\n帆影渐近故乡岸。" + // 分隔行置于非首卷分组前
            "\n\n════ 未分卷 ════\n\n番外\n\n番外正文内容。" +
            "\n"; // 文末单换行
        Assert.Equal(expectedTxt, await File.ReadAllTextAsync(txtPath)); // 逐字符一致
        Assert.Equal(4, txtResult.ChapterCount);
        Assert.Equal(3, txtResult.VolumeCount);                          // 两卷 + 未分卷组
        Assert.Equal(Encoding.UTF8.GetByteCount(expectedTxt), txtResult.FileBytes);
        Assert.Equal(Path.GetFullPath(txtPath), txtResult.TargetPath);

        // ---- ② 全量 Markdown（卷 # 一级 / 章 ## 二级 / 未分卷仅 ##）：逐字符校验 ----
        var mdPath = Path.Combine(outDir, "全书.md");
        var mdResult = await export.ExportMarkdownAsync(null, null, mdPath, Ct);
        var expectedMd =
            "# 第一卷 测试\n\n## 第一章 起风\n\n风起于青萍之末。" +
            "\n\n## 第二章 云涌\n\n云涌于深谷之间。" +
            "\n\n# 第二卷 归途\n\n## 第三章 归帆\n\n帆影渐近故乡岸。" +
            "\n\n## 番外\n\n番外正文内容。" +
            "\n";
        Assert.Equal(expectedMd, await File.ReadAllTextAsync(mdPath)); // 逐字符一致
        Assert.Equal(4, mdResult.ChapterCount);

        // ---- ③ GB18030 编码往返：按 GB18030 解码内容一致，且字节与 UTF-8 不同 ----
        var gbPath = Path.Combine(outDir, "单章_gb.txt");
        await export.ExportTxtAsync(null, new[] { ch2 }, "", ExportTextEncoding.Gb18030, gbPath, Ct);
        var gbBytes = await File.ReadAllBytesAsync(gbPath);
        var expectedSingle = "第二章 云涌\n\n云涌于深谷之间。\n";
        Assert.Equal(expectedSingle, Encoding.GetEncoding("GB18030").GetString(gbBytes)); // 解码往返一致
        Assert.False(gbBytes.SequenceEqual(Encoding.UTF8.GetBytes(expectedSingle)));      // 中文字节编码确有差异

        // ---- ④ 单卷导出：仅该卷章，Markdown 卷标题保留 ----
        var volMdPath = Path.Combine(outDir, "单卷.md");
        await export.ExportMarkdownAsync(vol2, null, volMdPath, Ct);
        Assert.Equal("# 第二卷 归途\n\n## 第三章 归帆\n\n帆影渐近故乡岸。\n", await File.ReadAllTextAsync(volMdPath));

        // ---- ⑤ 目录不存在拒绝 / 范围互斥拒绝 ----
        await Assert.ThrowsAsync<MojingException>(() =>
            export.ExportTxtAsync(null, null, "", ExportTextEncoding.Utf8, Path.Combine(outDir, "缺失目录", "x.txt"), Ct));
        await Assert.ThrowsAsync<MojingException>(() =>
            export.ExportTxtAsync(vol1, new[] { ch1 }, "", ExportTextEncoding.Utf8, Path.Combine(outDir, "x.txt"), Ct));
        await Assert.ThrowsAsync<MojingException>(() =>
            export.ExportMarkdownAsync(null, Array.Empty<int>(), Path.Combine(outDir, "x.md"), Ct));
    }
}
