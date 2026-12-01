using System.Text;
using Mojing.Core;

namespace Mojing.Data.Storage;

/// <summary>
/// 数据根目录提供方（Security/03 §1/§2，AD-049）。
/// 主要职责：一次性判定并冻结本会话数据根（运行期数据根快照原则），暴露 projects/logs/tmp 等标准子目录并确保存在；
/// 附带项目名→目录/文件名清洗（Security/03 §3 目录名约束 + Development/03 §2 文件名清洗）。
/// 所属 Mojing.Data；被 Mojing.Data 各服务引用；不依赖 UI。
/// </summary>
/// <remarks>
/// 数据根优先级（Security/03 §2）：用户显式设置（默认根下 settings.json 的 dataRoot）&gt; 便携探测（exe 旁 data\）&gt; 默认根
/// %LOCALAPPDATA%\ChaJian\。判定结果在会话内冻结——本类实例创建后属性不再变化。
/// 测试与特殊部署可用 <see cref="AppPaths(string)"/> 直接指定根（此时跳过解析逻辑）。
/// </remarks>
public sealed class AppPaths
{
    /// <summary>
    /// 设置锚点文件名（Security/03 §2：固定位于默认根、不随数据根迁移）。
    /// 除既有 dataRoot 键外，扩展通用全局设置键（ui.theme 等，经 Get/SetGlobalSetting 读写；
    /// 写入时保留既有键，应用级偏好因此不随项目库走——项目未打开时同样可读）。
    /// </summary>
    private const string SettingsFileName = "settings.json";

    /// <summary>默认数据根名称（AD-049）。</summary>
    private const string DefaultRootFolderName = "ChaJian";

    /// <summary>便携模式目录名（exe 旁 data\）。</summary>
    private const string PortableFolderName = "data";

    /// <summary>项目名用作目录/文件名的最大长度（Security/03 §3：超长截断）。</summary>
    private const int MaxNameLength = 100;

    /// <summary>Windows 保留设备名（含扩展名形式如 CON.txt 同样保留，Security/03 §3）。</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>本项目识别的项目库扩展名（Database/06 §1：与备份 .chajian.bak 同名不同扩展）。</summary>
    public const string DbExtension = ".chajian";

    /// <summary>当前会话冻结的数据根绝对路径。</summary>
    public string DataRoot { get; }

    /// <summary>项目目录根：&lt;数据根&gt;/projects/。</summary>
    public string ProjectsRoot { get; }

    /// <summary>应用日志目录：&lt;数据根&gt;/logs/。</summary>
    public string LogsRoot { get; }

    /// <summary>瞬态文件目录：&lt;数据根&gt;/tmp/（备份临时件/恢复暂存；不参与备份）。</summary>
    public string TmpRoot { get; }

    /// <summary>
    /// 构造即完成目录骨架创建（Security/03 §1：数据根及子目录由应用按需创建；失败抛异常由启动层引导换目录，不降级）。
    /// </summary>
    /// <param name="dataRoot">数据根绝对路径；传入 null/空白时按 §2 优先级自动解析。</param>
    /// <exception cref="MojingException">目录无法创建时抛 DbOpenFailed（启动即报错引导更换数据目录）。</exception>
    public AppPaths(string? dataRoot = null)
    {
        DataRoot = string.IsNullOrWhiteSpace(dataRoot) ? ResolveDefaultRoot() : Path.GetFullPath(dataRoot);
        ProjectsRoot = Path.Combine(DataRoot, "projects");
        LogsRoot = Path.Combine(DataRoot, "logs");
        TmpRoot = Path.Combine(DataRoot, "tmp");

        try
        {
            // 目录骨架按需创建（幂等）：项目目录在建项目时创建，这里只建根级三目录
            Directory.CreateDirectory(ProjectsRoot);
            Directory.CreateDirectory(LogsRoot);
            Directory.CreateDirectory(TmpRoot);
        }
        catch (Exception ex)
        {
            // 创建失败（权限/只读盘）→ 启动即报错引导更换数据目录，不降级写其他位置（Security/03 §1）
            throw new MojingException(ErrorCode.DbOpenFailed,
                $"无法创建数据目录，请检查磁盘与权限后更换数据目录：{DataRoot}", ex);
        }
    }

