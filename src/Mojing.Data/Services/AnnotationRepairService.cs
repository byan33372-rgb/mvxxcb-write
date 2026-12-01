using Dapper;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;
using Mojing.Data.Repositories; // ChapterRepository.UtcNowIso（ISO-8601 UTC 时间戳统一出处）

namespace Mojing.Data.Services;

/// <summary>
/// 批注五级锚点修复服务（IAnnotationRepairService 实现，Modules/02 §3 + AD-038/056）。
/// 职责：重开失配批注的五级候选收集（①原位 1.0 → ②选区精确 0.9/0.85 → ③上下文 0.7/0.6 →
/// ④文本指纹 0.6/0.5 → ⑤模糊 Dice 0.5/0.4）与人工确认后的偏移回写/失效标记。
/// 红线：候选收集纯计算绝不写库；BindAsync 仅在用户确认后由 VM 调用；⑤级永不自动绑定（AD-056）。
/// </summary>
public sealed class AnnotationRepairService : IAnnotationRepairService
{
    /// <summary>③ 级上下文取样长度 K = min(20, 可用长度)（任务指令口径；Modules/02 §3）。</summary>
    private const int ContextK = 20;

    /// <summary>④ 级指纹取样长度：选区前后各 10 字（任务指令口径，拼串全文查找）。</summary>
    private const int FingerprintN = 10;

    /// <summary>⑤ 级长度容差：窗口长度 ∈ 选区长度 × [0.7, 1.3]（±30%）。</summary>
    private const double FuzzyLengthTolerance = 0.3;

    /// <summary>⑤ 级 Dice 相似度阈值（≥0.6 才列候选）。</summary>
    private const double FuzzyDiceThreshold = 0.6;

    /// <summary>⑤ 级候选上限（辅助提示防爆量；非重叠贪心取样）。</summary>
    private const int MaxFuzzyCandidates = 20;

    /// <summary>③ 级间隙上限系数：pos_a − pos_b ≤ 原选区长度 × 1.5 + 10（Modules/02 §3）。</summary>
    private const double ContextGapFactor = 1.5;

    /// <summary>③ 级间隙上限基数（同上）。</summary>
    private const int ContextGapBase = 10;

    // ---- 置信度常量（AD-038/056 数值契约，唯一出处）----
    private const double ConfOriginal = 1.0;        // ① 原位命中
    private const double ConfExactUnique = 0.9;     // ② 唯一精确命中
    private const double ConfExactMulti = 0.85;     // ② 多处精确命中
    private const double ConfContextBoth = 0.7;     // ③ 双侧上下文命中
    private const double ConfContextSingle = 0.6;   // ③ 单侧上下文命中（降 0.1）
    private const double ConfFingerprintUnique = 0.6; // ④ 唯一指纹命中
    private const double ConfFingerprintMulti = 0.5;  // ④ 多处指纹命中
    private const double ConfFuzzyUnique = 0.5;     // ⑤ 唯一模糊命中
    private const double ConfFuzzyMulti = 0.4;      // ⑤ 多处模糊命中

    private readonly IProjectDbProvider _provider;   // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;    // 修复/失效动作审计（摘要不含批注内容）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="opLog">操作日志服务。</param>
    public AnnotationRepairService(IProjectDbProvider provider, IOperationLogService opLog)
    {
        _provider = provider;
        _opLog = opLog;
    }

    /// <summary>未打开项目时的统一前置校验（与 MaterialService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>批注 + 所在章正文的联查行（候选收集与回写共用）。</summary>
    private sealed record RepairRow(
        long Id, long ChapterId, long StartOffset, long EndOffset,
        string SelectedText, string ContextBefore, string ContextAfter,
        string BodyText, string? DeletedAt);

    /// <summary>联查批注全列与所在章正文（回收站章禁止修复，与编辑口径一致）。</summary>
    private async Task<RepairRow> LoadAsync(ProjectDatabase db, int annotationId, CancellationToken ct)
    {
        var row = await db.ReadAsync(conn => conn.QuerySingleOrDefaultAsync<RepairRow>(
            "SELECT a.id AS Id, a.chapter_id AS ChapterId, a.start_offset AS StartOffset, a.end_offset AS EndOffset, " +
            "a.selected_text AS SelectedText, a.context_before AS ContextBefore, a.context_after AS ContextAfter, " +
            "c.body_text AS BodyText, c.deleted_at AS DeletedAt " +
            "FROM Annotation a JOIN Chapter c ON c.id = a.chapter_id WHERE a.id = @annotationId",
            new { annotationId }));
        if (row is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"批注 #{annotationId} 不存在，可能已被删除。");
        }

