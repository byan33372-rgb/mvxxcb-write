using System.Text;
using Dapper;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 稿件导出服务（IExportService 实现，M3 收尾）。
/// 职责：按卷 sort_order → 章 sort_order 拉取卷章（恒排除回收站章）并按导出范围（全部/单卷/指定章）过滤，
/// 组装 TXT（卷分隔行可配 + 章标题行 + 正文）或 Markdown（卷 # / 章 ##），编码落盘后登记 OperationLog。
/// 目标路径校验：目录须存在、路径无效或文件被占用统一转译 MojingException(InvalidArgument) 中文话术。
/// </summary>
public sealed class ExportService : IExportService
{
    /// <summary>未分卷分组的展示名（TXT 分隔行 {0} 占位与测试预期统一用此名）。</summary>
    private const string UnvolumedTitle = "未分卷";

    private readonly IProjectDbProvider _provider;  // 当前项目库（未打开时抛 InvalidArgument）
    private readonly IOperationLogService _opLog;   // 导出动作审计（摘要不含正文内容与目标路径）

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="opLog">操作日志服务。</param>
    public ExportService(IProjectDbProvider provider, IOperationLogService opLog)
    {
        _provider = provider;
        _opLog = opLog;
    }

    /// <summary>未打开项目时的统一前置校验（与 MaterialService 同口径）。</summary>
    private ProjectDatabase RequireOpenProject()
        => _provider.Current
           ?? throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，请先在欢迎页打开或新建项目。");

    /// <summary>导出计划中的单章（拼装最小载荷：章 id + 卷归属 + 标题 + 正文）。</summary>
    private sealed record ExportChapter(int Id, int? VolumeId, string Title, string BodyText);

    /// <summary>导出计划中的卷分组（VolumeId=null 表示"未分卷"组，按排序恒处末位）。</summary>
    private sealed record ExportVolumeGroup(int? VolumeId, string Title, List<ExportChapter> Chapters);

    /// <summary>导出计划（范围校验 + 卷章拉取 + 分组排序的全部结果）。</summary>
    private sealed record ExportPlan(IReadOnlyList<ExportVolumeGroup> Groups, int ChapterCount, long BodyChars);

    // ============ TXT 导出 ============

    /// <summary>
    /// 导出纯文本：章块 = 标题行 + 空行 + 正文；卷分组间以可配分隔行隔开
    /// （volumeSeparator 含 "{0}" 时以卷名/“未分卷”填充；null/空 = 不输出分隔行）。
    /// </summary>
    public async Task<ExportResultDto> ExportTxtAsync(
        int? volumeId, IReadOnlyList<int>? chapterIds, string? volumeSeparator,
        ExportTextEncoding encoding, string targetPath, CancellationToken ct)
    {
        var plan = await BuildPlanAsync(volumeId, chapterIds, ct); // 范围校验 + 卷章拉取（共用管线）
        var content = BuildTxtContent(plan.Groups, volumeSeparator);
        return await WriteFileAsync(targetPath, content, encoding, plan, "TXT");
    }

    /// <summary>组装 TXT 全文：块间空行分隔；分隔行置于每个非首卷分组前（指令口径：卷分隔行可配）。</summary>
    private static string BuildTxtContent(IReadOnlyList<ExportVolumeGroup> groups, string? volumeSeparator)
    {
        var blocks = new List<string>();
        var firstGroup = true;
        foreach (var group in groups)
        {
            // 卷分隔行：仅非首分组输出（首卷前无前置分隔行）；含 {0} 时填充卷名（未分卷组填"未分卷"）
            if (!firstGroup && !string.IsNullOrEmpty(volumeSeparator))
            {
                blocks.Add(volumeSeparator.Contains("{0}", StringComparison.Ordinal)
                    ? string.Format(volumeSeparator, group.Title)
                    : volumeSeparator); // 不含占位符则原样输出
            }

            firstGroup = false;
            foreach (var chapter in group.Chapters)
            {
                blocks.Add(chapter.Title + "\n\n" + chapter.BodyText); // 章块 = 标题行 + 空行 + 正文
            }
        }

        var content = string.Join("\n\n", blocks); // 章间/组间空行
        return content.Length > 0 ? content + "\n" : content; // 文末补单个换行（编辑器惯例）
    }

