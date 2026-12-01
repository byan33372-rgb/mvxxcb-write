namespace Mojing.Core.Algorithms;

/// <summary>
/// Aho-Corasick 多模式精确匹配自动机（Modules/04 §1 继承结论：提及识别 = AC 自动机，自实现、纯算法零 IO）。
/// 主要职责：Build 构建字典树 + 失配指针（BFS，输出链前移合并，扫描期零回溯）、
/// Scan 一次遍历文本产出全部（含重叠）命中、ResolveOverlaps 做左端点优先 + 最长优先的重叠消解。
/// 所属 Mojing.Core/Algorithms；被 Mojing.Data 的 MentionMatcher 包装后服务于提及扫描（M4）。
/// </summary>
/// <remarks>
/// 同一文本可对应多个模式 id（同名词条/别名撞车场景，Modules/04 §9.2 要求每个命中词条各生成一条候选），
/// 因此输出保留模式索引而非去重文本；模式索引经 <see cref="Scan"/> 返回，调用方按 Build 时的下标取回 (Id, Pattern)。
/// 线程约束：Build 与 Scan 非线程安全——构建完成后只读扫描为并发安全，重建须由调用方串行化（MentionMatcher 已处理）。
/// </remarks>
public sealed class AhoCorasick
{
    /// <summary>一次命中的原始结果：PatternIndex=Build 时模式集下标；Start=起始 UTF-16 char 索引（0 基，AD-007）；Length=匹配长度。</summary>
    public readonly record struct RawHit(int PatternIndex, int Start, int Length);

    /// <summary>goto 表：每节点的子字符 → 子节点字典（中文等多字符集场景字典优于定长数组）。</summary>
    private readonly List<Dictionary<char, int>> _goto = [new Dictionary<char, int>()];

    /// <summary>失配指针：节点匹配失败时跳转的次长后缀节点（根节点恒 0）。</summary>
    private readonly List<int> _fail = [0];

    /// <summary>输出表：每节点结束的模式索引列表（构建期已把 fail 链上的输出并入本节点，扫描期无需逐链回溯）。</summary>
    private readonly List<List<int>> _output = [new List<int>()];

    /// <summary>构建时的模式集快照（下标即 RawHit.PatternIndex 的语义来源）。</summary>
    private (int Id, string Pattern)[] _patterns = [];

    /// <summary>自动机是否已构建（未构建时 Scan 直接返回空集，防御空引用）。</summary>
    private bool _built;

    /// <summary>模式数量（供调用方判断是否空集跳过扫描）。</summary>
    public int PatternCount => _built ? _patterns.Length : 0;

