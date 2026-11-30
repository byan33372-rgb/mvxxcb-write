using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Services;
using Mojing.App.ViewModels;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;
using Mojing.Data.Storage;

namespace Mojing.App.Modules.Settings;

/// <summary>
/// 编辑器字体下拉项 VM：字体名 + 是否安装标注（UX/03 §17：字体未安装项标注"未安装"并静默回退，UX/02 §6）。
/// </summary>
/// <param name="displayName">显示名（中文俗称）。</param>
/// <param name="familyName">写入 Preference 的字体族名（与 DesignTokens 回退链写法一致）。</param>
public sealed record EditorFontOption(string DisplayName, string FamilyName)
{
    /// <summary>是否已安装（按 SystemFontFamilies 精确名匹配；未安装项在下拉文案后缀标注）。</summary>
    public bool IsInstalled { get; } = IsFontInstalled(FamilyName);

    /// <summary>下拉显示文本（未安装项追加标注）。</summary>
    public string DisplayText => IsInstalled ? DisplayName : $"{DisplayName}（未安装）";

    /// <summary>按字体族名检测本机是否安装（对齐 UX/02 §6 按名回退规则）。</summary>
    private static bool IsFontInstalled(string familyName)
    {
        // FontFamily.Display 走回退链会掩盖缺失，这里按第一个族名做精确存在性检测
        var primary = familyName.Split(',')[0].Trim('\'', ' ');
        return Fonts.SystemFontFamilies.Any(f =>
            string.Equals(f.Source, primary, StringComparison.OrdinalIgnoreCase) ||
            f.FamilyNames.Values.Any(v => string.Equals(v, primary, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>数值型设置选项（字号/行距/页宽/自动保存间隔共用）：值文本 + 显示文本。</summary>
public sealed record SettingOptionViewModel(string Value, string DisplayText);

/// <summary>快捷键速查表条目（静态登记，UX/05；不承载按键逻辑）。</summary>
public sealed record ShortcutItemViewModel(string Keys, string Action);

/// <summary>
/// 软件设置 VM（所属 Mojing.App/Modules/Settings，M3/M5 任务项 3，UX/03 §17）。
/// 职责：编辑器字体族/字号/行距/页宽/自动保存间隔的 Preference 读写（editor.* 键域）、
/// 外观主题切换（ui.theme：浅色/深色，经 ThemeManager 热切换）、数据目录展示与"更改"（写 settings.json 后提示重启）、快捷键速查表。
/// 键域与消费点（重要注释，A08 审查点）：
///   editor.autosave_debounce_ms ——【已消费】WritingDeskViewModel.ReadAutosavePreferenceAsync（本页写值时同步写此键使设置即时生效）；
///   editor.autosaveInterval ——【写入待消费】本页按任务口径登记秒值；消费点 = 后续统一设置读取层；
///   editor.fontFamily / editor.fontSize ——【已消费】WritingDeskViewModel.ApplyEditorAppearancePreferenceAsync 激活时读取；
///   editor.lineSpacing / editor.pageWidth ——【已消费】同上（NovelTextEditor.EditorLineSpacing/PageWidth DP；保存后下次进入写作台生效）；
///   ui.theme ——【已消费】App 启动装载 + 本页切换即热切换（ThemeManager 挂载/摘除深色字典）；
///     存储已改为数据根 settings.json 全局键（AppPaths.Get/SetGlobalSetting），不再随项目库 Preference——
///     项目未打开时启动也能正确恢复主题（遗留待办·GUI 验收轮修复）。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    /// <summary>settings.json 锚点文件固定位于默认根（Security/03 §2：锚点不随数据根迁移）。</summary>
    private static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaJian");

    private readonly IPreferenceService _preferences;   // 设置 KV 服务（Preference 表；项目内设置）
    private readonly AppPaths _paths;                   // 数据根（展示与"更改"判定）
    private readonly IDialogService _dialogs;           // 对话框编排收敛口
    private readonly ILogWriter _log;                   // 应用日志
    private MainWindowViewModel? _shell;                // 壳层引用（组装根回填）
    private bool _suppressOptionWrite;                  // 激活装载回填时抑制"选中即写库"

    /// <param name="preferences">设置 KV 服务。</param>
    /// <param name="paths">数据根提供方。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public SettingsViewModel(IPreferenceService preferences, AppPaths paths, IDialogService dialogs, ILogWriter log)
    {
        _preferences = preferences;
        _paths = paths;
        _dialogs = dialogs;
        _log = log;

        // 字体下拉（本地枚举四个中文常用族；未安装项标注并禁选，UX/03 §17 错误态）
        FontOptions = new ObservableCollection<EditorFontOption>
        {
            new("微软雅黑", "Microsoft YaHei UI"),
            new("宋体", "宋体"),
            new("楷体", "楷体"),
            new("等线", "等线"),
        };

        // 编辑器参数档位（SettingOptionViewModel：Value 为写库文本）
        FontSizeOptions = MakeOptions(("14", "14 px"), ("16", "16 px"), ("17", "17 px（默认）"), ("18", "18 px"), ("20", "20 px"), ("22", "22 px"));
        LineSpacingOptions = MakeOptions(("1.5", "1.5 倍"), ("1.75", "1.75 倍"), ("2.0", "2.0 倍"));
        PageWidthOptions = MakeOptions(("680", "680 px"), ("760", "760 px（默认）"), ("860", "860 px"), ("1000", "1000 px"));
        AutosaveOptions = MakeOptions(("0", "仅手动保存"), ("3", "3 秒"), ("5", "5 秒（默认）"), ("10", "10 秒"), ("30", "30 秒"));

        // 快捷键速查表（静态登记，UX/05；与 MainWindow.InputBindings / WritingDesk InputBindings 一致）
        Shortcuts = new ObservableCollection<ShortcutItemViewModel>
        {
            new("Ctrl+1 ~ Ctrl+8", "切换一级导航（工作台/写作台/批注/素材参考/设定库/时间线/剧情规划/统计与进度）"),
            new("Ctrl+S", "保存当前章节正文并创建手动版本快照"),
            new("Ctrl+F", "打开查找浮层"),
            new("Ctrl+H", "打开替换浮层"),
            new("Ctrl+Alt+M", "为选中文字添加批注"),
            new("F11", "进入/退出沉浸写作"),
            new("Esc", "逐级退出（浮层 → 沉浸模式）"),
            new("Ctrl+Shift+F", "全局搜索（12 域聚合检索，点击结果跳转真实位置）"),
        };
    }

    /// <summary>组装根建立壳层引用（Toast 依赖）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    // ============ 选项集合 ============

    /// <summary>编辑器字体下拉项（微软雅黑/宋体/楷体/等线；未安装项标注）。</summary>
    public ObservableCollection<EditorFontOption> FontOptions { get; }

    /// <summary>字号档位。</summary>
    public ObservableCollection<SettingOptionViewModel> FontSizeOptions { get; }

    /// <summary>行距档位（editor.lineSpacing，消费点待编辑器渲染接入）。</summary>
    public ObservableCollection<SettingOptionViewModel> LineSpacingOptions { get; }

    /// <summary>页宽档位（editor.pageWidth，消费点待 WritingDeskView 页宽绑定接入）。</summary>
    public ObservableCollection<SettingOptionViewModel> PageWidthOptions { get; }

    /// <summary>自动保存间隔档位（秒；0 = 仅手动）。</summary>
    public ObservableCollection<SettingOptionViewModel> AutosaveOptions { get; }

    /// <summary>快捷键速查表。</summary>
    public ObservableCollection<ShortcutItemViewModel> Shortcuts { get; }

    // ============ 选中态（选中即写库，无保存按钮——UX/03 §17 即时生效精神） ============

    /// <summary>当前编辑器字体族。</summary>
    [ObservableProperty]
    private EditorFontOption? _selectedFont;

    /// <summary>当前字号档位。</summary>
    [ObservableProperty]
    private SettingOptionViewModel? _selectedFontSize;

    /// <summary>当前行距档位。</summary>
    [ObservableProperty]
    private SettingOptionViewModel? _selectedLineSpacing;

    /// <summary>当前页宽档位。</summary>
    [ObservableProperty]
    private SettingOptionViewModel? _selectedPageWidth;

    /// <summary>当前自动保存间隔档位（0 = 仅手动）。</summary>
    [ObservableProperty]
    private SettingOptionViewModel? _selectedAutosave;

    /// <summary>选中字体变化 → 写 editor.fontFamily。</summary>
    partial void OnSelectedFontChanged(EditorFontOption? value)
    {
        if (!_suppressOptionWrite && value is not null)
        {
            _ = WritePreferenceAsync("editor.fontFamily", value.FamilyName, "编辑器字体");
        }
    }

    /// <summary>选中字号变化 → 写 editor.fontSize（消费点：WritingDeskViewModel.EditorFontSizePx）。</summary>
    partial void OnSelectedFontSizeChanged(SettingOptionViewModel? value)
    {
        if (!_suppressOptionWrite && value is not null)
        {
            _ = WritePreferenceAsync("editor.fontSize", value.Value, "编辑器字号");
        }
    }

    /// <summary>选中行距变化 → 写 editor.lineSpacing（写入待消费，见类头键域注释）。</summary>
    partial void OnSelectedLineSpacingChanged(SettingOptionViewModel? value)
    {
        if (!_suppressOptionWrite && value is not null)
        {
            _ = WritePreferenceAsync("editor.lineSpacing", value.Value, "编辑器行距");
        }
    }

    /// <summary>选中页宽变化 → 写 editor.pageWidth（写入待消费，见类头键域注释）。</summary>
    partial void OnSelectedPageWidthChanged(SettingOptionViewModel? value)
    {
        if (!_suppressOptionWrite && value is not null)
        {
            _ = WritePreferenceAsync("editor.pageWidth", value.Value, "编辑器页宽");
        }
    }

    /// <summary>
    /// 选中自动保存间隔变化 → 写 editor.autosaveInterval（秒，任务口径登记键）
    /// 并同步写 editor.autosave_debounce_ms（毫秒）——后者是写作台的真实消费键（WritingDeskViewModel.ReadAutosavePreferenceAsync），
    /// 双键同步避免"写了不生效"的假设置。
    /// </summary>
    partial void OnSelectedAutosaveChanged(SettingOptionViewModel? value)
    {
        if (_suppressOptionWrite || value is null)
        {
            return;
        }
        if (int.TryParse(value.Value, out var seconds) && seconds >= 0)
        {
            _ = WriteAutosaveAsync(seconds);
        }
    }

    // ============ 外观主题（UX/02 §5：浅色默认，深色经 DesignTokens.Dark.xaml 运行时热切换） ============

    /// <summary>
    /// 是否深色主题（外观单选 浅色/深色 的绑定态）：切换即 ThemeManager 热切换全窗口资源
    /// 并写 ui.theme（light/dark）到数据根 settings.json 全局键（AppPaths.SetGlobalSetting）——
    /// 主题偏好属应用级设置，不再随项目库 Preference 保存，项目未打开/重启后均能正确恢复
    /// （遗留待办·GUI 验收轮修复）。
    /// </summary>
    [ObservableProperty]
    private bool _isDarkTheme;

    /// <summary>主题切换 → 换令牌字典 + 重建主窗口（全界面立即换色）+ 写全局 settings.json + 反馈（回填期由 _suppressOptionWrite 抑制）。</summary>
    partial void OnIsDarkThemeChanged(bool value)
    {
        if (_suppressOptionWrite)
        {
            return;
        }
        ThemeManager.ApplyWithWindowRefresh(value ? ThemeManager.Dark : ThemeManager.Light); // 立即换色（无需重启）
        _log.Info("Settings", $"主题切换：{(value ? "深色" : "浅色")}（主窗口已重建）");
        _shell?.ShowToast($"已切换到{(value ? "深色" : "浅色")}主题。");
        WriteThemeGlobal(value);
    }

    /// <summary>写 ui.theme 到数据根 settings.json 全局键（失败 Toast 提示但不回退界面：会话内主题已生效，重启后按全局值恢复）。</summary>
    private void WriteThemeGlobal(bool dark)
    {
        try
        {
            AppPaths.SetGlobalSetting("ui.theme", dark ? ThemeManager.Dark : ThemeManager.Light); // 全局键覆盖写（保留 dataRoot 等既有键）
        }
        catch (Exception ex)
        {
            // 写失败不影响本次会话换色；写日志留证 + Toast 提示（不静默吞异常，Architecture/06）
            _log.Error("Settings", "主题偏好保存失败（settings.json）", ex);
            _shell?.ShowToast("主题已切换，但偏好保存失败，请查看日志后重试。", ToastLevel.Warning);
        }
    }

    // ============ 数据目录 ============

    /// <summary>当前数据根绝对路径（AppPaths 冻结值）。</summary>
    public string DataRootText => _paths.DataRoot;

    /// <summary>数据根判定说明（与启动诊断行同口径；判定权威在 AppPaths.ResolveDefaultRoot）。</summary>
    public string DataRootModeText => DescribeRootMode();

    /// <summary>数据根说明（settings.json 唯一键：dataRoot；修改重启生效）。</summary>
    public string DataRootHint => "数据根决定 projects / logs / backups 的存放位置。更改后需重启软件生效。";

    /// <summary>
    /// 复述数据根判定结果（与 App.DescribeRootMode 同口径；设置页只读展示，不改判定逻辑）。
    /// </summary>
    private static string DescribeRootMode()
    {
        var resolved = AppPaths.ResolveDefaultRoot();
        var portable = Path.Combine(AppContext.BaseDirectory, "data");
        if (string.Equals(resolved, portable, StringComparison.OrdinalIgnoreCase))
        {
            return "便携模式（exe 旁 data/）";
        }
        if (string.Equals(resolved, DefaultRoot, StringComparison.OrdinalIgnoreCase))
        {
            return "默认根";
        }
        return "用户显式设置（settings.json dataRoot）";
    }

    /// <summary>
    /// "更改"数据目录：输入绝对路径 → 校验可写 → 写默认根 settings.json 的 dataRoot 键 → 提示重启生效。
    /// 统一经 AppPaths.SetGlobalSetting 读-改-写（Security/03 §2 锚点文件约定；JSON 格式禁止注释），
    /// 写入时保留 settings.json 内其他全局键（如 ui.theme），避免改目录时把主题偏好抹掉。
    /// </summary>
    [RelayCommand]
    private void ChangeDataRoot()
    {
        var prompt = _dialogs.ShowPrompt("更改数据目录", "新数据根绝对路径（留空取消）", _paths.DataRoot);
        if (!prompt.Confirmed || string.IsNullOrWhiteSpace(prompt.Value))
        {
            return;
        }
        var target = prompt.Value.Trim().Trim('"');
        try
        {
            if (!Path.IsPathRooted(target))
            {
                _shell?.ShowToast("请输入绝对路径（如 D:\\茶间数据）。", ToastLevel.Warning);
                return;
            }
            Directory.CreateDirectory(target); // 预创建校验可写：失败即拒绝写入（Security/03 §1 引导换目录）
            AppPaths.SetGlobalSetting("dataRoot", target); // 全局键写回（保留既有键；锚点路径与读写由 AppPaths 唯一口径）
            _shell?.ShowToast($"数据目录已写入：{target}\n请重启软件后生效。", ToastLevel.Info);
            _log.Info("Settings", $"数据根已更改并写入 settings.json：{target}");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("写入数据目录设置失败：请检查路径权限后重试。", ToastLevel.Error);
            _log.Error("Settings", "写入 settings.json 失败", ex);
        }
    }

    // ============ 激活装载 ============

    /// <summary>每次切入设置页调用：读取 editor.* 各键回填选中态（缺省值与写入档位一致）。</summary>
    public async Task ActivateAsync()
    {
        _suppressOptionWrite = true; // 回填期间抑制选中联动写库（避免"打开页面即覆盖"）
        try
        {
            var family = await _preferences.GetAsync("editor.fontFamily", CancellationToken.None);
            SelectedFont = FontOptions.FirstOrDefault(f => f.FamilyName == family && f.IsInstalled)
                ?? FontOptions.FirstOrDefault(f => f.IsInstalled) ?? FontOptions[0];

            SelectedFontSize = PickOption(FontSizeOptions, await _preferences.GetAsync("editor.fontSize", CancellationToken.None));
            SelectedLineSpacing = PickOption(LineSpacingOptions, await _preferences.GetAsync("editor.lineSpacing", CancellationToken.None));
            SelectedPageWidth = PickOption(PageWidthOptions, await _preferences.GetAsync("editor.pageWidth", CancellationToken.None));

            // 自动保存间隔：优先读任务口径秒键；缺省回读消费键毫秒值换算（历史数据兼容）
            var secondsRaw = await _preferences.GetAsync("editor.autosaveInterval", CancellationToken.None);
            if (secondsRaw is null)
            {
                var msRaw = await _preferences.GetAsync("editor.autosave_debounce_ms", CancellationToken.None);
                if (int.TryParse(msRaw, out var ms))
                {
                    secondsRaw = (ms / 1000).ToString();
                }
            }
            SelectedAutosave = PickOption(AutosaveOptions, secondsRaw);

            // 外观主题回显（ui.theme：light/dark）——读数据根 settings.json 全局键（AppPaths.GetGlobalSetting，
            // 与启动装载/切换写入同源；读取失败返回 null 保持当前 ThemeManager 会话状态）
            var theme = AppPaths.GetGlobalSetting("ui.theme");
            if (theme is not null)
            {
                IsDarkTheme = string.Equals(theme, ThemeManager.Dark, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Settings", "读取编辑器设置失败", ex);
        }
        finally
        {
            _suppressOptionWrite = false;
        }
    }

    /// <summary>按值文本回选档位；未命中（含首次无设置）回落默认档（档位集合中含"（默认）"者，否则首项）。</summary>
    private static SettingOptionViewModel? PickOption(ObservableCollection<SettingOptionViewModel> options, string? value)
        => value is null
            ? options.FirstOrDefault(o => o.DisplayText.Contains("默认")) ?? options.FirstOrDefault()
            : options.FirstOrDefault(o => o.Value == value) ?? options.FirstOrDefault(o => o.DisplayText.Contains("默认")) ?? options.FirstOrDefault();

    /// <summary>档位集合构建（SettingOptionViewModel 列表便捷构造）。</summary>
    private static ObservableCollection<SettingOptionViewModel> MakeOptions(params (string Value, string Text)[] items)
    {
        var list = new ObservableCollection<SettingOptionViewModel>();
        foreach (var (value, text) in items)
        {
            list.Add(new SettingOptionViewModel(value, text));
        }
        return list;
    }

    /// <summary>写单键并 Toast 反馈（失败仅日志+Toast，不阻断页面）。</summary>
    private async Task WritePreferenceAsync(string key, string value, string label)
    {
        try
        {
            await _preferences.SetAsync(key, value, CancellationToken.None);
            _log.Info("Settings", $"设置已保存：{key}={value}");
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast($"{label}保存失败：{ex.UserMessage}", ToastLevel.Error);
        }
        catch (Exception ex)
        {
            _log.Error("Settings", $"设置保存失败：{key}", ex);
            _shell?.ShowToast($"{label}保存失败，请查看日志后重试。", ToastLevel.Error);
        }
    }

    /// <summary>自动保存双键写入（见 OnSelectedAutosaveChanged 注释；消费键毫秒值 + 任务口径登记键秒值）。</summary>
    private async Task WriteAutosaveAsync(int seconds)
    {
        // ① 消费键：editor.autosave_debounce_ms（WritingDeskViewModel.ReadAutosavePreferenceAsync 实际读取）
        await WritePreferenceAsync("editor.autosave_debounce_ms", (seconds * 1000).ToString(), "自动保存间隔");
        // ② 任务口径登记键：editor.autosaveInterval（秒；0=仅手动），消费点见类头键域注释
        await WritePreferenceAsync("editor.autosaveInterval", seconds.ToString(), "自动保存间隔（登记键）");
    }
}
