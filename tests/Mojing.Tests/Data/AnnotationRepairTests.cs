using Mojing.Core;
using Mojing.Core.Algorithms;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Services;

namespace Mojing.Tests.Data;

/// <summary>
/// 批注五级锚点修复用例（Quality 计划 TC-AR01）：①原位命中 1.0 → ②选区唯一精确匹配 0.9 与多处 0.85 →
/// ③上下文联合定位 0.7 → ④全失效空列表；绑定写回 degraded=0、标记失效 degraded=1、非法偏移拒绝。
/// 复用 DataTestHost 临时库基建；"重开失配"场景以覆盖正文模拟（编辑器之外改库的等价路径）。
/// </summary>
public sealed class AnnotationRepairTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>构造待测服务组：文档服务（正文/批注读写）+ 五级修复服务。</summary>
    private static (ChapterDocumentService Docs, ChapterTreeService Tree, AnnotationRepairService Repair)
        BuildServices(DataTestHost host)
    {
        var provider = (IProjectDbProvider)host.Projects;
        var log = new FileLogWriter(host.Paths.LogsRoot);
        return (new ChapterDocumentService(provider, host.Projects.OpLog, log),
                new ChapterTreeService(provider, host.Projects.OpLog, log),
                new AnnotationRepairService(provider, host.Projects.OpLog));
    }

    /// <summary>打开测试项目（用例公共前置）。</summary>
    private static async Task OpenProjectAsync(DataTestHost host)
    {
        var info = await host.Projects.CreateAsync($"修复测试{Guid.NewGuid():N}", Ct);
        await host.Projects.OpenAsync(info.DbPath, Ct); // 打开后各服务才有当前库
    }

    /// <summary>
    /// 建章 + 写正文 + 落批注（degraded=true 模拟失配待修复态），返回 (章 id, 批注 id)。
    /// selected/context 为创建时快照（历史指纹），与当前正文允许不一致——正是修复流程的存在前提。
    /// </summary>
    private static async Task<(int ChapterId, int AnnotationId)> CreateChapterWithAnnotationAsync(
        ChapterTreeService tree, ChapterDocumentService docs,
        string body, int start, int end, string selected, string before, string after)
    {
        var chapterId = await tree.CreateChapterAsync(null, "修复测试章", Ct);
        await docs.SaveBodyAsync(chapterId, body, TextDiff.CountNonWhitespace(body), Ct); // 正文先落库
        var saved = await docs.SaveAnnotationsAsync(chapterId, new[]
        {
            new AnnotationDto(0, chapterId, start, end, selected, "修复用批注", AnnotationKind.Comment,
                AnchorStatus.Open, Degraded: true, before, after, DateTime.UtcNow, DateTime.UtcNow),
        }, Ct);
        return (chapterId, saved[0].Id); // 落库后主键已回填
    }

    /// <summary>
    /// TC-AR01_五级修复与人工绑定：覆盖 ①原位 1.0 / ②唯一 0.9 + 绑定写回 / ②多处 0.85 / ③上下文 0.7 /
    /// ④全失效空列表 / 标记失效 / 非法偏移与不存在批注拒绝（AD-038/056）。
    /// </summary>
    [Fact]
    public async Task RepairFiveLevels_OriginalExactContextAndLost()
    {
        using var host = new DataTestHost();
        await OpenProjectAsync(host);
        var (docs, tree, repair) = BuildServices(host);

        // ---- ① 原始位置直接有效：偏移合法 + 选区文本一致 → 唯一候选 1.0（通常不进修复流程）----
        var body1 = "夜渡之后，风声渐紧。"; // "夜渡之后" = [0,4)
        var (chapterId1, id1) = await CreateChapterWithAnnotationAsync(tree, docs, body1, 0, 4, "夜渡之后", "", "，风声渐紧。");
        var candidates1 = await repair.FindCandidatesAsync(id1, Ct);
        var c1 = Assert.Single(candidates1);
        Assert.Equal(1.0, c1.Confidence);
        Assert.Equal(RepairCandidateSource.OriginalPosition, c1.Source);
        Assert.Equal(0, c1.StartOffset);
        Assert.Equal(4, c1.EndOffset);

        // ---- ② 选区文本唯一精确匹配：外部覆盖正文后原位失配，选区在正文中仅一处 → 候选 0.9 ----
        var body2 = "黎明时分。夜渡之后，江雾漫起。"; // "夜渡之后" 移至 [5,9)
        await docs.SaveBodyAsync(chapterId1, body2, TextDiff.CountNonWhitespace(body2), Ct); // 模拟编辑器之外覆盖正文（批注行保持 [0,4) 不动）
        var candidates2 = await repair.FindCandidatesAsync(id1, Ct);
        var c2 = Assert.Single(candidates2);
        Assert.Equal(0.9, c2.Confidence);
        Assert.Equal(RepairCandidateSource.ExactMatch, c2.Source);
        Assert.Equal(5, c2.StartOffset);
        Assert.Equal(9, c2.EndOffset);

        // 人工确认绑定：写回偏移 + degraded=0（AD-056：绑定仅由确认入口调用）
        await repair.BindAsync(id1, 5, 9, Ct);
        var bound = (await docs.GetAnnotationsAsync(chapterId1, Ct)).Single(a => a.Id == id1);
        Assert.Equal(5, bound.StartOffset);
        Assert.Equal(9, bound.EndOffset);
        Assert.False(bound.Degraded, "绑定后应解除降级（degraded=0）");

        // ---- ③ 选区多处出现：②级列出全部候选（0.85，按距原位升序）----
        var body3 = "前序一句。夜渡之后江雾漫起，又一夜渡之后风止。"; // "夜渡之后" 在 5 与 16 两处
        var (_, id3) = await CreateChapterWithAnnotationAsync(tree, docs, body3, 0, 4, "夜渡之后", "", "，风声渐紧");
        var candidates3 = await repair.FindCandidatesAsync(id3, Ct);
        Assert.Equal(2, candidates3.Count);
        Assert.All(candidates3, c => Assert.Equal(0.85, c.Confidence));
        Assert.All(candidates3, c => Assert.Equal(RepairCandidateSource.ExactMatch, c.Source));
        Assert.Equal(new[] { 5, 16 }, candidates3.Select(c => c.StartOffset).ToArray()); // 距原位升序
        Assert.All(candidates3, c => Assert.Equal(4, c.EndOffset - c.StartOffset));      // 选区长度保持

        // ---- ④ 上下文联合定位：选区已消失，前后文快照可定位 → 候选 [pos_b, pos_a) 0.7 ----
        var body4 = "暮色四合。江雾漫起，橹声欸乃。"; // before 尾"暮色四合"于 0 起（pos_b=4）、after 头"，橹声欸乃"于 9 起
        var (_, id4) = await CreateChapterWithAnnotationAsync(tree, docs, body4, 0, 4, "已消失的旧句", "暮色四合", "，橹声欸乃");
        var candidates4 = await repair.FindCandidatesAsync(id4, Ct);
        var c4 = Assert.Single(candidates4);
        Assert.Equal(0.7, c4.Confidence);
        Assert.Equal(RepairCandidateSource.ContextMatch, c4.Source);
        Assert.Equal(4, c4.StartOffset);
        Assert.Equal(9, c4.EndOffset); // 间隙 5 ≤ 6×1.5+10（Modules/02 §3 约束）

        // ---- ⑤ 全失效：选区/上下文/指纹/模糊全部无匹配 → 空列表（面板显示"未找到任何候选位置"）----
        var body5 = "山川异域。"; // 与选区及上下文完全无关的短正文
        var (chapterId5, id5) = await CreateChapterWithAnnotationAsync(tree, docs, body5, 0, 4, "夜渡之后", "暮色四合", "，橹声欸乃");
        var candidates5 = await repair.FindCandidatesAsync(id5, Ct);
        Assert.Empty(candidates5);

        // ---- ⑥ 标记失效：degraded=1，内容保留（Modules/02 §4）----
        await repair.MarkLostAsync(id5, Ct);
        var lost = (await docs.GetAnnotationsAsync(chapterId5, Ct)).Single(a => a.Id == id5);
        Assert.True(lost.Degraded);
        Assert.Equal("修复用批注", lost.NoteText); // 批注内容完整保留

        // ---- ⑦ 非法偏移拒绝：越界 / 负起点 / 起点大于终点（Modules/02 §6 重新校验约束）----
        await Assert.ThrowsAsync<MojingException>(() => repair.BindAsync(id5, 0, body5.Length + 10, Ct));
        await Assert.ThrowsAsync<MojingException>(() => repair.BindAsync(id5, -1, 2, Ct));
        await Assert.ThrowsAsync<MojingException>(() => repair.BindAsync(id5, 3, 1, Ct));

        // ---- ⑧ 批注不存在拒绝 ----
        await Assert.ThrowsAsync<MojingException>(() => repair.FindCandidatesAsync(999999, Ct));
        await Assert.ThrowsAsync<MojingException>(() => repair.MarkLostAsync(999999, Ct));
    }
}