        if (row.DeletedAt is not null)
        {
            throw new MojingException(ErrorCode.ChapterNotFound, "该批注所在章节已移入回收站，恢复后才能修复锚点。");
        }

        return row;
    }

    // ============ 五级候选收集（纯计算，绝不写库）============

    /// <summary>
    /// 五级修复候选收集：① 原位直接有效即唯一候选 1.0 返回；② 唯一命中即终止；
    /// ②③④ 候选合并收集；⑤ 仅当 ②③④ 均无候选时执行（Modules/02 §3 实现约束）。
    /// </summary>
    public async Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(int annotationId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var row = await LoadAsync(db, annotationId, ct);
        var body = row.BodyText;
        var originalStart = (int)row.StartOffset;
        var selectedText = row.SelectedText ?? string.Empty;

        // ---- ① 原始位置：偏移合法 + 端点不跨代理对 + 选区文本一致（且选区非空）→ 唯一候选 1.0 ----
        if (IsRangeValid(body, originalStart, (int)row.EndOffset) && selectedText.Length > 0 &&
            EqualsAt(body, originalStart, selectedText))
        {
            return new[] { new RepairCandidate(originalStart, (int)row.EndOffset, ConfOriginal,
                RepairCandidateSource.OriginalPosition, BuildPreview(body, originalStart, (int)row.EndOffset)) };
        }

        var candidates = new List<RepairCandidate>();

        // ---- ② SelectedText 精确匹配（Ordinal 全文查找，跳过落代理对中间的命中）----
        var exactHits = selectedText.Length > 0 ? FindAll(body, selectedText) : new List<int>();
        if (exactHits.Count == 1)
        {
            // 唯一命中：高置信候选即终止（Modules/02 §3），不再跑 ③④⑤
            var p = exactHits[0];
            return new[] { new RepairCandidate(p, p + selectedText.Length, ConfExactUnique,
                RepairCandidateSource.ExactMatch, BuildPreview(body, p, p + selectedText.Length)) };
        }

        foreach (var p in exactHits)
        {
            candidates.Add(new RepairCandidate(p, p + selectedText.Length, ConfExactMulti,
                RepairCandidateSource.ExactMatch, BuildPreview(body, p, p + selectedText.Length)));
        }

        // ---- ③ 前后文上下文匹配（K=min(20,可用长度)；双侧 0.7 / 单侧 0.6；间隙约束）----
        CollectContextCandidates(body, row, selectedText, candidates);

        // ---- ④ 文本指纹：选区前后各 10 字拼串全文查找，接缝即候选（唯一 0.6 / 多处 0.5）----
        CollectFingerprintCandidates(body, row, candidates);

        // ---- ⑤ 模糊匹配辅助：仅当 ②③④ 均无候选时执行；本级永不自动绑定（AD-056）----
        if (candidates.Count == 0)
        {
            CollectFuzzyCandidates(body, selectedText, originalStart, candidates);
        }

        // 统一排序：置信度降序 → 同级距原始位置升序 → 起点升序（面板展示顺序）
        return candidates
            .OrderByDescending(c => c.Confidence)
            .ThenBy(c => Math.Abs(c.StartOffset - originalStart))
            .ThenBy(c => c.StartOffset)
            .ToList();
    }

    /// <summary>②级全文查找：Ordinal 精确匹配全部出现位置，跳过起点落在代理对中间的命中（AD-007 端点红线）。</summary>
    private static List<int> FindAll(string body, string text)
    {
        var result = new List<int>();
        var start = 0;
        while (start <= body.Length - text.Length)
        {
            var found = body.IndexOf(text, start, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            if (!SplitsSurrogatePair(body, found)) // 命中起点不得在代理对中间
            {
                result.Add(found);
            }

            start = found + Math.Max(text.Length, 1); // 下一命中起点（重叠跳过）
        }

        return result;
    }

    /// <summary>
    /// ③ 级：context_before 尾 K 字 + context_after 头 K 字联合定位（Modules/02 §3）。
    /// 双侧：pos_b=before 尾串末位、pos_a=after 首串起始，间隙 0 ≤ pos_a−pos_b ≤ 选区长×1.5+10 → 候选 [pos_b, pos_a)；
    /// 单侧（章首/章尾/快照为空）：退化为单侧定位 → 候选空选区，置信度降 0.1。
    /// </summary>
    private static void CollectContextCandidates(
        string body, RepairRow row, string selectedText, List<RepairCandidate> candidates)
    {
        var before = row.ContextBefore ?? string.Empty;
        var after = row.ContextAfter ?? string.Empty;
        var kBefore = Math.Min(ContextK, before.Length); // K=min(20, 可用长度)
        var kAfter = Math.Min(ContextK, after.Length);
        var beforeTail = kBefore > 0 ? before[^kBefore..] : string.Empty; // 前文尾 K 字
        var afterHead = kAfter > 0 ? after[..kAfter] : string.Empty;      // 后文头 K 字
        var maxGap = (int)(selectedText.Length * ContextGapFactor) + ContextGapBase; // 间隙上限

        if (beforeTail.Length > 0 && afterHead.Length > 0)
        {
            // 双侧联合：pos_b = before 尾串"末位"（命中起点 + K），pos_a = after 首串起始（Modules/02 §3）
            foreach (var hit in FindAllPrefixPositions(body, beforeTail))
            {
                var posB = hit + beforeTail.Length; // 尾串末位 = 命中起点 + 尾串长度
                var pa = FindFirstOccurrenceFrom(body, afterHead, posB); // 首个 ≥pos_b 的 after 命中
                if (pa is int paValue && paValue - posB <= maxGap)
                {
                    candidates.Add(new RepairCandidate(posB, paValue, ConfContextBoth,
                        RepairCandidateSource.ContextMatch, BuildPreview(body, posB, paValue)));
                }
            }
        }
        else if (beforeTail.Length > 0)
        {
            // 仅前文可用（后文空 = 选区贴章尾或快照缺失）：单侧定位空选区于尾串末位
            foreach (var hit in FindAllPrefixPositions(body, beforeTail))
            {
                var posB = hit + beforeTail.Length; // 尾串末位
                candidates.Add(new RepairCandidate(posB, posB, ConfContextSingle,
                    RepairCandidateSource.ContextMatch, BuildPreview(body, posB, posB)));
            }
        }
        else if (afterHead.Length > 0)
        {
            // 仅后文可用（前文空 = 选区贴章首或快照缺失）：单侧定位空选区
            foreach (var pa in FindAllPrefixPositions(body, afterHead))
            {
                candidates.Add(new RepairCandidate(pa, pa, ConfContextSingle,
                    RepairCandidateSource.ContextMatch, BuildPreview(body, pa, pa)));
            }
        }
    }

    /// <summary>子串全部出现位置（与 FindAll 同规则，供上下文串复用；参数化语义 = Ordinal 精确）。</summary>
    private static List<int> FindAllPrefixPositions(string body, string text) => FindAll(body, text);

    /// <summary>自 from 起首个出现位置（无则 null；跳过落代理对中间的命中）。</summary>
    private static int? FindFirstOccurrenceFrom(string body, string text, int from)
    {
        var start = Math.Max(0, from);
        while (start <= body.Length - text.Length)
        {
            var found = body.IndexOf(text, start, StringComparison.Ordinal);
            if (found < 0)
            {
                return null;
            }

            if (!SplitsSurrogatePair(body, found))
            {
                return found;
            }

            start = found + 1; // 落代理对中间：前进一位重找
        }

        return null;
    }

    /// <summary>
    /// ④ 级：选区前后各 min(10, 可用) 字拼成指纹串全文查找，命中位置 + 前缀长 = 接缝，候选为空选区 [接缝, 接缝)
    /// （选区本体可能已被改写）。唯一 0.6 / 多处 0.5；任一侧不足 10 字（含缺失）降 0.1。
    /// </summary>
    private static void CollectFingerprintCandidates(string body, RepairRow row, List<RepairCandidate> candidates)
    {
        var before = row.ContextBefore ?? string.Empty;
        var after = row.ContextAfter ?? string.Empty;
        var nBefore = Math.Min(FingerprintN, before.Length); // 前指纹长（不足按可用）
        var nAfter = Math.Min(FingerprintN, after.Length);
        var prefix = nBefore > 0 ? before[^nBefore..] : string.Empty;
        var suffix = nAfter > 0 ? after[..nAfter] : string.Empty;
        if (prefix.Length == 0 && suffix.Length == 0)
        {
            return; // 两侧均无快照：本级无候选
        }

        var fingerprint = prefix + suffix; // 拼串指纹（任务指令口径：前后各 10 字拼串全文找）
        var hits = FindAll(body, fingerprint);
        if (hits.Count == 0)
        {
            return;
        }

        // 唯一 0.6 / 多处 0.5；任一侧不足 10 字（按可用取值）降 0.1（Modules/02 §3 ④级取值规则）
        var baseConfidence = hits.Count == 1 ? ConfFingerprintUnique : ConfFingerprintMulti;
        var confidence = prefix.Length < FingerprintN || suffix.Length < FingerprintN
            ? baseConfidence - 0.1
            : baseConfidence;

        foreach (var pos in hits)
        {
            var seam = pos + prefix.Length; // 接缝 = 指纹命中起点 + 前指纹长
            if (!SplitsSurrogatePair(body, seam)) // 接缝不得落在代理对中间
            {
                candidates.Add(new RepairCandidate(seam, seam, confidence,
                    RepairCandidateSource.Fingerprint, BuildPreview(body, seam, seam)));
            }
        }
    }

    /// <summary>
    /// ⑤ 级：selected_text 提取 2-gram 多重集，正文按长度容差 ±30% 的滑窗做 Dice 相似度（≥0.6 才列候选）。
    /// 增量滑窗维护交集计数（O(N×窗长档数)）；候选按得分降序贪心取非重叠位置，上限 20 条；
    /// 唯一 0.5 / 多处 0.4；本级永不自动绑定（AD-056）。
    /// </summary>
    private static void CollectFuzzyCandidates(
        string body, string selectedText, int originalStart, List<RepairCandidate> candidates)
    {
        if (selectedText.Length < 2 || body.Length < 2)
        {
            return; // 单字选区无 2-gram 语义，本级跳过
        }

        var seed = BuildBigramCounts(selectedText); // 选区 2-gram 多重集
        int seedTokens = selectedText.Length - 1;   // |A| = 长度−1

        // 长度容差 ±30%：窗口长度 ∈ [⌈len×0.7⌉, ⌈len×1.3⌉]，至少 2（有 2-gram 语义）
        var minLen = Math.Max(2, (int)Math.Ceiling(selectedText.Length * (1 - FuzzyLengthTolerance)));
        var maxLen = (int)Math.Ceiling(selectedText.Length * (1 + FuzzyLengthTolerance));
        maxLen = Math.Min(maxLen, body.Length);

        var scored = new List<(int Pos, int Len, double Dice)>();
        for (var len = minLen; len <= maxLen; len++)
        {
            var window = BuildBigramCounts(body, 0, len); // 首窗多重集
            int windowTokens = len - 1;                   // |B| = 窗长−1
            int inter = IntersectTokens(window, seed);    // 交集 token 数（多重集 min）
            if (windowTokens > 0 && Dice(inter, seedTokens, windowTokens) >= FuzzyDiceThreshold)
            {
                scored.Add((0, len, Dice(inter, seedTokens, windowTokens)));
            }

            // 增量滑窗：右移一位 = 去掉头 bigram、加入尾 bigram（O(1) 维护交集）
            for (var pos = 1; pos + len <= body.Length; pos++)
            {
                RemoveBigram(window, body[pos - 1], body[pos], seed, ref inter);     // 移出窗口头
                AddBigram(window, body[pos + len - 2], body[pos + len - 1], seed, ref inter); // 移入窗口尾
                if (windowTokens > 0 && Dice(inter, seedTokens, windowTokens) >= FuzzyDiceThreshold)
                {
                    scored.Add((pos, len, Dice(inter, seedTokens, windowTokens)));
                }
            }
        }

        if (scored.Count == 0)
        {
            return; // 全文无相似窗口：本级无候选
        }

        // 贪心非重叠取样：得分降序 → 距原位升序；重叠窗口只保留最优，防爆量
        var picked = new List<(int Pos, int Len, double Dice)>();
        foreach (var s in scored.OrderByDescending(s => s.Dice)
                                .ThenBy(s => Math.Abs(s.Pos - originalStart))
                                .ThenBy(s => s.Pos))
        {
            if (picked.Count >= MaxFuzzyCandidates)
            {
                break;
            }

            if (picked.All(p => s.Pos + p.Len <= p.Pos || p.Pos + p.Len <= s.Pos))
            {
                picked.Add(s); // 与已选候选零重叠才纳入（区间相交判定：半开区间 [pos,pos+len)）
            }
        }

        var confidence = picked.Count == 1 ? ConfFuzzyUnique : ConfFuzzyMulti;
        foreach (var p in picked)
        {
            candidates.Add(new RepairCandidate(p.Pos, p.Pos + p.Len, confidence,
                RepairCandidateSource.Fuzzy, BuildPreview(body, p.Pos, p.Pos + p.Len)));
        }
    }

    /// <summary>Dice 系数 = 2×交集 / (|A|+|B|)；任一侧为 0 时恒 0（避免除零）。</summary>
    private static double Dice(int inter, int tokensA, int tokensB)
        => tokensA + tokensB == 0 ? 0 : 2.0 * inter / (tokensA + tokensB);

    /// <summary>取 text 全文 2-gram 多重集（相邻两 char 组成键，int 键 = 高位前字 + 低位后字）。</summary>
    private static Dictionary<int, int> BuildBigramCounts(string text)
        => BuildBigramCounts(text, 0, text.Length);

    /// <summary>取 text[from, from+len) 的 2-gram 多重集（滑窗增量维护的基础结构）。</summary>
    private static Dictionary<int, int> BuildBigramCounts(string text, int from, int len)
    {
        var map = new Dictionary<int, int>(len);
        for (var i = from; i + 1 < from + len; i++)
        {
            var key = BigramKey(text[i], text[i + 1]);
            map[key] = map.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        return map;
    }

    /// <summary>两个 char 组成 2-gram 键（(a&lt;&lt;16)|b，char 均 16 位无损）。</summary>
    private static int BigramKey(char a, char b) => (a << 16) | b;

    /// <summary>多重集交集 token 数：Σ min(countWindow, countSeed)（滑窗交集增量的重算基线）。</summary>
    private static int IntersectTokens(Dictionary<int, int> window, Dictionary<int, int> seed)
    {
        var sum = 0;
        foreach (var (key, count) in window)
        {
            if (seed.TryGetValue(key, out var seedCount))
            {
                sum += Math.Min(count, seedCount);
            }
        }

        return sum;
    }

    /// <summary>滑窗右移：移出头 bigram（交集计数同步增量更新，O(1)）。</summary>
    private static void RemoveBigram(
        Dictionary<int, int> window, char a, char b, Dictionary<int, int> seed, ref int inter)
    {
        var key = BigramKey(a, b);
        var oldCount = window[key];          // 窗内该 bigram 旧计数（必 ≥1）
        var newInter = inter;                // 交集增量：min 变化量
        if (seed.TryGetValue(key, out var seedCount))
        {
            newInter += Math.Min(oldCount - 1, seedCount) - Math.Min(oldCount, seedCount);
        }

        if (oldCount == 1)
        {
            window.Remove(key); // 计数归零移除键，保持字典紧凑
        }
        else
        {
            window[key] = oldCount - 1;
        }

        inter = newInter;
    }

    /// <summary>滑窗右移：移入尾 bigram（交集计数同步增量更新，O(1)）。</summary>
    private static void AddBigram(
        Dictionary<int, int> window, char a, char b, Dictionary<int, int> seed, ref int inter)
    {
        var key = BigramKey(a, b);
        var oldCount = window.TryGetValue(key, out var c) ? c : 0;
        if (seed.TryGetValue(key, out var seedCount))
        {
            inter += Math.Min(oldCount + 1, seedCount) - Math.Min(oldCount, seedCount);
        }

        window[key] = oldCount + 1;
    }

    // ============ 偏移合法性工具（AD-007 口径红线）============

    /// <summary>区间合法性：0 ≤ start ≤ end ≤ 正文长度，且两端点不落在代理对中间（M0 §4.3）。</summary>
    private static bool IsRangeValid(string body, int start, int end)
        => start >= 0 && end >= start && end <= body.Length
           && !SplitsSurrogatePair(body, start)
           && !SplitsSurrogatePair(body, end);

    /// <summary>位置 p 是否落在代理对中间（p-1 为高代理且 p 为低代理；p=0/len 恒安全）。</summary>
    private static bool SplitsSurrogatePair(string body, int p)
        => p > 0 && p < body.Length && char.IsHighSurrogate(body[p - 1]) && char.IsLowSurrogate(body[p]);

    /// <summary>从 body[start] 起与 text 定长比较（Ordinal；等长安全由调用方保证）。</summary>
    private static bool EqualsAt(string body, int start, string text)
    {
        if (start + text.Length > body.Length)
        {
            return false;
        }

        return body.AsSpan(start, text.Length).SequenceEqual(text.AsSpan());
    }

    /// <summary>修复面板候选预览：前 30 字 + 【选区】+ 后 30 字（空选区显示"∅"，Modules/02 §4）。</summary>
    private static string BuildPreview(string body, int start, int end)
    {
        start = Math.Max(0, Math.Min(start, body.Length));
        end = Math.Max(start, Math.Min(end, body.Length));
        var selected = end > start ? body[start..end] : "∅"; // ④⑤ 级空选区标识
        var from = Math.Max(0, start - 30);
        var to = Math.Min(body.Length, end + 30);
        var head = body[from..start];
        var tail = body[end..to];
        return (from > 0 ? "…" : string.Empty) + head + "【" + selected + "】" + tail + (to < body.Length ? "…" : string.Empty);
    }

    // ============ 人工确认后的写库（AD-056：仅 VM 确认路径可调）============

    /// <summary>
    /// 绑定候选：写回 start/end、degraded=0、updated_at（单 UPDATE）；
    /// 偏移重新通过合法性校验（含正文长度与代理对端点，Modules/02 §6），非法一律拒绝不写半截。
    /// </summary>
    public async Task BindAsync(int annotationId, int startOffset, int endOffset, CancellationToken ct)
    {
        var db = RequireOpenProject();
        var row = await LoadAsync(db, annotationId, ct);
        if (!IsRangeValid(row.BodyText, startOffset, endOffset))
        {
            // 校验失败即拒绝：修复写库必须整条合法（Modules/02 §6 start/end 重新校验约束）
            throw new MojingException(ErrorCode.InvalidArgument,
                $"绑定偏移非法：[{startOffset},{endOffset}]，须满足 0 ≤ 起点 ≤ 终点 ≤ 正文长度（{row.BodyText.Length}）且端点不拆分代字对。");
        }

        var nowIso = ChapterRepository.UtcNowIso();
        await db.WriteAsync(async conn =>
        {
            var rows = await conn.ExecuteAsync(
                "UPDATE Annotation SET start_offset = @startOffset, end_offset = @endOffset, degraded = 0, updated_at = @nowIso " +
                "WHERE id = @annotationId",
                new { startOffset, endOffset, nowIso, annotationId }); // 偏移回写 + 解除降级（degraded=0）
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"批注 #{annotationId} 不存在，可能已被删除。");
            }
        });

        // 修复动作审计（摘要不含批注内容/正文，Security/02 §5 红线）
        await _opLog.LogAsync(OpCategory.Annotation, "Annotation", annotationId, "Repair",
            $"批注锚点修复绑定 [{startOffset},{endOffset})", ct);
    }

    /// <summary>
    /// 标记失效：degraded=1（正文不再渲染高亮），内容与快照完整保留，随时可重新修复（Modules/02 §4）。
    /// </summary>
    public async Task MarkLostAsync(int annotationId, CancellationToken ct)
    {
        var db = RequireOpenProject();
        await db.WriteAsync(async conn =>
        {
            var nowIso = ChapterRepository.UtcNowIso();
            var rows = await conn.ExecuteAsync(
                "UPDATE Annotation SET degraded = 1, updated_at = @nowIso WHERE id = @annotationId",
                new { nowIso, annotationId }); // 仅置降级标记，其余列原样保留
            if (rows == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"批注 #{annotationId} 不存在，可能已被删除。");
            }
        });

        // 失效动作审计（内容保留语义，摘要不含批注内容）
        await _opLog.LogAsync(OpCategory.Annotation, "Annotation", annotationId, "MarkLost", "批注锚点标记失效（内容保留）", ct);
    }
}
