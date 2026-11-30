namespace Mojing.Core;

/// <summary>
/// 通用业务错误码（权威清单：Docs/Architecture/04_Module_Contracts.md §2）。
/// 新增值必须先登记 Docs/11_Decision_Log.md 后方可使用。
/// </summary>
public enum ErrorCode
{
    /// <summary>无错误（占位，禁止作为业务错误抛出）。</summary>
    None = 0,

    /// <summary>数据库文件无法打开（损坏/被占用/路径无效）。</summary>
    DbOpenFailed,

    /// <summary>数据库完整性检查未通过（quick_check / integrity_check / foreign_key_check 失败）。</summary>
    DbIntegrityFailed,

    /// <summary>库版本高于当前软件支持版本（拒绝降级打开，文件不会被修改）。</summary>
    DbVersionTooNew,

    /// <summary>迁移执行失败（该迁移已回滚，库保持旧版本）。</summary>
    MigrationFailed,

    /// <summary>备份创建失败（不产生半成品备份包）。</summary>
    BackupFailed,

    /// <summary>备份恢复失败（当前项目未被修改）。</summary>
    RestoreFailed,

    /// <summary>章节不存在或已进入回收站。</summary>
    ChapterNotFound,

    /// <summary>词条不存在或已被删除。</summary>
    EntryNotFound,

    /// <summary>素材不存在或已被删除。</summary>
    MaterialNotFound,

    /// <summary>数据库忙超时（busy_timeout 内未取得写锁）。</summary>
    ConcurrencyConflict,

    /// <summary>参数非法（空名称、超限文本、非法枚举值等）。</summary>
    InvalidArgument,

    /// <summary>资源文件缺失（AssetFile 登记行存在但磁盘文件不在）。</summary>
    AssetMissing,

    /// <summary>存在未完成的恢复记录（pending_restore.json），需用户确认后处理。</summary>
    RestoreRecordPending,
}

/// <summary>
/// 统一业务异常（Docs/Architecture/06_Error_Handling.md）。
/// 服务层只抛本异常——第三方异常（SQLite/解析库等）必须转译为错误码 + 中文话术，禁止裸抛；
/// ViewModel 层捕获后直接展示 <see cref="UserMessage"/>，<see cref="Exception.InnerException"/> 仅写日志。
/// </summary>
public sealed class MojingException : Exception
{
    /// <summary>错误码，供 VM 层做分支处理（如 DbVersionTooNew 引导升级、ConcurrencyConflict 提示重试）。</summary>
    public ErrorCode Code { get; }

    /// <summary>中文用户可读消息，可直接展示给作者。</summary>
    public string UserMessage { get; }

    /// <summary>创建统一业务异常。</summary>
    /// <param name="code">错误码（见 <see cref="ErrorCode"/>）。</param>
    /// <param name="userMessage">中文用户话术（禁止技术术语堆砌，要能指导用户下一步）。</param>
    /// <param name="inner">内部异常，仅用于日志排查，不展示给用户。</param>
    public MojingException(ErrorCode code, string userMessage, Exception? inner = null)
        : base(userMessage, inner)
    {
        Code = code;
        UserMessage = userMessage;
    }
}