    // ============ Markdown 导出 ============

    /// <summary>
    /// 导出 Markdown：卷 = "# 卷名" 一级标题、章 = "## 章名" 二级标题 + 空行 + 正文；
    /// "未分卷"组仅有 ## 章标题，不产出空 # 行（指令口径：卷=# 一级、章=## 二级）。
    /// </summary>
    public async Task<ExportResultDto> ExportMarkdownAsync(
        int? volumeId, IReadOnlyList<int>? chapterIds, string targetPath, CancellationToken ct)
    {
        var plan = await BuildPlanAsync(volumeId, chapterIds, ct); // 范围校验 + 卷章拉取（共用管线）
        var content = BuildMarkdownContent(plan.Groups);
        return await WriteFileAsync(targetPath, content, ExportTextEncoding.Utf8, plan, "Markdown");
    }

    /// <summary>组装 Markdown 全文：卷 # / 章 ## + 正文；块间空行；未分卷组无 # 行。</summary>
    private static string BuildMarkdownContent(IReadOnlyList<ExportVolumeGroup> groups)
    {
        var blocks = new List<string>();
        foreach (var group in groups)
        {
            if (group.VolumeId is not null)
            {
                blocks.Add("# " + group.Title); // 卷 = 一级标题（未分卷组不产出）
            }

            foreach (var chapter in group.Chapters)
            {
                blocks.Add("## " + chapter.Title + "\n\n" + chapter.BodyText); // 章 = 二级标题 + 正文
            }
        }

        var content = string.Join("\n\n", blocks);
        return content.Length > 0 ? content + "\n" : content; // 文末补单个换行
    }

    // ============ 共用管线 ============

    /// <summary>
    /// 构建导出计划：范围参数互斥校验（volumeId 与 chapterIds 不可同时指定）→ 卷章拉取
    /// （卷按 sort_order，章按 卷序→卷内序→id 稳定排序，恒排除回收站章）→ 按范围过滤 → 卷分组。
    /// </summary>
    private async Task<ExportPlan> BuildPlanAsync(int? volumeId, IReadOnlyList<int>? chapterIds, CancellationToken ct)
    {
        if (volumeId is not null && chapterIds is not null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "导出范围只能指定单卷或指定章节之一，不能同时指定。");
        }

        var db = RequireOpenProject();