    /// <summary>
    /// 构建（或重建）自动机：重置全部结构 → 逐模式插入字典树 → BFS 建立失配指针并前移合并输出链。
    /// </summary>
    /// <param name="patterns">模式集：(Id=调用方语义主键如词条 id, Pattern=模式文本)。空/空白模式自动忽略。</param>
    public void Build(IReadOnlyList<(int Id, string Pattern)> patterns)
    {
        // ---- 重置结构：节点 0 为根；先剔除空模式，保证 PatternIndex 与有效模式集下标对齐 ----
        _patterns = patterns.Where(p => !string.IsNullOrEmpty(p.Pattern)).Select(p => (p.Id, p.Pattern)).ToArray();
        _goto.Clear();
        _goto.Add(new Dictionary<char, int>());
        _fail.Clear();
        _fail.Add(0);
        _output.Clear();
        _output.Add(new List<int>());

        // ---- 第一步：逐模式插入字典树；同文本模式分别登记输出（不去重，保留全部 Id）----
        for (var i = 0; i < _patterns.Length; i++)
        {
            var node = 0;
            foreach (var ch in _patterns[i].Pattern)
            {
                if (!_goto[node].TryGetValue(ch, out var next))
                {
                    next = _goto.Count;                    // 新节点编号 = 现有节点数
                    _goto.Add(new Dictionary<char, int>());
                    _fail.Add(0);
                    _output.Add(new List<int>());
                    _goto[node][ch] = next;                // 挂边：当前节点 --ch--> 新节点
                }
                node = next;
            }
            _output[node].Add(i);                          // 该模式在终点节点结束
        }

        // ---- 第二步：BFS 层序建立失配指针；并把 fail 节点的输出并入子节点（输出链前移）----
        var queue = new Queue<int>();
        foreach (var child in _goto[0].Values)
        {
            _fail[child] = 0;                              // 深度 1 节点的失配指针恒指向根
            queue.Enqueue(child);
        }
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            foreach (var (ch, child) in _goto[node])
            {
                // 沿父节点失配链找同样以 ch 转移的节点（最长的真后缀）
                var f = _fail[node];
                while (f != 0 && !_goto[f].ContainsKey(ch))
                {
                    f = _fail[f];
                }
                _goto[f].TryGetValue(ch, out var target);
                // 自环防御：target==child 时回退根（理论构造不会出现，防御性处理）
                _fail[child] = target != child ? target : 0;
                _output[child].AddRange(_output[_fail[child]]); // 后缀输出并入：扫描期一次读取即得全链命中
                queue.Enqueue(child);
            }
        }
        _built = true;
    }

    /// <summary>
    /// 扫描文本：一次遍历产出全部命中（含重叠、含同文本多模式）。
    /// </summary>
    /// <param name="text">被扫文本（UTF-16；偏移口径 0 基 char 索引，AD-007）。</param>
    /// <returns>命中列表（未消解重叠；调用方按需经 <see cref="ResolveOverlaps"/> 消解）。</returns>
    public IReadOnlyList<RawHit> Scan(string text)
    {
        var hits = new List<RawHit>();
        if (!_built || text.Length == 0)
        {
            return hits; // 未构建/空文本：直接返回空集
        }

        var node = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            // 匹配失败沿失配链回退；根节点无子边则停在根
            while (node != 0 && !_goto[node].ContainsKey(ch))
            {
                node = _fail[node];
            }
            node = _goto[node].TryGetValue(ch, out var next) ? next : 0;

            // 输出表已并入 fail 链全部命中：逐个换算成 (下标, 起点, 长度)
            var outs = _output[node];
            for (var k = 0; k < outs.Count; k++)
            {
                var pi = outs[k];
                var length = _patterns[pi].Pattern.Length;
                hits.Add(new RawHit(pi, i - length + 1, length));
            }
        }
        return hits;
    }

    /// <summary>
    /// 重叠消解：左端点优先（起点小者先选）+ 最长优先（同起点长者先选），贪心保留与已选区间不重叠的命中。
    /// </summary>
    /// <remarks>
    /// 消解语义（Modules/04 提及识别口径）：同一位置命中"林晚照"与别名"晚照"时保留长者；
    /// 重叠区间（如 [0,3) 与 [2,5)）保留左端点更靠前者。同文本多模式（不同 Id）在消解后仍各自保留一条。
    /// </remarks>
    /// <param name="hits">Scan 原始命中。</param>
    /// <returns>消解后的不重叠命中子集（稳定排序：起点升序）。</returns>
    public static IReadOnlyList<RawHit> ResolveOverlaps(IReadOnlyList<RawHit> hits)
    {
        if (hits.Count == 0)
        {
            return hits; // 空集原样返回（避免额外分配）
        }

        var result = new List<RawHit>(hits.Count);
        int coveredTo = -1; // 已选区间的右端（不含）；命中起点 < coveredTo 即视为重叠丢弃
        foreach (var hit in hits
                     .OrderBy(h => h.Start)          // 左端点优先
                     .ThenByDescending(h => h.Length) // 同起点最长优先
                     .ThenBy(h => h.PatternIndex))    // 稳定序：同起点同长度按下标
        {
            if (hit.Start < coveredTo)
            {
                continue; // 与已选区间重叠 → 丢弃（左端点优先保证更优者已入选）
            }
            result.Add(hit);
            coveredTo = hit.Start + hit.Length; // 扩展已覆盖右端
        }
        return result;
    }
}
