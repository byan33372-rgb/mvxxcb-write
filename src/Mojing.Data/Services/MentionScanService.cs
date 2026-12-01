using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories;

namespace Mojing.Data.Services;

/// <summary>
/// 提及扫描服务（IMentionScanService 实现，M0 §3 + Modules/04 §8）：
/// 订阅 ChapterSavedMessage → 2 秒防抖合并 → MatchAll 该章 → Candidate 全删重建（单事务）；
/// Confirmed 按消息 deltas 平移后以 body[start:end]==matched_text 校验（不符降级 Candidate）；
/// Ignored 平移后按 (entry_id, matched_text) 抑制重建；完成后广播 MentionScanCompletedMessage。
/// 所属 Mojing.Data；模式集重建由 EntriesChangedMessage 触发（词条/别名增删改后置脏标记，扫描前惰性重建）。
/// </summary>
/// <remarks>
/// 红线：扫描服务对 Entry/EntryAlias/EntryRelation 零写——绝不自动建立关系、绝不改写词条数据（M0 继承结论）；
/// 批量写经 ProjectDatabase.WriteAsync 串行化（Architecture/05 §10）。
/// 防抖合并语义：同一章连续保存时按序拼接 deltas（保存增量相对上一保存正文），空增量列表表示整章级替换（恢复路径），
/// 以"校验正文切片"兜底，偏移口径 UTF-16 char 0 基（AD-007）。
/// </remarks>
public sealed class MentionScanService : IMentionScanService, IRecipient<ChapterSavedMessage>, IRecipient<EntriesChangedMessage>, IDisposable
{
    /// <summary>默认防抖时长：保存后 2 秒合并（Architecture/04 §5 关键数值契约）。</summary>
    private const int DefaultDebounceMs = 2000;

    /// <summary>出场片段的上下文半径（命中前后各 30 字，Modules/04 §8.1）。</summary>
    private const int AppearanceContextRadius = 30;

    private readonly IProjectDbProvider _provider;  // 当前项目库（未打开时直接跳过消息）
    private readonly IMentionMatcher _matcher;      // 匹配器（Core AhoCorasick 包装）
    private readonly ILogWriter _log;               // 应用日志（禁止写正文内容）
    private readonly int _debounceMs;               // 防抖时长（测试可注入缩短）

    /// <summary>待扫描章节 → 待应用的增量序列（防抖窗口内合并；空列表=整章级替换，仅校验不平移）。</summary>
    private readonly ConcurrentDictionary<int, IReadOnlyList<OffsetDelta>> _pending = new();

    /// <summary>防抖计时器（单例：任一章节保存即重置 2 秒倒计时，到期一次性消费全部待扫章节）。</summary>
    private Timer? _timer;
    private readonly object _timerLock = new();

    /// <summary>模式集脏标记：词条/别名变更后置位，下一次扫描前重建（避免在消息线程上做 IO）。</summary>
    private volatile bool _needsRebuild = true;

    private bool _disposed; // Dispose 幂等标记

    /// <param name="provider">当前项目库提供方。</param>
    /// <param name="matcher">提及匹配器（MentionMatcher）。</param>
    /// <param name="log">应用日志器。</param>
    /// <param name="debounceMs">防抖毫秒数（默认 2000；测试注入更短值以确定性验证消息路径）。</param>
    public MentionScanService(IProjectDbProvider provider, IMentionMatcher matcher, ILogWriter log, int debounceMs = DefaultDebounceMs)
    {
        _provider = provider;
        _matcher = matcher;
        _log = log;
        _debounceMs = Math.Max(0, debounceMs);

        // 订阅保存与词条变更广播（WeakReferenceMessenger.Default，Architecture/04 §4；Dispose 注销）
        WeakReferenceMessenger.Default.Register<ChapterSavedMessage>(this);
        WeakReferenceMessenger.Default.Register<EntriesChangedMessage>(this);
    }