        // 卷标题字典（单卷导出时校验卷存在，避免导出空卷造成"成功假象"）
        var volumeTitles = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, string Title)>(
            "SELECT id, title FROM Volume ORDER BY sort_order, id")))
            .ToDictionary(v => (int)v.Id, v => v.Title);

        // 全量未删除章（按 卷序→卷内序→id 稳定排序；正文一次拉齐，导出为一次性动作）
        var chapters = (await db.ReadAsync(conn => conn.QueryAsync<(long Id, long? VolumeId, string Title, string BodyText)>(
                "SELECT id, volume_id, title, body_text FROM Chapter WHERE deleted_at IS NULL " +
                "ORDER BY volume_id IS NULL, volume_id, sort_order, id")))
            .Select(r => new ExportChapter((int)r.Id, r.VolumeId is null ? null : (int)r.VolumeId, r.Title, r.BodyText))
            .ToList();

        // 范围过滤：单卷 → 校验卷存在后仅保留该卷章；指定章 → 缺失 id 拒绝，命中章按书中顺序保留
        if (volumeId is not null)
        {
            if (!volumeTitles.ContainsKey(volumeId.Value))
            {
                throw new MojingException(ErrorCode.InvalidArgument, $"卷 #{volumeId} 不存在，无法导出。");
            }

            chapters = chapters.Where(c => c.VolumeId == volumeId.Value).ToList();
        }
        else if (chapterIds is not null)
        {
            if (chapterIds.Count == 0)
            {
                throw new MojingException(ErrorCode.InvalidArgument, "导出章节列表为空，请至少选择一章。");
            }

            // 指定章导出按书中顺序组织（章在哪个卷就归哪个组，保持卷序语义）
            var wanted = chapterIds.Distinct().ToHashSet();
            chapters = chapters.Where(c => wanted.Contains(c.Id)).ToList();
            if (chapters.Count < wanted.Count)
            {
                var foundIds = chapters.Select(c => c.Id).ToHashSet();
                var missing = wanted.First(id => !foundIds.Contains(id)); // 首个缺失 id（含回收站章）
                throw new MojingException(ErrorCode.InvalidArgument, $"章节 #{missing} 不存在或已在回收站，无法导出。");
            }
        }

        // 卷分组：chapters 已按卷序排列，连续同卷归组；未分卷章归"未分卷"组
        var groups = new List<ExportVolumeGroup>();
        foreach (var c in chapters)
        {
            var last = groups.Count > 0 ? groups[^1] : null;
            if (last is not null && last.VolumeId == c.VolumeId)
            {
                last.Chapters.Add(c); // 同卷连续章并入当前组
            }
            else
            {
                // 新分组：有卷取卷名（缺失卷名防御回退），未分卷取固定名
                var title = c.VolumeId is not null && volumeTitles.TryGetValue(c.VolumeId.Value, out var t)
                    ? t
                    : UnvolumedTitle;
                groups.Add(new ExportVolumeGroup(c.VolumeId, title, new List<ExportChapter> { c }));
            }
        }

        return new ExportPlan(groups, chapters.Count, chapters.Sum(c => (long)c.BodyText.Length));
    }

    /// <summary>
    /// 编码落盘：目录存在性校验 → UTF-8（无 BOM）/GB18030 编码 → 覆盖写入；
    /// 路径无效/文件占用等 IO 异常统一转译 MojingException(InvalidArgument)（指令：文件占用异常转义）。
    /// </summary>
    private async Task<ExportResultDto> WriteFileAsync(
        string targetPath, string content, ExportTextEncoding encoding, ExportPlan plan, string formatLabel)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "导出目标路径不能为空。");
        }

        var fullPath = Path.GetFullPath(targetPath); // 规范化相对路径（便于目录校验）
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"导出目标目录不存在：{directory}。请先创建目录。");
        }

        // 编码选择：UTF-8 无 BOM / GB18030（.NET 内建编码，无需 CodePagesEncodingProvider）
        var encoder = encoding == ExportTextEncoding.Utf8
            ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            : Encoding.GetEncoding("GB18030");
        var bytes = encoder.GetBytes(content); // 按所选编码编码（GBK 兼容阅读器/记事本场景）

        try
        {
            await File.WriteAllBytesAsync(fullPath, bytes); // 覆盖写（同名文件覆盖为导出语义）
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // 文件被占用/无权限/路径非法：统一中文话术上抛，inner 留日志排查（Architecture/06 禁止裸抛）
            throw new MojingException(ErrorCode.InvalidArgument, "导出失败：目标文件被占用或路径无效，请关闭占用程序后重试。", ex);
        }

        // 导出动作审计：只记规模与格式，不记目标路径与正文（Security/02 §5 脱敏红线）
        await _opLog.LogAsync(OpCategory.System, "Export", null, "Export",
            $"{formatLabel} 导出完成：{plan.ChapterCount} 章 / {plan.Groups.Count} 组 / {plan.BodyChars} 字符", CancellationToken.None);

        return new ExportResultDto(fullPath, plan.Groups.Count, plan.ChapterCount, bytes.LongLength);
    }
}