    /// <summary>
    /// 按固定优先级解析默认数据根（Security/03 §2）：settings.json 显式设置 &gt; 便携探测 &gt; 默认根。
    /// </summary>
    /// <returns>数据根绝对路径（仅解析，不创建目录）。</returns>
    public static string ResolveDefaultRoot()
    {
        var defaultRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            DefaultRootFolderName);

        // ① 用户显式设置最高：锚点文件固定在默认根、不随数据根迁移；损坏视为无设置回落默认根（写日志提示由调用方承担）
        var explicitRoot = TryReadExplicitRoot(Path.Combine(defaultRoot, SettingsFileName));
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.GetFullPath(explicitRoot);
        }

        // ② 便携探测：exe 旁存在 data\（或可创建）→ 数据根 = <exe目录>\data\（U 盘整体拷贝即迁移）
        var exeDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(exeDir))
        {
            var portableRoot = Path.Combine(exeDir, PortableFolderName);
            if (Directory.Exists(portableRoot))
            {
                return portableRoot;
            }
        }

        // ③ 默认根
        return defaultRoot;
    }

    /// <summary>读取 settings.json 中的用户显式数据根；文件不存在/损坏返回 null（视为无用户设置，不阻断启动）。</summary>
    private static string? TryReadExplicitRoot(string settingsPath)
    {
        try
        {
            if (!File.Exists(settingsPath))
            {
                return null; // 首次运行无此文件视为无用户设置
            }

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (doc.RootElement.TryGetProperty("dataRoot", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return value.GetString();
            }
            return null; // 缺 dataRoot 键视为无设置
        }
        catch (System.Text.Json.JsonException)
        {
            // 非法 JSON：视为无用户设置回落默认根（Security/03 §2：不弹窗阻断启动）
            return null;
        }
        catch (IOException)
        {
            return null; // 读取失败同上处理
        }
    }

    // ============ 全局设置 KV（数据根 settings.json 锚点文件；ui.theme 等应用级偏好） ============

    /// <summary>全局设置读-改-写互斥（Get/SetGlobalSetting 串行化，防并发写回互相覆盖丢键）。</summary>
    private static readonly object GlobalSettingsLock = new();

    /// <summary>settings.json 序列化选项（缩进便于人工排查；字典键原样落盘，允许含点号键名如 ui.theme）。</summary>
    private static readonly System.Text.Json.JsonSerializerOptions GlobalSettingsJsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>settings.json 锚点文件绝对路径（固定默认根，Security/03 §2；不随数据根/便携模式迁移）。</summary>
    private static string SettingsAnchorPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            DefaultRootFolderName, SettingsFileName);

    /// <summary>
    /// 读全局设置键（数据根 settings.json）。键不存在/文件缺失/JSON 损坏/读取失败一律返回 null
    /// （与 <see cref="TryReadExplicitRoot"/> 同"非阻断"精神，启动路径可安全调用）。
    /// 用途：项目库之外的应用级偏好——如 ui.theme 主题键。修复原随项目库 Preference 存储、
    /// 项目未打开时启动读不到的缺陷（遗留待办·GUI 验收轮）。
    /// </summary>
    /// <param name="key">设置键名（如 "ui.theme"）。</param>
    /// <returns>字符串值；无设置返回 null。</returns>
    public static string? GetGlobalSetting(string key)
    {
        lock (GlobalSettingsLock)
        {
            try
            {
                var path = SettingsAnchorPath;
                if (!File.Exists(path))
                {
                    return null; // 首次运行无此文件视为无用户设置
                }

                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(key, out var value) &&
                    value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return value.GetString();
                }
                return null; // 键缺失或非字符串值视为无设置
            }
            catch (System.Text.Json.JsonException)
            {
                return null; // 非法 JSON：视为无用户设置（不弹窗阻断启动，Security/03 §2）
            }
            catch (IOException)
            {
                return null; // 读取失败同上处理
            }
        }
    }

    /// <summary>
    /// 写全局设置键（数据根 settings.json）。读-改-写整体覆盖：先载入既有键（至少保住 dataRoot，
    /// 防止"改数据目录"与"切主题"两个写入口互相抹键），再写目标键落盘。
    /// JSON 损坏时按空对象重建（dataRoot 缺失由解析逻辑回落默认根兜底，本次写入即修复）。
    /// 写失败抛出原始异常，由调用方转译提示（不静默吞掉，Architecture/06 纪律）。
    /// </summary>
    /// <param name="key">设置键名（如 "ui.theme" / "dataRoot"）。</param>
    /// <param name="value">字符串值。</param>
    public static void SetGlobalSetting(string key, string value)
    {
        lock (GlobalSettingsLock)
        {
            var path = SettingsAnchorPath;
            var settings = new Dictionary<string, string>();
            try
            {
                if (File.Exists(path))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                settings[prop.Name] = prop.Value.GetString()!; // 仅保留字符串值键
                            }
                        }
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // 损坏文件：按空对象重建（本次写回即修复；dataRoot 缺失时解析回落默认根，不阻断）
            }

            settings[key] = value; // 目标键覆盖写（新键插入 / 旧键更新）
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(settings, GlobalSettingsJsonOptions));
        }
    }

    /// <summary>
    /// 项目名 → 安全目录/文件名（Security/03 §3 + Development/03 §2）：
    /// 去除 Windows 非法字符与控制字符、去掉结尾空格/点、命中保留名加前缀、超长截断到 100 字符。
    /// </summary>
    /// <param name="name">用户输入项目名。</param>
    /// <returns>清洗后的安全名；输入无有效字符时返回空串（调用方须判空抛 InvalidArgument）。</returns>
    public static string SanitizeProjectName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            // 非法字符 < > : " / \ | ? * 与控制字符一律剔除（路径注入防护）
            if (ch >= ' ' && !Path.GetInvalidFileNameChars().Contains(ch))
            {
                sb.Append(ch);
            }
        }

        var result = sb.ToString().Trim(); // 首尾空白去除
        result = result.TrimEnd('.', ' '); // 结尾空格/点不允许（Windows 目录名约束）

        if (result.Length == 0)
        {
            return string.Empty; // 全部字符被清洗掉 → 交由调用方抛参数错误
        }

        // 保留名检测（取首个点前的主名比对，CON.txt 同样命中保留规则）
        var primary = result.Split('.')[0];
        if (ReservedNames.Contains(primary))
        {
            result = "项目_" + result; // 保留名加前缀避让，保持用户可读
        }

        if (result.Length > MaxNameLength)
        {
            // 超长截断到 100 字符；截断后再清一次结尾点（截断点可能落在点前）
            result = result[..MaxNameLength].TrimEnd('.', ' ');
        }

        return result;
    }

    /// <summary>
    /// 取项目目录（&lt;数据根&gt;/projects/&lt;项目名&gt;/）下各标准子目录/文件路径。
    /// </summary>
    public string GetProjectDirectory(string projectName) => Path.Combine(ProjectsRoot, projectName);

    /// <summary>项目库文件路径：projects/&lt;项目名&gt;/&lt;项目名&gt;.chajian（Security/03 §6 唯一口径）。</summary>
    public string GetProjectDbPath(string projectName)
        => Path.Combine(GetProjectDirectory(projectName), projectName + DbExtension);

    /// <summary>项目附件目录：attachments/（AssetFile.rel_path 相对此目录，Security/03 §4）。</summary>
    public static string GetAttachmentsDirectory(string projectDir) => Path.Combine(projectDir, "attachments");

    /// <summary>项目备份目录：backups/（随项目整体拷贝自洽，Database/06 §1）。</summary>
    public static string GetBackupsDirectory(string projectDir) => Path.Combine(projectDir, "backups");
}
