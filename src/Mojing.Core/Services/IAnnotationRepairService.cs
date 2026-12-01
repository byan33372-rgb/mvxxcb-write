namespace Mojing.Core.Services;

/// <summary>
/// 锚点修复候选来源级（Modules/02 §3 五级 ①→⑤；实现期新增枚举，待 Architecture/04 §2 补登记）。
/// </summary>
public enum RepairCandidateSource
{
    /// <summary>① 原始位置：存储偏移直接有效且选区文本一致（置信 1.0，通常不进修复流程）。</summary>
    OriginalPosition,

    /// <summary>② 原文 SelectedText 精确匹配（唯一 0.9 / 多处 0.85，按距原位距离升序）。</summary>
    ExactMatch,

    /// <summary>③ 前后文上下文匹配（双侧 0.7 / 单侧 0.6）。</summary>
    ContextMatch,

    /// <summary>④ 文本指纹（选区前后各 10 字拼串全文查找；唯一 0.6 / 多处 0.5）。</summary>
    Fingerprint,

    /// <summary>⑤ 模糊匹配辅助（2-gram Dice ≥0.6 且长度容差 ±30%；唯一 0.5 / 多处 0.4，永不自动绑定）。</summary>
    Fuzzy,
}

/// <summary>
/// 一条修复候选（Modules/02 §6 对齐；偏移一律 UTF-16 char、0 基，AD-007）。
/// 偏差登记：任务指令字段集 {StartOffset, EndOffset, Confidence, Source}，ContextPreview 为展示所需增补
/// （对齐 Modules/02 §6 既有字段），仅增量不破坏指令口径。
/// </summary>
/// <param name="StartOffset">候选起点（④⑤ 级可能输出空选区 start==end）。</param>
/// <param name="EndOffset">候选终点（含；≥StartOffset）。</param>
/// <param name="Confidence">置信度 0.0~1.0，仅作排序与阈值判断（AD-038；一律人工确认，禁止自动绑定 AD-056）。</param>
/// <param name="Source">候选来源级（①→⑤）。</param>
/// <param name="ContextPreview">前 30 字 + 【选区】+ 后 30 字的展示文本（修复面板候选列表用）。</param>
public sealed record RepairCandidate(
    int StartOffset,
    int EndOffset,
    double Confidence,
    RepairCandidateSource Source,
    string ContextPreview);

/// <summary>
/// 批注五级锚点修复服务（Architecture/04 §3 AD-038/056；实现于 Mojing.Data.Services.AnnotationRepairService）。
/// 职责：重开失配批注的候选收集（纯计算、绝不写库）与人工确认后的偏移回写/失效标记。
/// 红线：候选收集绝不自动写回；BindAsync 仅在用户于修复面板确认后由 VM 调用（AD-056）。
/// </summary>
public interface IAnnotationRepairService
{
    /// <summary>
    /// 五级修复候选收集（服务内部读批注全列与所在章正文）：按 ①→⑤ 顺序收集全部候选并标注级别与置信度；
    /// ② 唯一命中即终止（不再跑 ③④⑤）；⑤ 仅当 ②③④ 均无候选时执行（Modules/02 §3 实现约束）。
    /// 返回空列表 = 无任何候选位置（面板显示"未找到任何候选位置"）。
    /// </summary>
    /// <param name="annotationId">批注主键。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>候选列表（置信度降序，同级按距原始位置距离升序）。</returns>
    /// <exception cref="MojingException">批注不存在（InvalidArgument）；所在章节已回收（ChapterNotFound）。</exception>
    Task<IReadOnlyList<RepairCandidate>> FindCandidatesAsync(int annotationId, CancellationToken ct);

    /// <summary>
    /// 人工确认后落库：写回 start/end、degraded=0、updated_at（单 UPDATE）；
    /// start/end 重新通过合法性校验（0 ≤ start ≤ end ≤ 正文长度且端点不跨代理对，Modules/02 §6）。
    /// 禁止任何自动选位入口调用本方法（AD-056）。
    /// </summary>
    /// <exception cref="MojingException">批注不存在（InvalidArgument）；偏移非法（InvalidArgument）。</exception>
    Task BindAsync(int annotationId, int startOffset, int endOffset, CancellationToken ct);

    /// <summary>
    /// 标记失效：degraded=1（正文不再渲染高亮）；批注内容与快照完整保留，随时可重新修复（Modules/02 §4）。
    /// </summary>
    /// <exception cref="MojingException">批注不存在（InvalidArgument）。</exception>
    Task MarkLostAsync(int annotationId, CancellationToken ct);
}
