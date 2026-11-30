using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Data.Database;

namespace Mojing.Tests.Worldview;

/// <summary>
/// TC-M01 / TC-M02 提及扫描（M0 §3 + Modules/04 §8 重扫策略）：
/// 扫描产 Candidate → 人工 Confirm → 出场查询口径；deltas 平移 + body[start:end]==matched_text 校验降级；
/// Ignored 按 (entry_id, matched_text) 抑制；ChapterSavedMessage 2 秒防抖合并（宿主注入 80ms，确定性收敛）。
/// 正文写入用直写 DB（不广播），避免文档服务保存消息与用例内显式扫描互相触发竞态。
/// </summary>
public sealed class MentionScanTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>等待异步条件成立（防抖收敛轮询；超时 3 秒判失败）。</summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }
            await Task.Delay(20);
        }
        Assert.True(await condition(), "等待扫描完成超时（防抖路径未收敛）");
    }

    /// <summary>直写章节正文（单事务，不经文档服务——测试内不触发保存广播）。</summary>
    private static async Task WriteBodyAsync(WorldviewTestHost host, int chapterId, string body)
    {
        await host.Db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 测试内直写正文
            await conn.ExecuteAsync(
                "UPDATE Chapter SET body_text = @body, word_count = @wc, updated_at = @now WHERE id = @chapterId",
                new { body, wc = body.Length, now = DateTime.UtcNow.ToString("O"), chapterId }, tx);
            tx.Commit();
        });
    }

    /// <summary>
    /// TC-M01：直接重扫产两条候选（正名+别名，重叠消解保留最长）→ Confirm 一条 → 出场查询只含 Confirmed；
    /// ChapterSavedMessage → 防抖 → 重扫路径同样收敛；Ignored 按 (entry_id, matched_text) 抑制重建。
    /// </summary>
    [Fact]
    public async Task Scan_ProducesCandidates_Confirm_FeedsAppearance()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "林晚照", "女主角", Ct);
        await host.Entries.AddAliasAsync(entryId, "晚照", Ct);

        var chapterId = await host.Tree.CreateChapterAsync(null, "第一章 入门", Ct);
        var body = "晚照夜访林晚照。"; // 0晚1照2夜3访4林5晚6照7。 → 别名@[0,2)、正名@[4,7)、别名@[5,7) 重叠被消解
        await WriteBodyAsync(host, chapterId, body);

        // ---- 直接重扫：候选 2 条（[0,2) 别名 + [4,7) 正名；[5,7) 与正名重叠被左端点+最长优先消解）----
        await host.Scanner.RescanChapterAsync(chapterId, Array.Empty<OffsetDelta>(), Ct);
        var mentions = await host.Scanner.GetChapterMentionsAsync(chapterId, Ct);
        Assert.Equal(2, mentions.Count);
        Assert.All(mentions, m => Assert.Equal(MentionStatus.Candidate, m.Status));
        Assert.Equal("晚照", mentions[0].MatchedText);       // 起点更小的别名在前
        Assert.Equal(0, mentions[0].StartOffset);
        Assert.Equal("林晚照", mentions[1].MatchedText);     // 正名
        Assert.Equal(4, mentions[1].StartOffset);
        Assert.Equal(7, mentions[1].EndOffset);

        // ---- Confirm 正名候选：计入出场；Candidate 不计入（Modules/04 §8.1 口径）----
        var toConfirm = mentions.First(m => m.MatchedText == "林晚照");
        await host.Scanner.ConfirmAsync(toConfirm.Id, Ct);
        var appearance = await host.Scanner.GetEntryMentionsAsync(entryId, includeCandidates: false, Ct);
        var confirmedRow = Assert.Single(appearance);
        Assert.Equal(chapterId, confirmedRow.ChapterId);
        Assert.Equal("第一章 入门", confirmedRow.ChapterTitle);
        Assert.Equal(4, confirmedRow.StartOffset);
        Assert.Equal(MentionStatus.Confirmed, confirmedRow.Status);
        Assert.NotEmpty(confirmedRow.ContextBefore); // 上下文片段已构建

        // includeCandidates=true 时仍能看到另一条候选
        var withCandidates = await host.Scanner.GetEntryMentionsAsync(entryId, includeCandidates: true, Ct);
        Assert.Equal(2, withCandidates.Count);

        // 详情出场统计联动（ConfirmedCount/ChapterCount/首次出场章）
        var detail = await host.Entries.GetDetailAsync(entryId, Ct);
        Assert.Equal(1, detail.ConfirmedCount);
        Assert.Equal(1, detail.ChapterCount);
        Assert.Equal(chapterId, detail.FirstChapterId);
        Assert.Equal("第一章 入门", detail.FirstChapterTitle);
        Assert.Equal(1, detail.CandidateCount);

        // ---- 消息驱动路径：ChapterSavedMessage → 80ms 防抖合并 → 重扫（候选全删重建 → 新 id 可证收敛）----
        var preSendCandidateId = (await host.Scanner.GetChapterMentionsAsync(chapterId, Ct))
            .First(m => m.Status == MentionStatus.Candidate).Id;
        WeakReferenceMessenger.Default.Send(new ChapterSavedMessage(chapterId, DateTime.UtcNow, Array.Empty<OffsetDelta>()));
        await WaitUntilAsync(async () =>
        {
            var latest = await host.Scanner.GetChapterMentionsAsync(chapterId, Ct);
            var candidate = latest.FirstOrDefault(m => m.Status == MentionStatus.Candidate);
            return candidate is not null && candidate.Id != preSendCandidateId; // 候选重建（新 id）+ Confirmed 保留
        });

        // ---- Ignored 抑制：忽略别名候选后重扫，不再产出该文本候选 ----
        var aliasCandidate = (await host.Scanner.GetChapterMentionsAsync(chapterId, Ct)).First(m => m.MatchedText == "晚照");
        await host.Scanner.IgnoreAsync(aliasCandidate.Id, Ct);
        await host.Scanner.RescanChapterAsync(chapterId, Array.Empty<OffsetDelta>(), Ct);
        var afterIgnore = await host.Scanner.GetChapterMentionsAsync(chapterId, Ct); // 章内查询返回全状态
        Assert.Equal(2, afterIgnore.Count);                                          // Ignored 行保留 + Confirmed 行
        var activeAfterIgnore = afterIgnore.Where(m => m.Status != MentionStatus.Ignored).ToList();
        var confirmedOnly = Assert.Single(activeAfterIgnore);                        // 活跃提及仅剩 Confirmed
        Assert.Equal(MentionStatus.Confirmed, confirmedOnly.Status);                 // 别名命中被 (entry_id, matched_text) 抑制
        Assert.Equal("林晚照", confirmedOnly.MatchedText);
    }

    /// <summary>
    /// TC-M02：Confirmed 提及在正文变化后按 deltas 平移并通过文本校验保持 Confirmed；
    /// 整章替换（空 deltas）下文本不符 → 降级 Candidate（重扫策略核心分支）。
    /// </summary>
    [Fact]
    public async Task Rescan_ShiftsConfirmedByDeltas_AndDowngradesOnMismatch()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "沈孤鸿", "", Ct);
        var chapterId = await host.Tree.CreateChapterAsync(null, "第二章 试剑", Ct);
        var body = "沈孤鸿拔剑。"; // [0,3) 沈孤鸿（3 字符）
        await WriteBodyAsync(host, chapterId, body);
        await host.Scanner.RescanChapterAsync(chapterId, Array.Empty<OffsetDelta>(), Ct);

        var mention = Assert.Single(await host.Scanner.GetChapterMentionsAsync(chapterId, Ct));
        await host.Scanner.ConfirmAsync(mention.Id, Ct);

        // ---- 正向：前插"第三章 "（4 字符），deltas=[(0,+4)] → Confirmed 平移到 [4,7) 且文本校验通过 ----
        var shiftedBody = "第三章 沈孤鸿拔剑。"; // 0第1三2章3␣4沈5孤6鸿7拔8剑9。
        await WriteBodyAsync(host, chapterId, shiftedBody);
        await host.Scanner.RescanChapterAsync(chapterId, [new OffsetDelta(0, 4)], Ct);

        var afterShift = Assert.Single(await host.Scanner.GetChapterMentionsAsync(chapterId, Ct));
        Assert.Equal(MentionStatus.Confirmed, afterShift.Status);   // 平移 + 校验通过 → 保持 Confirmed
        Assert.Equal(4, afterShift.StartOffset);
        Assert.Equal(7, afterShift.EndOffset);                      // 沈孤鸿 = [4,7)（3 字符）
        Assert.Equal("沈孤鸿", afterShift.MatchedText);             // matched_text 快照不变

        // ---- 反向：整章替换为不含该词的正文（空 deltas=整章级替换）→ 校验不符 → 降级 Candidate ----
        var replacedBody = "尾声 长剑归鞘。"; // [4,7)="剑归鞘" ≠ "沈孤鸿"
        await WriteBodyAsync(host, chapterId, replacedBody);
        await host.Scanner.RescanChapterAsync(chapterId, Array.Empty<OffsetDelta>(), Ct);

        var afterReplace = Assert.Single(await host.Scanner.GetChapterMentionsAsync(chapterId, Ct));
        Assert.Equal(MentionStatus.Candidate, afterReplace.Status); // 校验不符 → 降级
        Assert.Equal("沈孤鸿", afterReplace.MatchedText);           // matched_text 快照保留
        Assert.Equal(4, afterReplace.StartOffset);                  // 降级行保留平移后偏移
        _ = entryId;
    }

    /// <summary>单字模式不入自动扫描（AD-025：≥2 字符才入），但单字别名可登记。</summary>
    [Fact]
    public async Task SingleCharAlias_RegisteredButExcludedFromScan()
    {
        using var host = new WorldviewTestHost();
        var entryId = await host.Entries.CreateAsync("Character", "阿离", "", Ct);
        await host.Entries.AddAliasAsync(entryId, "离", Ct); // 单字别名允许登记（AD-025 Q2）

        var chapterId = await host.Tree.CreateChapterAsync(null, "第一章", Ct);
        var body = "离去了，阿离沉默。"; // 0离1去2了3，4阿5离6沉7默8。
        await WriteBodyAsync(host, chapterId, body);
        await host.Scanner.RescanChapterAsync(chapterId, Array.Empty<OffsetDelta>(), Ct);

        var mentions = await host.Scanner.GetChapterMentionsAsync(chapterId, Ct);
        var single = Assert.Single(mentions); // 单字"离"@0 不产候选，正名"阿离"@4 产候选
        Assert.Equal("阿离", single.MatchedText);
        Assert.Equal(4, single.StartOffset);
        _ = entryId;
    }
}
