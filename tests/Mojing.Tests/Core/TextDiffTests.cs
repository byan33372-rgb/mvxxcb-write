using Mojing.Core.Algorithms;
using Mojing.Core.Dtos;
using Xunit;

namespace Mojing.Tests.Core;

/// <summary>
/// 正文逐段差异算法用例（Modules/09 §4；Mojing.Core/Algorithms/TextDiff 纯算法零 IO）。
/// 覆盖：完全一致 / 纯新增 / 纯删除 / 修改段配对 / 尾部空行不吞删除段（v0.6.4 缺陷史：
/// 快照尾部空行与被删内容行配对成 Modified，删除内容丢失红底+删除线标记）/ 统计口径。
/// </summary>
public sealed class TextDiffTests
{
    /// <summary>两侧完全一致：单段 Unchanged，无增删改统计。</summary>
    [Fact]
    public void Identical_ProducesSingleUnchanged()
    {
        var diff = TextDiff.Compare("第一段\n第二段", "第一段\n第二段");

        var seg = Assert.Single(diff.Segments);
        Assert.Equal(DiffSegmentKind.Unchanged, seg.Kind);
        Assert.Equal(0, diff.WordsAdded);
        Assert.Equal(0, diff.WordsDeleted);
        Assert.Equal(0, diff.ParagraphsModified);
        Assert.Equal(0, diff.NetChange);
    }

    /// <summary>纯新增一行：Added 段，新文计入新增字数。</summary>
    [Fact]
    public void AddedLine_ProducesAddedSegment()
    {
        var diff = TextDiff.Compare("第一段", "第一段\n新增一行");

        Assert.Contains(diff.Segments, s => s.Kind == DiffSegmentKind.Added && s.NewText == "新增一行");
        Assert.Equal(4, diff.WordsAdded); // 「新增一行」= 4 个非空白字符
        Assert.Equal(0, diff.WordsDeleted);
    }

    /// <summary>纯删除一行（无尾部空行干扰）：Deleted 段，红底+删除线触发器依赖该 Kind。</summary>
    [Fact]
    public void DeletedLine_ProducesDeletedSegment()
    {
        var diff = TextDiff.Compare("第一段\n审", "第一段");

        Assert.Contains(diff.Segments, s => s.Kind == DiffSegmentKind.Deleted && s.OldText == "审");
        Assert.Equal(1, diff.WordsDeleted);
        Assert.Equal(0, diff.ParagraphsModified);
        Assert.Equal(-1, diff.NetChange);
    }

    /// <summary>
    /// 删除内容行 + 尾部空行（旧文本末尾多一个换行）：必须归类为 Deleted（而非 Modified），
    /// 否则界面按修改段中性底渲染，用户看不出删了什么（v0.6.4 实机取证缺陷的回归用例）。
    /// </summary>
    [Fact]
    public void DeletedLine_WithTrailingBlankLine_StaysDeleted()
    {
        var diff = TextDiff.Compare("第一段\n审", "第一段\n");

        Assert.Contains(diff.Segments, s => s.Kind == DiffSegmentKind.Deleted && s.OldText == "审");
        Assert.DoesNotContain(diff.Segments, s => s.Kind == DiffSegmentKind.Modified);
        Assert.Equal(1, diff.WordsDeleted);
        Assert.Equal(0, diff.ParagraphsModified);
    }

    /// <summary>相邻的删除块与新增块按行序配对为修改段（同段不同文）。</summary>
    [Fact]
    public void DeletedThenAdded_PairsIntoModified()
    {
        var diff = TextDiff.Compare("旧句子", "新句子");

        var seg = Assert.Single(diff.Segments);
        Assert.Equal(DiffSegmentKind.Modified, seg.Kind);
        Assert.Equal("旧句子", seg.OldText);
        Assert.Equal("新句子", seg.NewText);
        Assert.Equal(1, diff.ParagraphsModified);
        Assert.Equal(3, diff.WordsAdded);
        Assert.Equal(3, diff.WordsDeleted);
    }

    /// <summary>修改段两侧分别计入新增与删除（净变化 = 新增 − 删除）。</summary>
    [Fact]
    public void ModifiedWords_CountBothSides()
    {
        var diff = TextDiff.Compare("一二三", "一二三四");

        Assert.Equal(1, diff.ParagraphsModified);
        Assert.Equal(4, diff.WordsAdded);
        Assert.Equal(3, diff.WordsDeleted);
        Assert.Equal(1, diff.NetChange);
    }

    /// <summary>空白行不参与配对：内容行删除 + 空行 + 内容行新增 → Modified(内容对) + Added(空行)。</summary>
    [Fact]
    public void BlankAddedLine_DoesNotConsumeDeletedContent()
    {
        var diff = TextDiff.Compare("正文\n被删的一行", "正文\n\n新段");

        Assert.Contains(diff.Segments, s =>
            s.Kind == DiffSegmentKind.Modified && s.OldText == "被删的一行" && s.NewText == "新段");
        Assert.Contains(diff.Segments, s => s.Kind == DiffSegmentKind.Added && s.NewText.Length == 0); // 空行独立成段
        Assert.Equal(5, diff.WordsDeleted); // 被删的一行 = 5 字
        Assert.Equal(2, diff.WordsAdded);   // 新段 = 2 字
    }

    /// <summary>非空白字数口径（AD-007）：空格/换行/制表不计。</summary>
    [Fact]
    public void CountNonWhitespace_IgnoresWhitespace()
    {
        Assert.Equal(4, TextDiff.CountNonWhitespace("一 二\n三\t四 "));
        Assert.Equal(0, TextDiff.CountNonWhitespace(null));
        Assert.Equal(0, TextDiff.CountNonWhitespace(""));
    }
}