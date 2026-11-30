namespace Mojing.Core.Enums;

/// <summary>素材来源类型（Material.source_type CHECK 锁定值；与解析器一一对应）。</summary>
public enum SourceType
{
    /// <summary>手动创建（作者直接录入）。</summary>
    Manual,

    /// <summary>TXT 文件导入。</summary>
    Txt,

    /// <summary>EPUB 电子书导入。</summary>
    Epub,

    /// <summary>PDF 文件导入（仅文本层；扫描件拒绝，AD-015）。</summary>
    Pdf,

    /// <summary>HTML 文件导入。</summary>
    Html,

    /// <summary>MHTML 文件导入。</summary>
    Mhtml,

    /// <summary>剪贴板导入。</summary>
    Clipboard,
}

/// <summary>解析错误码（MojingException.Code 使用，中文话术见 Archive_M0/Modules/05 §4.2）。</summary>
public enum ParseErrorCode
{
    /// <summary>非解析错误（占位）。</summary>
    None = 0,

    /// <summary>文件为空或全空白。</summary>
    FileEmpty,

    /// <summary>文件超过该格式的大小上限。</summary>
    FileTooLarge,

    /// <summary>编码无法识别（U+FFFD 占比超阈值）。</summary>
    EncodingDetectFailed,

    /// <summary>ZIP 结构损坏。</summary>
    ZipCorrupt,

    /// <summary>不是有效的 EPUB（缺 OPF/spine）。</summary>
    EpubInvalid,

    /// <summary>EPUB/PDF 已加密。</summary>
    EpubEncrypted,

    /// <summary>PDF 页树损坏等解析异常。</summary>
    PdfCorrupt,

    /// <summary>PDF 无文本层（疑似扫描件，本软件不支持 OCR）。</summary>
    PdfNoTextLayer,

    /// <summary>HTML 结构无法解析。</summary>
    HtmlParseFailed,

    /// <summary>MIME/MHTML 结构无法解析。</summary>
    MimeParseFailed,

    /// <summary>剪贴板中没有可导入内容。</summary>
    ClipboardEmpty,

    /// <summary>用户取消操作（静默，不弹错误）。</summary>
    Cancelled,

    /// <summary>未归类解析错误。</summary>
    Unknown,
}

/// <summary>解析结果状态（Failed 以 MojingException 表达，不进入枚举）。</summary>
public enum ParseStatus
{
    /// <summary>完整解析成功。</summary>
    Ok,

    /// <summary>降级导入（截断/编码兜底等，Warnings 已记录）。</summary>
    Degraded,
}

/// <summary>素材导入队列状态机（IMaterialImportService.QueueChanged 携带，Modules/03）。</summary>
public enum ImportQueueState
{
    /// <summary>排队中。</summary>
    Queued,

    /// <summary>解析中（后台线程）。</summary>
    Parsing,

    /// <summary>导入成功。</summary>
    Succeeded,

    /// <summary>导入失败（错误码 + 中文话术）。</summary>
    Failed,

    /// <summary>重复导入提示（sha256 命中，默认跳过可强制副本，AD-063）。</summary>
    Duplicate,

    /// <summary>用户取消。</summary>
    Cancelled,
}

/// <summary>一致性检查/验证结果级别（FindingLevel）。</summary>
public enum FindingLevel
{
    /// <summary>错误：数据矛盾或引用失效，建议尽快处理。</summary>
    Error,

    /// <summary>警告：可能的问题，请作者复核。</summary>
    Warning,

    /// <summary>提示：改进建议。</summary>
    Info,
}

/// <summary>备份类型（BackupRecord.type / IBackupService.BackupNowAsync 参数）。</summary>
public enum BackupType
{
    /// <summary>手动"立即备份"。</summary>
    Manual,

    /// <summary>正常退出时自动备份（有写入且距上次 ≥24h，AD-051）。</summary>
    AutoExit,

    /// <summary>迁移升级前强制备份。</summary>
    PreMigration,

    /// <summary>恢复覆盖前强制备份（当前库的最后一道保险）。</summary>
    PreRestore,
}

/// <summary>操作日志类别（OperationLog.category，文档化开放集合——豁免 CHECK，AD-064；禁止记录正文内容）。</summary>
public enum OpCategory
{
    /// <summary>项目级操作（创建/打开/删除）。</summary>
    Project,

    /// <summary>章节操作（增删/移动/回收站）。</summary>
    Chapter,

    /// <summary>批注操作。</summary>
    Annotation,

    /// <summary>版本操作（创建快照/恢复）。</summary>
    Version,

    /// <summary>词条操作（增删改/关系/图集）。</summary>
    Entry,

    /// <summary>素材操作（导入/摘录/删除）。</summary>
    Material,

    /// <summary>时间线操作。</summary>
    Timeline,

    /// <summary>剧情规划操作（卡片/伏笔）。</summary>
    Plot,

    /// <summary>备份操作。</summary>
    Backup,

    /// <summary>恢复操作。</summary>
    Restore,

    /// <summary>数据库迁移操作。</summary>
    Migration,

    /// <summary>系统级操作（数据目录变更/完整性检查）。</summary>
    System,
}
