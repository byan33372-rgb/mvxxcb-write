using System.Text;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Services;
using Mojing.Parsing;
using Mojing.Tests.Data;
using Xunit;

namespace Mojing.Tests.Parsing;

/// <summary>
/// 素材服务层用例（Quality 测试计划 TC-GS 素材 FTS 检索命中 + 重复导入 Duplicate 状态）：
/// FTS trigram 子串命中 / &lt;3 字符降级 LIKE / 双引号转义安全 / 队列重复检测状态机。
/// 复用 Data 测试宿主（独立临时数据根，用例间零串扰）。
/// </summary>
public sealed class MaterialServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>建项目并打开（CreateAsync 只落盘不开库，OpenAsync 后 IProjectDbProvider.Current 才就位）。</summary>
    private static async Task<(MaterialService Materials, ParserRegistry Registry)> CreateProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync("测试小说", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后 _current 生效，素材服务可读写项目库
        var registry = new ParserRegistry();
        var materials = new MaterialService(host.Projects, registry); // ProjectService 实现 IProjectDbProvider
        return (materials, registry);
    }

    /// <summary>
    /// TC-GS_MaterialFtsSearchHit：≥3 字符查询走 material_fts trigram MATCH（任意子串命中中文）；
    /// &lt;3 字符降级 LIKE 仍命中；无关词无命中。
    /// </summary>
    [Fact]
    public async Task MaterialFtsSearch_HitsChineseSubstring()
    {
        using var host = new DataTestHost();
        var (materials, _) = await CreateProjectAsync(host);

        // 样本：剪贴板文本导入（content_text 含"青州马帮"）
        var dto = await materials.ImportTextAsync(
            "青州马帮的传说：他推开门，往青州的方向走去，山道上盐马成队。",
            SourceType.Clipboard, "clipboard://2026-11-13T00:00:00.0000000Z", Ct);
        Assert.True(dto.Id > 0);

        // 主路径：3 字查询 → trigram MATCH 命中（词内子串，unicode61 做不到的能力）
        var hits = await materials.SearchAsync("州马帮", null, 20, Ct);
        Assert.Contains(hits, h => h.Id == dto.Id);

        // 降级路径：<3 字符 → LIKE 命中（trigram 最小查询单元为 3 字符）
        var likeHits = await materials.SearchAsync("马帮", null, 20, Ct);
        Assert.Contains(likeHits, h => h.Id == dto.Id);

        // 标题命中：同一条素材按标题关键词也可检索
        var titleHits = await materials.SearchAsync("的传说", null, 20, Ct);
        Assert.Contains(titleHits, h => h.Id == dto.Id);

        // 无关词：无命中（不打扰作者）
        var miss = await materials.SearchAsync("金陵漂泊录", null, 20, Ct);
        Assert.Empty(miss);

        // 查询词含双引号：短语转义后不抛错（防 FTS 语法注入）
        var quoted = await materials.SearchAsync("帮\"的传", null, 20, Ct);
        Assert.NotNull(quoted);
    }

    /// <summary>
    /// 重复导入检测（AD-063）：同一文件经队列导入两次，第二次指纹命中 → Duplicate 状态，落库仅一条。
    /// </summary>
    [Fact]
    public async Task DuplicateImport_SecondEnqueue_EntersDuplicateState()
    {
        using var host = new DataTestHost();
        var (materials, registry) = await CreateProjectAsync(host);
        var import = new MaterialImportService(host.Projects, materials, registry);

        // 样本文件：程序化构造"第X章"文本（测试样本不依赖外部资源）
        var text = "第一章 出门\n\n他推开门，往青州的方向走去。\n\n第二章 山道\n\n山道崎岖，马蹄声碎。\n\n第三章 城中\n\n城中灯火，人声鼎沸。";
        var path = Path.Combine(Path.GetTempPath(), $"mojing_dup_{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, text, Encoding.UTF8);
        try
        {
            await import.EnqueueFileAsync(path, Ct); // 第一次：完整流水线 → Succeeded
            await import.EnqueueFileAsync(path, Ct); // 第二次：指纹命中 → Duplicate（源文件保留）

            // 轮询等待后台单工作线程完成两项（终态判定，超时 15 秒防死等）
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = import.Snapshot();
                if (snapshot.Count >= 2
                    && snapshot[0].State == ImportQueueState.Succeeded
                    && snapshot[1].State is ImportQueueState.Duplicate)
                {
                    break;
                }

                await Task.Delay(50);
            }

            var items = import.Snapshot();
            Assert.Equal(2, items.Count);
            Assert.Equal(ImportQueueState.Succeeded, items[0].State);
            Assert.NotNull(items[0].MaterialId);
            Assert.Equal(ImportQueueState.Duplicate, items[1].State); // 重复默认跳过（AD-063）
            Assert.Null(items[1].MaterialId);                         // 重复项不落库

            // 落库对账：同指纹仅一条素材
            var all = await materials.SearchAsync(string.Empty, null, 50, Ct);
            Assert.Single(all);
        }
        finally
        {
            File.Delete(path); // 清理样本文件（源文件在队列 Duplicate 语义下原样保留，此处只是测试清理）
        }
    }

    /// <summary>
    /// 摘录创建（AD-040 基线）：从素材选区按 UTF-16 偏移截取独立副本，position_ref 按 A05 语法生成；
    /// 素材删除后摘录级联清除（Database/02 §3 CASCADE）。
    /// </summary>
    [Fact]
    public async Task Excerpt_CreateFromMaterial_SlicesAndCascades()
    {
        using var host = new DataTestHost();
        var (materials, _) = await CreateProjectAsync(host);
        var excerpts = new MaterialExcerptService(host.Projects, materials);

        var dto = await materials.ImportTextAsync("青州马帮的传说\n\n第二段落内容在这里。", SourceType.Clipboard,
            "clipboard://2026-11-13T00:00:00.0000000Z", Ct);

        var excerpt = await excerpts.CreateFromMaterialAsync(dto.Id, 0, 7, Ct); // 取前 7 字（不含换行）
        Assert.Equal("青州马帮的传说", excerpt.ContentText);
        Assert.StartsWith("clip:", excerpt.PositionRef); // 剪贴板素材 anchor=clip:<导入时刻>
        Assert.EndsWith("@0-7", excerpt.PositionRef);

        // 打标（标签池与素材共用）：自动建标签 + 摘录关联
        await excerpts.LinkTagAsync(excerpt.Id, "青州", Ct);
        var list = await excerpts.ListAsync(new ExcerptQuery(null, ["青州"], null, null, 0, 10), Ct);
        Assert.Contains(list, e => e.Id == excerpt.Id);

        // 删除素材 → 摘录级联清除（CASCADE）
        await materials.DeleteAsync(dto.Id, Ct);
        var after = await excerpts.ListAsync(new ExcerptQuery(null, null, null, dto.Id, 0, 10), Ct);
        Assert.Empty(after);
    }
}
