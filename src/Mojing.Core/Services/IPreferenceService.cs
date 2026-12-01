namespace Mojing.Core.Services;

/// <summary>
/// 软件设置 KV 服务（Preference 表唯一来源，M0 AD：不引入旁路 ini/json，避免双数据源）。
/// 注意：Preference 属于【项目库内】的表——项目外的全局设置（如最近列表、全局主题默认值）由 recents.json 等数据根文件承载。
/// </summary>
public interface IPreferenceService
{
    /// <summary>读取键值；键不存在返回 null（与空串区分）。</summary>
    /// <param name="key">键名，约定格式 &lt;域&gt;.&lt;键&gt;（如 editor.fontSize、ui.leftWidth）。</param>
    Task<string?> GetAsync(string key, CancellationToken ct);

    /// <summary>写入/覆盖键值（upsert，单事务）。</summary>
    /// <param name="key">键名（同上约定）。</param>
    /// <param name="value">值文本；数值/布尔由调用方序列化为字符串（与库内 TEXT 存储一致）。</param>
    Task SetAsync(string key, string value, CancellationToken ct);
}
