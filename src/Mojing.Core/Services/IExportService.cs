namespace Mojing.Core.Services;

/// <summary>
/// 导出文本编码（ExportTxtAsync 参数；实现期新增枚举，待 Architecture/04 §2 补登记）。
/// GB18030 为 .NET 内建编码（无需 CodePagesEncodingProvider），覆盖简体中文 Windows 记事本兼容诉求。
/// </summary>
public enum ExportTextEncoding
{
    /// <summary>UTF-8（无 BOM）。</summary>
    Utf8,

    /// <summary>GB18030（中文 Windows 兼容）。</summary>
    Gb18030,
}

/// <summary>导出结果统计（完成后供 Toast/日志展示）。</summary>
/// <param name="TargetPath">目标文件绝对路径（与入参一致）。</param>
/// <param name="VolumeCount">导出的卷分组数（含"未分卷"组；单章导出为 1）。</param>
/// <param name="ChapterCount">导出的章节总数。</param>
/// <param name="FileBytes">落盘文件字节数（按所选编码编码后）。</param>
public sealed record ExportResultDto(
    string TargetPath,
    int VolumeCount,
    int ChapterCount,
    long FileBytes);

/// <summary>
/// 稿件导出服务（M3 收尾新增；实现于 Mojing.Data.Services.ExportService）。
/// 导出范围三档：volumeId/chapterIds 均 null = 全部；仅 volumeId = 单卷；仅 chapterIds = 指定章集合（单章传一个 id）。
/// 格式：TXT = 卷分隔行（可配，支持 {0} 卷名占位）+ 章标题行 + 正文；Markdown = 卷 # 一级、章 ## 二级。
/// </summary>
public interface IExportService
{
    /// <summary>
    /// 导出纯文本（.txt）：按卷 sort_order → 章 sort_order 拼接；章间/组间以空行分隔；
    /// 卷分隔行可配（volumeSeparator 非空时输出于每个非首卷分组前，含 "{0}" 时以卷名/“未分卷”填充）。
    /// </summary>
    /// <param name="volumeId">单卷导出时的卷 id；null = 非单卷模式。</param>
    /// <param name="chapterIds">指定章集合导出（按书中顺序）；null = 非指定章模式。</param>
    /// <param name="volumeSeparator">卷分隔行模板（null/空 = 不输出分隔行；"{0}" = 卷名占位）。</param>
    /// <param name="encoding">文件编码（UTF-8 无 BOM / GB18030）。</param>
    /// <param name="targetPath">目标文件绝对路径（目录须已存在；同名文件覆盖）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="MojingException">范围参数互斥/为空、卷或章不存在、目录不存在（InvalidArgument）；路径无效或文件被占用（InvalidArgument，中文话术）。</exception>
    Task<ExportResultDto> ExportTxtAsync(
        int? volumeId, IReadOnlyList<int>? chapterIds, string? volumeSeparator,
        ExportTextEncoding encoding, string targetPath, CancellationToken ct);

    /// <summary>
    /// 导出 Markdown（.md）：卷 = "# 卷名" 一级标题、章 = "## 章名" 二级标题，正文紧随章标题空行之后；未分卷章仅有 ## 。
    /// </summary>
    /// <param name="volumeId">单卷导出时的卷 id；null = 非单卷模式。</param>
    /// <param name="chapterIds">指定章集合导出；null = 非指定章模式。</param>
    /// <param name="targetPath">目标文件绝对路径（UTF-8 无 BOM）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="MojingException">同 ExportTxtAsync。</exception>
    Task<ExportResultDto> ExportMarkdownAsync(
        int? volumeId, IReadOnlyList<int>? chapterIds, string targetPath, CancellationToken ct);
}
