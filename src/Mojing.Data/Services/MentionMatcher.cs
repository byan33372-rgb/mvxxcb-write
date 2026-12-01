using Mojing.Core.Algorithms;
using Mojing.Core.Dtos;
using Mojing.Core.Services;

namespace Mojing.Data.Services;

/// <summary>
/// 提及匹配器实现（IMentionMatcher）：包装 Mojing.Core/Algorithms 的 AhoCorasick 自动机，
/// 负责模式集 ≥2 字符过滤（AD-025）、重建与匹配的线程串行化、命中到 MatchHit（词条 id + 偏移）的映射。
/// 所属 Mojing.Data；被 MentionScanService 持有（词条/别名增删改后经 EntriesChangedMessage 触发 Rebuild）。
/// </summary>
public sealed class MentionMatcher : IMentionMatcher
{
    /// <summary>自动机本体（Build 后只读扫描；重建在锁内整体替换，避免半建状态被扫描读到）。</summary>
    private readonly AhoCorasick _ac = new();

    /// <summary>模式集快照（下标 → (词条 id, 模式文本)；MatchAll 据此映射命中）。</summary>
    private (int EntryId, string Pattern)[] _patterns = [];

    /// <summary>Rebuild/MatchAll 互斥锁（重建期间禁止扫描，保证不读到半建状态）。</summary>
    private readonly object _lock = new();

    /// <summary>模式入扫描集的最小 UTF-16 字符数（AD-025：别名 ≥2 字才入自动扫描；单字别名/单字正名排除）。</summary>
    private const int MinPatternLength = 2;

    /// <inheritdoc />
    /// <remarks>输入过滤：空白或长度 &lt;2 的模式直接忽略（AD-025 红线，在匹配器内强制而非依赖调用方）。</remarks>
    public void Rebuild(IReadOnlyList<(int EntryId, string Pattern)> patterns)
    {
        // 只保留 ≥2 字符的非空模式（AD-025）；同文本多词条模式全保留（同名候选各自生成，Modules/04 §9.2）
        var effective = patterns
            .Where(p => !string.IsNullOrWhiteSpace(p.Pattern) && p.Pattern.Length >= MinPatternLength)
            .ToArray();

        lock (_lock) // 重建串行化：整体替换模式集与自动机
        {
            _patterns = effective;
            _ac.Build(effective.Select(p => (p.EntryId, p.Pattern)).ToArray());
        }
    }

    /// <inheritdoc />
    /// <remarks>命中经 ResolveOverlaps 消解（左端点优先+最长优先，Modules/04 口径），输出按 Start 升序。</remarks>
    public IReadOnlyList<MatchHit> MatchAll(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<MatchHit>(); // 空文本快速返回
        }

        lock (_lock) // 扫描期间禁止并发重建
        {
            var raw = _ac.Scan(text);
            var resolved = AhoCorasick.ResolveOverlaps(raw);
            var hits = new List<MatchHit>(resolved.Count);
            foreach (var hit in resolved)
            {
                var (entryId, pattern) = _patterns[hit.PatternIndex]; // 快照下标取回词条 id 与模式文本
                hits.Add(new MatchHit(entryId, hit.Start, hit.Start + hit.Length, pattern));
            }
            return hits; // ResolveOverlaps 输出已按起点升序，无需再排
        }
    }
}
