using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 数据层内部装配契约：当前已打开的项目库提供方（仅 Mojing.Data 内部服务装配用，不属于 Core 公共契约）。
/// 由 ProjectService 实现；BackupService/PreferenceService/OperationLogService 经它取得当前库，
/// 未打开项目时返回 null，各服务按自身契约转译为 InvalidArgument 或告警。
/// </summary>
public interface IProjectDbProvider
{
    /// <summary>当前打开的项目库；未打开任何项目时为 null。</summary>
    ProjectDatabase? Current { get; }
}

/// <summary>
/// 数据层内部装配契约：关闭当前打开的项目（覆盖式恢复前必须释放库文件句柄，Database/06 §6 第 8 步）。
/// 由 ProjectService 实现；BackupService 在覆盖还原落位前调用。
/// </summary>
public interface IProjectSessionController
{
    /// <summary>释放当前项目连接并复位会话状态；未打开时为无操作。</summary>
    Task CloseCurrentAsync(CancellationToken ct);
}