    /// <summary>释放：注销消息订阅并停掉防抖计时器（面板关闭/测试收尾必须调用）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _timer?.Dispose();
        _timer = null;
    }

    // ============ 消息接收（防抖入口）============

    /// <summary>
    /// 章节保存消息：记录该章待应用增量并重置 2 秒防抖；到期后台执行重扫（不在消息线程做 IO）。
    /// </summary>
    public void Receive(ChapterSavedMessage message)
    {
        if (_disposed || _provider.Current is null)
        {
            return; // 未打开项目不响应（壳层只挂载已打开项目的服务）
        }

        // 防抖合并：同一章窗口内多批增量按序拼接；空增量（整章级替换）覆盖为"仅校验"语义
        _pending.AddOrUpdate(message.ChapterId, message.Deltas, (_, old) => MergeDeltas(old, message.Deltas));

        lock (_timerLock) // 单计时器：任一保存重置倒计时（合并窗口）
        {
            if (_disposed)
            {
                return;
            }
            if (_timer is null)
            {
                _timer = new Timer(OnDebounceElapsed, null, _debounceMs, Timeout.Infinite);
            }
            else
            {
                _timer.Change(_debounceMs, Timeout.Infinite);
            }
        }
    }

    /// <summary>
    /// 词条变更消息：置脏标记，下一次扫描前从库重建模式集（正名+别名，≥2 字过滤在匹配器内执行，AD-025）。
    /// </summary>
    public void Receive(EntriesChangedMessage message)
    {
        _needsRebuild = true; // 任意变更种类都置脏（重建成本低，保守策略保证新鲜）
    }

    /// <summary>合并两批增量：任一为空（整章级替换）→ 结果为空（仅校验）；否则按序拼接。</summary>
    private static IReadOnlyList<OffsetDelta> MergeDeltas(IReadOnlyList<OffsetDelta> old, IReadOnlyList<OffsetDelta> added)
        => old.Count == 0 || added.Count == 0 ? Array.Empty<OffsetDelta>() : old.Concat(added).ToArray();

    /// <summary>防抖到期：快照并清空待扫集合，后台逐章重扫（异常吞掉写日志，不阻断后续章节）。</summary>
    private void OnDebounceElapsed(object? state)
    {
        if (_disposed)
        {
            return;
        }
        var snapshot = new List<(int ChapterId, IReadOnlyList<OffsetDelta> Deltas)>();
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var deltas))
            {
                snapshot.Add((key, deltas));
            }
        }
        if (snapshot.Count == 0)
        {
            return;
        }

        // 后台执行（>50ms 规则，Architecture/00 §8）；逐章异常互不影响
        _ = Task.Run(async () =>
        {
            foreach (var (chapterId, deltas) in snapshot)
            {
                try
                {
                    await RescanChapterAsync(chapterId, deltas, CancellationToken.None);
                }
                catch (MojingException ex)
                {
                    _log.Warn("MentionScan", $"章节 #{chapterId} 重扫失败：{ex.UserMessage}", ex);
                }
                catch (Exception ex)
                {
                    _log.Error("MentionScan", $"章节 #{chapterId} 重扫异常", ex);
                }
            }
        });
    }

    // ============ 模式集重建 ============

    /// <summary>
    /// 惰性重建模式集（脏标记时执行）：正名 + 别名合并入集；≥2 字过滤在 MentionMatcher 内强制（AD-025）。
    /// </summary>
    private async Task EnsureMatcherAsync(ProjectDatabase db)
    {
        if (!_needsRebuild)
        {
            return;
        }
        _needsRebuild = false; // 先清标记（并发重复重建无害，数据同源）

        var names = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Name)>("SELECT id, name FROM Entry"));
        var aliases = await db.ReadAsync(conn => conn.QueryAsync<(long EntryId, string AliasText)>(
            "SELECT entry_id, alias_text FROM EntryAlias"));
        var patterns = names.Select(n => ((int)n.Id, n.Name))
            .Concat(aliases.Select(a => ((int)a.EntryId, a.AliasText)))
            .ToList();
        _matcher.Rebuild(patterns); // 同文本多词条模式全保留（同名候选各生成一条，Modules/04 §9.2）
    }

    // ============ 单章重扫（核心）============

    /// <inheritdoc />
    public async Task RescanChapterAsync(int chapterId, IReadOnlyList<OffsetDelta>? deltas, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await ScanChapterCoreAsync(db, chapterId, deltas ?? Array.Empty<OffsetDelta>());
    }

    /// <summary>
    /// 单章扫描核心：读章与既有提及 → 匹配 → 单事务（候选全删 → Confirmed 平移校验/降级 → 插入新候选）→ 广播。
    /// </summary>
    private async Task ScanChapterCoreAsync(ProjectDatabase db, int chapterId, IReadOnlyList<OffsetDelta> deltas)
    {
        // ---- ① 读章与既有提及（读连接；回收站章跳过重扫）----
        var chapter = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<(string Title, string BodyText, string? DeletedAt)?>(
            "SELECT title, body_text, deleted_at FROM Chapter WHERE id = @chapterId", new { chapterId }));
        if (chapter is null || chapter.Value.DeletedAt is not null)
        {
            return; // 章不存在或已回收：跳过（删除章时 Mention 已级联清除）
        }
        var body = chapter.Value.BodyText;

        await EnsureMatcherAsync(db); // 模式集脏标记时重建

        // 既有 Confirmed（平移校验对象）与 Ignored（平移 + 按 (entry_id, matched_text) 抑制重建）
        var confirmed = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long EntryId, long StartOffset, long EndOffset, string MatchedText)>(
            "SELECT id, entry_id, start_offset, end_offset, matched_text FROM Mention " +
            "WHERE chapter_id = @chapterId AND status = 'Confirmed'", new { chapterId }))).ToList();
        var ignoredRows = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long EntryId, long StartOffset, long EndOffset, string MatchedText)>(
            "SELECT id, entry_id, start_offset, end_offset, matched_text FROM Mention " +
            "WHERE chapter_id = @chapterId AND status = 'Ignored'", new { chapterId }))).ToList();
        var ignored = ignoredRows.Select(i => (EntryId: (int)i.EntryId, i.MatchedText)).ToHashSet();

        // ---- ② Confirmed 平移 + 校验（AD-007 口径；不符降级 Candidate）----
        var keptConfirmed = new List<(long Id, int Start, int End)>();
        var downgraded = new List<(long Id, int Start, int End)>();
        foreach (var row in confirmed)
        {
            // 增量平移：编辑点 P ≤ start 时起点随之移动；P < end 时终点随之移动（P==start 边界交由文本校验裁决）
            var newStart = (int)row.StartOffset;
            var newEnd = (int)row.EndOffset;
            foreach (var d in deltas)
            {
                if (d.Position <= newStart)
                {
                    newStart += d.Delta;
                }
                if (d.Position < newEnd)
                {
                    newEnd += d.Delta;
                }
            }
            // 文本校验：越界或切片不符 → 降级 Candidate（Modules/04 重扫策略；平移仅在确证无误后生效）
            var valid = newStart >= 0 && newEnd > newStart && newEnd <= body.Length
                        && body[newStart..newEnd] == row.MatchedText;
            if (valid)
            {
                keptConfirmed.Add((row.Id, newStart, newEnd));
            }
            else
            {
                downgraded.Add((row.Id, newStart, newEnd));
            }
        }

        // ---- ③ 匹配 + 候选装配（Ignored 按 (entry_id, matched_text) 抑制；与既有位置去重防同址重复）----
        var hits = _matcher.MatchAll(body); // 已消解重叠（左端点优先+最长优先，Modules/04 口径）
        var occupiedByEntry = keptConfirmed.ToDictionary(c => c.Id, c => (c.Start, c.End)); // Confirmed 占位（同址不再生成候选）
        var newCandidates = new List<(int EntryId, int Start, int End, string MatchedText)>();
        foreach (var hit in hits)
        {
            if (ignored.Contains((hit.EntryId, hit.MatchedText)))
            {
                continue; // 用户已忽略该词条此文本的命中：不再提示（M0 重扫策略）
            }
            if (occupiedByEntry.Values.Any(p => p.Start == hit.Start && p.End == hit.End))
            {
                continue; // 同址已被 Confirmed 占据：不生成重复候选
            }
            if (downgraded.Any(dg => dg.Start == hit.Start && dg.End == hit.End))
            {
                continue; // 降级行与命中同址：保留降级行即可（避免同址双候选）
            }
            newCandidates.Add((hit.EntryId, hit.Start, hit.End, hit.MatchedText));
        }

        // ---- ③' Ignored 行平移（保持偏移随正文演进；不做文本校验——已忽略的命中不再承担定位语义）----
        var shiftedIgnored = new List<(long Id, int Start, int End)>();
        foreach (var row in ignoredRows)
        {
            var newStart = (int)row.StartOffset;
            var newEnd = (int)row.EndOffset;
            foreach (var d in deltas)
            {
                if (d.Position <= newStart)
                {
                    newStart += d.Delta;
                }
                if (d.Position < newEnd)
                {
                    newEnd += d.Delta;
                }
            }
            // 平移结果仍需合法（不越界/不倒序），否则保留原偏移（防 R11 误报越界）
            if (newStart >= 0 && newEnd > newStart && newEnd <= body.Length)
            {
                shiftedIgnored.Add((row.Id, newStart, newEnd));
            }
        }

        // ---- ④ 单事务写：候选全删重建 + Confirmed/Ignored 平移/降级 + 新候选插入 ----
        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 重扫批量写单事务（Architecture/05 §10）
            try
            {
                // 4a. 该章候选全删重建（M0 §3 整章重建策略；Confirmed/Ignored 不受影响）
                await conn.ExecuteAsync(
                    "DELETE FROM Mention WHERE chapter_id = @chapterId AND status = 'Candidate'", new { chapterId }, tx);

                // 4b. Confirmed 平移生效 / 校验失败降级
                foreach (var (id, start, end) in keptConfirmed)
                {
                    await conn.ExecuteAsync(
                        "UPDATE Mention SET start_offset = @start, end_offset = @end WHERE id = @id",
                        new { start, end, id }, tx);
                }
                foreach (var (id, start, end) in downgraded)
                {
                    // 降级保留平移后偏移（正文已变，重扫命中负责纠偏；status 降级交人工复核）
                    await conn.ExecuteAsync(
                        "UPDATE Mention SET start_offset = @start, end_offset = @end, status = 'Candidate' WHERE id = @id",
                        new { start, end, id }, tx);
                }

                // 4c'. Ignored 行平移生效（偏移非法时不动，见上方合法性过滤）
                foreach (var (id, start, end) in shiftedIgnored)
                {
                    await conn.ExecuteAsync(
                        "UPDATE Mention SET start_offset = @start, end_offset = @end WHERE id = @id",
                        new { start, end, id }, tx);
                }

                // 4d. 新候选插入（同名词条各一条，禁止自动消歧/自动建关系——只写 Mention 表）
                foreach (var c in newCandidates)
                {
                    await conn.ExecuteAsync(
                        "INSERT INTO Mention (chapter_id, entry_id, start_offset, end_offset, matched_text, status, created_at) " +
                        "VALUES (@chapterId, @entryId, @start, @end, @matchedText, 'Candidate', @nowIso)",
                        new { chapterId, entryId = c.EntryId, start = c.Start, end = c.End, matchedText = c.MatchedText, nowIso = ChapterRepository.UtcNowIso() }, tx);
                }

                tx.Commit(); // 候选重建原子提交
            }
            catch (Exception ex)
            {
                throw new MojingException(ErrorCode.ConcurrencyConflict, $"章节 #{chapterId} 提及重扫写入失败，数据未修改。", ex);
            }
        });

        // ---- ⑤ 完成后广播（Architecture/04 §4 消息登记表）----
        var candidateCount = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Mention WHERE chapter_id = @chapterId AND status = 'Candidate'", new { chapterId }));
        WeakReferenceMessenger.Default.Send(new MentionScanCompletedMessage(chapterId, (int)candidateCount));
    }

    // ============ 全书重扫 ============

    /// <inheritdoc />
    /// <remarks>逐章顺序扫描（写侧经 ProjectDatabase 串行化天然串行）；每章完成后广播 + 进度上报。</remarks>
    public async Task RescanAllAsync(IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var db = RequireOpenProject();

        // 卷章序列出全部未回收章（与列表页同序：卷序 → 章序 → id）
        var chapters = await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title)>(
            "SELECT id, title FROM Chapter WHERE deleted_at IS NULL " +
            "ORDER BY volume_id IS NULL, volume_id, sort_order, id"));
        var list = chapters.ToList();
        var total = list.Count;

        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested(); // 可取消（检查中心/手动入口的取消语义）
            await ScanChapterCoreAsync(db, (int)list[i].Id, Array.Empty<OffsetDelta>()); // 全书重扫无增量信息：仅校验平移
            progress?.Report(new ScanProgress(i + 1, total, list[i].Title, 0)); // 候选数随 MentionScanCompletedMessage 携带
        }
    }

    // ============ 确认 / 忽略 / 手动关联 ============

    /// <inheritdoc />
    public Task ConfirmAsync(long mentionId, CancellationToken ct) => SetStatusAsync(mentionId, MentionStatus.Confirmed);

    /// <inheritdoc />
    public Task IgnoreAsync(long mentionId, CancellationToken ct) => SetStatusAsync(mentionId, MentionStatus.Ignored);

    /// <summary>设置提及状态（人工动作唯一写路径；不存在抛 InvalidArgument）。</summary>
    private async Task SetStatusAsync(long mentionId, MentionStatus status)
    {
        var db = RequireOpenProject();
        var affected = await db.WriteAsync(conn => conn.ExecuteAsync(
            "UPDATE Mention SET status = @status WHERE id = @mentionId",
            new { status = status.ToString(), mentionId }));
        if (affected == 0)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"提及 #{mentionId} 不存在，可能已被重扫清理。");
        }
    }

    /// <inheritdoc />
    /// <remarks>[[ ]] 显式关联入口（Modules/04 §7.3）：写入 Confirmed 提及；正文切片与 matched_text 不符拒绝。</remarks>
    public async Task CreateManualMentionAsync(int chapterId, int entryId, int start, int end, string matchedText, CancellationToken ct)
    {
        var db = RequireOpenProject();
        if (start < 0 || end < start)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"提及偏移非法：[{start},{end}]，起点须 ≥0 且终点 ≥起点。");
        }

        var body = await db.ReadAsync(conn => conn.ExecuteScalarAsync<string?>(
            "SELECT body_text FROM Chapter WHERE id = @chapterId AND deleted_at IS NULL", new { chapterId }));
        if (body is null)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, $"章节 #{chapterId} 不存在或已移入回收站。");
        }
        if (end > body.Length)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"提及区间越界：终点 {end} 超出正文长度 {body.Length}。");
        }

        var text = body[start..end]; // 以正文切片为准（matched_text 仅为用户可见快照，不一致时拒绝）
        if (!string.IsNullOrEmpty(matchedText) && matchedText != text)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "标记文本与正文区间内容不一致，请重新选择。");
        }

        var entryExists = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Entry WHERE id = @entryId", new { entryId }));
        if (entryExists == 0)
        {
            throw new MojingException(ErrorCode.EntryNotFound, $"词条 #{entryId} 不存在，可能已被删除。");
        }

        await db.WriteAsync(async conn =>
        {
            await using var tx = ProjectDatabase.BeginImmediate(conn); // 手动提及插入单事务
            await conn.ExecuteAsync(
                "INSERT INTO Mention (chapter_id, entry_id, start_offset, end_offset, matched_text, status, created_at) " +
                "VALUES (@chapterId, @entryId, @start, @end, @text, 'Confirmed', @nowIso)",
                new { chapterId, entryId, start, end, text, nowIso = ChapterRepository.UtcNowIso() }, tx);
            tx.Commit();
        });

        var candidateCount = await db.ReadAsync(conn => conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Mention WHERE chapter_id = @chapterId AND status = 'Candidate'", new { chapterId }));
        WeakReferenceMessenger.Default.Send(new MentionScanCompletedMessage(chapterId, (int)candidateCount)); // UI 计数联动
    }

    // ============ 读取 ============

    /// <inheritdoc />
    public async Task<IReadOnlyList<MentionDto>> GetChapterMentionsAsync(int chapterId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        // start_offset 升序（编辑器候选可视化/定位顺序）；全状态返回，UI 按徽标呈现（章内查询不取正文，上下文为空）
        var rows = await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string ChapterTitle,
            long StartOffset, long EndOffset, string MatchedText, string Status, string CreatedAt)>(
            """
            SELECT m.id, m.chapter_id, c.title AS ChapterTitle, m.start_offset, m.end_offset, m.matched_text, m.status, m.created_at
            FROM Mention m JOIN Chapter c ON c.id = m.chapter_id
            WHERE m.chapter_id = @chapterId
            ORDER BY m.start_offset, m.id
            """,
            new { chapterId }));
        return rows.Select(r => new MentionDto(r.Id, (int)r.ChapterId, r.ChapterTitle, (int)r.StartOffset,
            (int)r.EndOffset, r.MatchedText, ParseStatus(r.Status), string.Empty, string.Empty,
            ChapterRepository.ParseUtc(r.CreatedAt))).ToList();
    }

    /// <inheritdoc />
    /// <remarks>出场口径（Modules/04 §8.1）：Ignored 永不出现；includeCandidates=false 仅 Confirmed；
    /// 卷章序排序；上下文片段 ±30 字、空白压缩（展示用非定位依据）。</remarks>
    public async Task<IReadOnlyList<MentionDto>> GetEntryMentionsAsync(int entryId, bool includeCandidates, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var statusFilter = includeCandidates ? "m.status <> 'Ignored'" : "m.status = 'Confirmed'";
        var rows = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long ChapterId, string ChapterTitle,
            long StartOffset, long EndOffset, string MatchedText, string Status, string CreatedAt)>(
            $"""
            SELECT m.id, m.chapter_id, c.title AS ChapterTitle, m.start_offset, m.end_offset, m.matched_text, m.status, m.created_at
            FROM Mention m JOIN Chapter c ON c.id = m.chapter_id
            WHERE m.entry_id = @entryId AND {statusFilter}
            ORDER BY c.volume_id IS NULL, c.volume_id, c.sort_order, c.id, m.start_offset, m.id
            """,
            new { entryId }))).ToList();

        if (rows.Count == 0)
        {
            return Array.Empty<MentionDto>();
        }

        // 按涉及章节批量取正文构建上下文片段（避免逐行取正文放大 IO）
        var chapterIds = rows.Select(r => r.ChapterId).Distinct().ToList();
        var bodies = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string BodyText)>(
            "SELECT id, body_text FROM Chapter WHERE id IN @chapterIds", new { chapterIds })))
            .ToDictionary(b => b.Id, b => b.BodyText);

        return rows.Select(r =>
        {
            var body = bodies.TryGetValue(r.ChapterId, out var b) ? b : string.Empty;
            var start = Math.Clamp((int)r.StartOffset, 0, body.Length); // 越界防御（R11 兜底之外的展示层保护）
            var end = Math.Min((int)r.EndOffset, body.Length);
            return new MentionDto(r.Id, (int)r.ChapterId, r.ChapterTitle, (int)r.StartOffset, (int)r.EndOffset,
                r.MatchedText, ParseStatus(r.Status),
                BuildContext(body, start, end, before: true),
                BuildContext(body, start, end, before: false),
                ChapterRepository.ParseUtc(r.CreatedAt));
        }).ToList();
    }

    /// <summary>构建命中上下文片段：命中前后各 30 字，越界截断、空白压缩为单空格（Modules/04 §8.1）。</summary>
    private static string BuildContext(string body, int start, int end, bool before)
    {
        string core;
        if (before)
        {
            var from = Math.Max(0, start - AppearanceContextRadius);
            core = body[from..start];
            return CompressWhitespace(core); // 前文（越界自然从 0 截断）
        }
        var to = Math.Min(body.Length, end + AppearanceContextRadius);
        core = body[end..to];
        return CompressWhitespace(core); // 后文
    }

    /// <summary>空白压缩：连续空白折叠为单个空格并去首尾（中文正文常见换行/缩进清理）。</summary>
    private static string CompressWhitespace(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' '); // 连续空白折叠为单个空格（首部不输出）
                }
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().TrimEnd(); // 尾部空格去除
    }

    /// <summary>status 文本转枚举（未知值兜底 Candidate，防御损坏数据）。</summary>
    private static MentionStatus ParseStatus(string status)
        => Enum.TryParse<MentionStatus>(status, ignoreCase: false, out var s) ? s : MentionStatus.Candidate;

    /// <summary>未打开项目时的统一前置校验（与 PreferenceService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，无法执行提及扫描。");
}
