using Mojing.Core.Dtos;

namespace Mojing.Core.Algorithms;

/// <summary>
/// 正文逐段差异对比算法（Modules/09 §4 运行时对比的算法内核；纯算法零 IO 零数据库，AD-037）。
/// 主要职责：按段落（换行切分）对齐新旧文本，产出未变/新增/删除/修改四类对照段与非空白字数统计。
/// 所属 Mojing.Core；被 Mojing.Data 的 ChapterDocumentService.CompareAsync 调用，亦可独立单测。
/// </summary>
/// <remarks>
/// 算法策略（复杂度与退化边界）：
/// ① 公共前缀/后缀先行裁剪（常见小改动快速路径）；
/// ② 中段做经典 LCS 动态规划对齐（段数规模 ≤2000×2000 内准确配对）；
/// ③ 超出规模上限时退化为"整段删除+整段新增"标记（不再细分，避免 O(N²) 内存/耗时退化，对齐 Modules/09 §4.2 性能边界思路）；
/// ④ 对齐后相邻"删除块+新增块"按行序配对为修改段（Modules/09 §4.1：两侧同段不同文=修改），余量保持纯增/纯删。
/// 统计口径：新增/删除字数均按非空白字符数（AD-007）；净变化 = 新增 − 删除（与 AD-041 口径一致）。
/// </remarks>
public static class TextDiff
{
    /// <summary>LCS 动态规划的中段规模上限（cells）；超过则退化为整段增删标记（防内存/耗时失控）。</summary>
    private const long LcsCellBudget = 4_000_000;

