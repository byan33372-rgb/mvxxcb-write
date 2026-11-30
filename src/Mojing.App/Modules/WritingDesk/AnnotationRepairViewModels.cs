using Mojing.Core.Services;

namespace Mojing.App.Modules.WritingDesk;

/// <summary>
/// 批注修复候选行 VM：包装 <see cref="RepairCandidate"/> 并派生展示字段
/// （02_Annotation §4 修复面板：置信度星级、偏移位置、来源级、上下文预览）。
/// 偏移口径 UTF-16 char 0 基（AD-007）；EndOffset 含终点。
/// </summary>
public sealed class RepairCandidateVm
{
    /// <param name="candidate">修复候选数据行（五级修复服务产出，纯计算未落库）。</param>
    public RepairCandidateVm(RepairCandidate candidate) => Raw = candidate;

    /// <summary>原始候选数据行（绑定操作读取 StartOffset/EndOffset）。</summary>
    public RepairCandidate Raw { get; }

    /// <summary>候选起点偏移（0 基）。</summary>
    public int StartOffset => Raw.StartOffset;

    /// <summary>候选终点偏移（含终点）。</summary>
    public int EndOffset => Raw.EndOffset;

    /// <summary>偏移位置文本（"第 214–220 字"；④⑤ 级空选区仅起点）。</summary>
    public string PositionText => Raw.StartOffset == Raw.EndOffset
        ? $"第 {Raw.StartOffset} 字（空选区）"
        : $"第 {Raw.StartOffset}–{Raw.EndOffset} 字";

    /// <summary>置信度文本（0.0~1.0 两位小数；仅作排序与人工判断依据，AD-038）。</summary>
    public string ConfidenceText => Raw.Confidence.ToString("0.0");

    /// <summary>来源级中文标签（①→⑤，Modules/02 §3 五级）。</summary>
    public string SourceText => Raw.Source switch
    {
        RepairCandidateSource.OriginalPosition => "原始位置",
        RepairCandidateSource.ExactMatch => "原文精确匹配",
        RepairCandidateSource.ContextMatch => "上下文匹配",
        RepairCandidateSource.Fingerprint => "文本指纹",
        RepairCandidateSource.Fuzzy => "模糊匹配（辅助）",
        _ => Raw.Source.ToString(),
    };
}
