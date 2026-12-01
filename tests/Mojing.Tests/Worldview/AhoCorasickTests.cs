using Mojing.Core.Algorithms;

namespace Mojing.Tests.Worldview;

/// <summary>
/// Aho-Corasick 自动机纯算法单测（Modules/04 §1：构建/扫描/左端点优先+最长优先+重叠消解；零 IO 可独立验证）。
/// </summary>
public sealed class AhoCorasickTests
{
    /// <summary>基础扫描：多模式命中偏移与长度正确（UTF-16 char 0 基口径，AD-007）。</summary>
    [Fact]
    public void Scan_FindsAllHitsAtCorrectOffsets()
    {
        var ac = new AhoCorasick();
        ac.Build([(1, "林晚照"), (2, "玄影门")]);
        var text = "林晚照夜探玄影门。"; // 0林 1晚 2照 3夜 4探 5玄 6影 7门 8。

        var hits = ac.Scan(text);

        Assert.Contains(hits, h => h.PatternIndex == 0 && h.Start == 0 && h.Length == 3);
        Assert.Contains(hits, h => h.PatternIndex == 1 && h.Start == 5 && h.Length == 3);
        Assert.Equal(2, hits.Count);
    }

    /// <summary>重叠命中全部产出（Scan 不消解；消解由 ResolveOverlaps 独立执行）。</summary>
    [Fact]
    public void Scan_ReturnsOverlappingHitsForResolution()
    {
        var ac = new AhoCorasick();
        ac.Build([(1, "林晚照"), (2, "晚照")]);
        var text = "林晚照出手";

        // [0,3) 林晚照 与 [1,3) 晚照 重叠：Scan 原样产出两条
        var hits = ac.Scan(text);
        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.Start == 0 && h.Length == 3);
        Assert.Contains(hits, h => h.Start == 1 && h.Length == 2);
    }

    /// <summary>重叠消解：左端点优先 + 最长优先，贪心保留不重叠子集。</summary>
    [Fact]
    public void ResolveOverlaps_PrefersLeftMostThenLongest()
    {
        var ac = new AhoCorasick();
        var raw = new List<AhoCorasick.RawHit>
        {
            new(1, 1, 2),  // [1,3) 短者（与 [0,3) 重叠，左端点更小者胜）
            new(0, 0, 3),  // [0,3) 左端点最小且最长
            new(2, 3, 2),  // [3,5) 不重叠，保留
        };

        var resolved = AhoCorasick.ResolveOverlaps(raw);

        Assert.Equal(2, resolved.Count);
        Assert.Equal(0, resolved[0].PatternIndex); // [0,3)
        Assert.Equal(2, resolved[1].PatternIndex); // [3,5)
    }

    /// <summary>同起点多长度：最长优先胜出。</summary>
    [Fact]
    public void ResolveOverlaps_PrefersLongestAtSameStart()
    {
        var resolved = AhoCorasick.ResolveOverlaps(
        [
            new(1, 2, 2), // [2,4) 短
            new(0, 2, 4), // [2,6) 长
        ]);
        Assert.Single(resolved);
        Assert.Equal(0, resolved[0].PatternIndex);
        Assert.Equal(4, resolved[0].Length);
    }

    /// <summary>同文本多模式（同名词条）：两条命中均保留，交由上层逐词条生成候选（Modules/04 §9.2）。</summary>
    [Fact]
    public void Scan_KeepsDuplicatePatternTextsWithDistinctIds()
    {
        var ac = new AhoCorasick();
        ac.Build([(101, "沈孤鸿"), (202, "沈孤鸿")]); // 同名词条各一条模式

        var hits = ac.Scan("沈孤鸿现身");
        Assert.Equal(2, hits.Count); // 同一位置两条命中
    }

    /// <summary>失配链正确性：模式共享后缀时命中不遗漏（经典 AC 用例：he/she/hers/his）。</summary>
    [Fact]
    public void Scan_HandlesSharedSuffixesCorrectly()
    {
        var ac = new AhoCorasick();
        ac.Build([(1, "he"), (2, "she"), (3, "hers"), (4, "his")]);

        var hits = ac.Scan("ushers");
        // ushers: she@[1,4), he@[2,4), hers@[2,6)
        Assert.Contains(hits, h => h.Start == 1 && h.Length == 3);
        Assert.Contains(hits, h => h.Start == 2 && h.Length == 2);
        Assert.Contains(hits, h => h.Start == 2 && h.Length == 4);
        Assert.Equal(3, hits.Count);
    }

    /// <summary>边界：未构建/空文本/空模式集安全返回空集。</summary>
    [Fact]
    public void Scan_SafeOnEmptyInputs()
    {
        var notBuilt = new AhoCorasick();
        Assert.Empty(notBuilt.Scan("任意文本"));

        var ac = new AhoCorasick();
        ac.Build([(1, "模式"), (2, "")]); // 空模式被忽略
        Assert.Empty(ac.Scan(""));
        Assert.Equal(1, ac.PatternCount); // 仅有效模式计数
    }

    /// <summary>重复 Build 全量重建：旧模式不残留。</summary>
    [Fact]
    public void Build_RebuildsFromScratch()
    {
        var ac = new AhoCorasick();
        ac.Build([(1, "旧模式")]);
        ac.Build([(2, "新模式")]);

        var hits = ac.Scan("旧模式切换新模式");
        Assert.Single(hits);
        Assert.Equal(5, hits[0].Start); // 新模式@[5,8)
        Assert.Equal(3, hits[0].Length);
    }
}