    /// <summary>
    /// 统计文本的非空白字符数（字数权威口径，AD-007；全库字数统计均复用本算法）。
    /// </summary>
    /// <param name="text">输入文本；null 视为空串。</param>
    /// <returns>非空白字符数（UTF-16 code unit 计数，与 char 索引口径一致）。</returns>
    public static int CountNonWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++; // 非空白字符计数（空格/制表/换行等一律不计）
            }
        }
        return count;
    }

    /// <summary>
    /// 逐段对比新旧文本（运行时计算，结果绝不写库，AD-037）。
    /// </summary>
    /// <param name="oldText">旧文本（对比左栏；null 视为空）。</param>
    /// <param name="newText">新文本（对比右栏；null 视为空）。</param>
    /// <returns>对照段列表（相邻同类型段已合并）+ 新增/删除字数、修改段数、净变化统计。</returns>
    public static VersionDiffDto Compare(string? oldText, string? newText)
    {
        var oldParas = SplitParagraphs(oldText); // 旧文本按行切段（段落 = 以 '\n' 分隔的行）
        var newParas = SplitParagraphs(newText);

        // 对齐操作序列（未变/删除/新增，按原文本顺序；修改段由后置配对产生）
        var ops = new List<(DiffSegmentKind Kind, string Text)>();

        // ---- 第 1 步：公共前缀裁剪（两侧逐行相同即未变段）----
        var prefix = 0;
        var maxPrefix = Math.Min(oldParas.Length, newParas.Length);
        while (prefix < maxPrefix && string.Equals(oldParas[prefix], newParas[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }
        AppendUnchanged(ops, oldParas, 0, prefix);

        // ---- 第 2 步：公共后缀裁剪（从尾部对齐，缩小中段规模）----
        var suffix = 0;
        var oldEnd = oldParas.Length - prefix; // 中段内旧文本行数
        var newEnd = newParas.Length - prefix;
        var maxSuffix = Math.Min(oldEnd, newEnd);
        while (suffix < maxSuffix &&
               string.Equals(oldParas[oldParas.Length - 1 - suffix], newParas[newParas.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        // ---- 第 3 步：中段对齐（LCS 或退化策略）----
        var oldMid = oldParas.Length - prefix - suffix; // 中段旧文本切片范围 [prefix, prefix+oldMid)
        var newMid = newParas.Length - prefix - suffix; // 中段新文本切片范围 [prefix, prefix+newMid)
        if (oldMid > 0 && newMid > 0 && (long)oldMid * newMid <= LcsCellBudget)
        {
            DiffMiddleByLcs(oldParas, prefix, oldMid, newParas, prefix, newMid, ops); // 规模可控：LCS 精确配对
        }
        else if (oldMid > 0 || newMid > 0)
        {
            // 中段为空（全增/全删）或规模超限：退化为"旧中段全部删除 + 新中段全部新增"（不再细分配对）
            AppendKind(ops, DiffSegmentKind.Deleted, oldParas, prefix, oldMid);
            AppendKind(ops, DiffSegmentKind.Added, newParas, prefix, newMid);
        }

        AppendUnchanged(ops, oldParas, oldParas.Length - suffix, suffix); // 尾部公共后缀

        // ---- 第 4 步：相邻"删除块+新增块"按行序配对为修改段（余量保持纯增/纯删）----
        var segments = PairModifications(ops);

        // ---- 第 5 步：统计（非空白字符口径；Modified 段旧文计删除、新文计新增）----
        var wordsAdded = 0;
        var wordsDeleted = 0;
        var paragraphsModified = 0;
        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case DiffSegmentKind.Added:
                    wordsAdded += CountNonWhitespace(seg.NewText); // 新增段：新文全部计新增
                    break;
                case DiffSegmentKind.Deleted:
                    wordsDeleted += CountNonWhitespace(seg.OldText); // 删除段：旧文全部计删除
                    break;
                case DiffSegmentKind.Modified:
                    paragraphsModified++; // 修改段计数（Modules/09 §4 "修改 m 段"）
                    wordsAdded += CountNonWhitespace(seg.NewText);   // 修改段两侧分别计入新增与删除
                    wordsDeleted += CountNonWhitespace(seg.OldText);
                    break;
            }
        }

        return new VersionDiffDto(segments, wordsAdded, wordsDeleted, paragraphsModified, wordsAdded - wordsDeleted);
    }

    /// <summary>按 '\n' 切分段落（保留空行作为段；CRLF 归一为 LF，避免 \r 残留干扰配对）。</summary>
    private static string[] SplitParagraphs(string? text)
        => string.IsNullOrEmpty(text)
            ? Array.Empty<string>()
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    /// <summary>把行区间（同文）追加为未变操作。</summary>
    private static void AppendUnchanged(List<(DiffSegmentKind Kind, string Text)> ops, string[] paras, int start, int count)
    {
        if (count <= 0)
        {
            return; // 空区间不产出操作
        }
        AppendKind(ops, DiffSegmentKind.Unchanged, paras, start, count);
    }

    /// <summary>把行区间按给定类型追加为操作序列（区间内逐行一项）。</summary>
    private static void AppendKind(List<(DiffSegmentKind Kind, string Text)> ops, DiffSegmentKind kind, string[] paras, int start, int count)
    {
        for (var i = 0; i < count; i++)
        {
            ops.Add((kind, paras[start + i])); // 逐行登记，保留段落粒度供配对
        }
    }

    /// <summary>
    /// 相邻"删除块紧跟新增块"按行序配对为修改段（两侧同段不同文，Modules/09 §4.1）；
    /// 配对数 = min(旧行数, 新行数)，余量保持纯删除/纯新增；随后合并相邻同类型操作为对照段。
    /// </summary>
    private static List<VersionDiffSegment> PairModifications(List<(DiffSegmentKind Kind, string Text)> ops)
    {
        var segments = new List<VersionDiffSegment>();

        // 扫描操作序列，定位"删除块 → 新增块"边界并配对
        var index = 0;
        while (index < ops.Count)
        {
            var kind = ops[index].Kind;
            var blockStart = index;
            while (index < ops.Count && ops[index].Kind == kind)
            {
                index++; // 跳过当前同类型块
            }

            if (kind == DiffSegmentKind.Deleted && index < ops.Count && ops[index].Kind == DiffSegmentKind.Added)
            {
                // 删除块后紧跟新增块：按行序配对"内容行 ↔ 内容行"为修改段（Modules/09 §4.1）。
                // 空白行不参与修改段配对（缺陷取证 v0.6.3 实机：快照尾部空行与被删内容行配成 Modified，
                // 删除内容被渲染为中性修改底+提醒字色，丢失"删除"语义与红底/删除线标记——用户无法看出删了什么）。
                // 两侧一致处理：空白行保持纯增/纯删段，仅内容行 ↔ 内容行配对为修改段。
                var deletedBlock = ops.GetRange(blockStart, index - blockStart);
                var addedStart = index;
                while (index < ops.Count && ops[index].Kind == DiffSegmentKind.Added)
                {
                    index++; // 量取新增块长度
                }
                var addedBlock = ops.GetRange(addedStart, index - addedStart);

                var deletedContent = new List<string>();  // 删除块内容行（原序，参与配对候选）
                var deletedRemainder = new List<string>(); // 删除块余量（空白行 + 超出配对数的内容行，原序）
                var addedContent = new List<string>();     // 新增块内容行（原序，参与配对候选）
                var addedRemainder = new List<string>();   // 新增块余量（空白行 + 超出配对数的内容行，原序）
                var newContentBudget = addedBlock.Count(o => CountNonWhitespace(o.Text) > 0); // 新增侧可配对上限
                var oldPaired = 0;
                foreach (var (_, oldText) in deletedBlock)
                {
                    if (oldPaired < newContentBudget && CountNonWhitespace(oldText) > 0)
                    {
                        deletedContent.Add(oldText); // 配对候选（受新增侧内容行数上限约束）
                        oldPaired++;
                    }
                    else
                    {
                        deletedRemainder.Add(oldText);
                    }
                }
                var oldContentBudget = deletedContent.Count; // 删除侧配对数 = 实际配对候选数
                var newPaired = 0;
                foreach (var (_, newText) in addedBlock)
                {
                    if (newPaired < oldContentBudget && CountNonWhitespace(newText) > 0)
                    {
                        addedContent.Add(newText);
                        newPaired++;
                    }
                    else
                    {
                        addedRemainder.Add(newText);
                    }
                }

                if (deletedContent.Count > 0)
                {
                    Emit(segments, DiffSegmentKind.Modified,
                        string.Join("\n", deletedContent),  // 修改段旧文 = 配对旧行拼接
                        string.Join("\n", addedContent));   // 修改段新文 = 配对新行拼接
                }
                if (deletedRemainder.Count > 0)
                {
                    Emit(segments, DiffSegmentKind.Deleted,
                        string.Join("\n", deletedRemainder), string.Empty); // 旧行余量：纯删除
                }
                if (addedRemainder.Count > 0)
                {
                    Emit(segments, DiffSegmentKind.Added,
                        string.Empty, string.Join("\n", addedRemainder)); // 新行余量：纯新增
                }
                continue;
            }

            // 非配对块：整块按原类型产出（Unchanged/Deleted/Added）
            var text = string.Join("\n", ops.Skip(blockStart).Take(index - blockStart).Select(o => o.Text));
            Emit(segments, kind,
                kind == DiffSegmentKind.Added ? string.Empty : text,
                kind == DiffSegmentKind.Deleted ? string.Empty : text);
        }
        return segments;
    }

    /// <summary>追加对照段；相邻同类型段合并（减少段数，双栏渲染更连贯）。</summary>
    private static void Emit(List<VersionDiffSegment> segments, DiffSegmentKind kind, string oldText, string newText)
    {
        var last = segments.Count - 1;
        if (last >= 0 && segments[last].Kind == kind)
        {
            // 与上一段同类型：按类型合并文本（Deleted 只拼旧文，Added 只拼新文，其余双栏拼接）
            var prev = segments[last];
            segments[last] = new VersionDiffSegment(
                kind,
                kind == DiffSegmentKind.Added ? prev.OldText : JoinLines(prev.OldText, oldText),
                kind == DiffSegmentKind.Deleted ? prev.NewText : JoinLines(prev.NewText, newText));
            return;
        }
        segments.Add(new VersionDiffSegment(kind, oldText, newText));
    }

    /// <summary>两段文本换行拼接（空串直接取另一侧）。</summary>
    private static string JoinLines(string left, string right)
        => left.Length == 0 ? right : right.Length == 0 ? left : left + "\n" + right;

    /// <summary>
    /// 中段 LCS 动态规划对齐（经典 O(N·M)）：配对行同文 → 未变操作，未配对旧行 → 删除，未配对新行 → 新增。
    /// 回溯走位顺序保证操作序列与原文顺序一致（修改段由 PairModifications 后置配对）。
    /// </summary>
    private static void DiffMiddleByLcs(
        string[] oldParas, int oldStart, int oldLen,
        string[] newParas, int newStart, int newLen,
        List<(DiffSegmentKind Kind, string Text)> ops)
    {
        // LCS 长度表：dp[i, j] = 旧中段 [oldStart+i..) 与新中段 [newStart+j..) 的最长公共子序列长度
        var dp = new int[oldLen + 1, newLen + 1]; // 规模已由调用方 LcsCellBudget 上限约束
        for (var i = oldLen - 1; i >= 0; i--)
        {
            for (var j = newLen - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(oldParas[oldStart + i], newParas[newStart + j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1                                  // 当前行相同：LCS +1 走对角
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);                 // 不同：取跳过旧行/新行的较大值
            }
        }

        // 正向回溯产出操作序列（从 (0,0) 走到 (oldLen,newLen)）
        var i0 = 0;
        var j0 = 0;
        while (i0 < oldLen && j0 < newLen)
        {
            if (string.Equals(oldParas[oldStart + i0], newParas[newStart + j0], StringComparison.Ordinal))
            {
                ops.Add((DiffSegmentKind.Unchanged, oldParas[oldStart + i0])); // 配对同文：未变
                i0++;
                j0++;
            }
            else if (dp[i0 + 1, j0] >= dp[i0, j0 + 1])
            {
                ops.Add((DiffSegmentKind.Deleted, oldParas[oldStart + i0])); // 旧行无配对：删除
                i0++;
            }
            else
            {
                ops.Add((DiffSegmentKind.Added, newParas[newStart + j0])); // 新行无配对：新增
                j0++;
            }
        }
        for (; i0 < oldLen; i0++)
        {
            ops.Add((DiffSegmentKind.Deleted, oldParas[oldStart + i0])); // 旧中段残余：删除
        }
        for (; j0 < newLen; j0++)
        {
            ops.Add((DiffSegmentKind.Added, newParas[newStart + j0])); // 新中段残余：新增
        }
    }
}
