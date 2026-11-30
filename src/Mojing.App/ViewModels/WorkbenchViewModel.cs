using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mojing.App.Services;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Services;

namespace Mojing.App.ViewModels;

/// <summary>
/// 最近项目列表行 VM：包装 RecentProjectDto 并派生展示字段。
/// Exists=false 时 UI 显示"文件缺失"态并提供移除入口（IProjectService 契约注释，UX/06）。
/// </summary>
public sealed partial class RecentProjectItemViewModel : ObservableObject
{
    /// <param name="dto">数据层最近项目条目（recents.json 登记，LastOpenedUtc 倒序）。</param>
    public RecentProjectItemViewModel(RecentProjectDto dto)
    {
        Name = dto.Name;
        DbPath = dto.DbPath;
        Exists = dto.Exists;
        // 库内/清单统一 ISO-8601 UTC 口径（AD-004）；展示层转本地时间便于作者阅读
        LastOpenedText = dto.LastOpenedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>项目展示名。</summary>
    public string Name { get; }

    /// <summary>库文件绝对路径（项目唯一标识，AD-043）。</summary>
    public string DbPath { get; }

    /// <summary>库文件当前是否存在（实时计算自数据层）。</summary>
    public bool Exists { get; }

    /// <summary>文件缺失标记（列表模板据此显示缺失徽标与移除入口）。</summary>
    public bool IsMissing => !Exists;

    /// <summary>最近打开时间（本地时间文本）。</summary>
    public string LastOpenedText { get; }

    /// <summary>状态徽标文字（非颜色冗余：状态必配文字，UX/02 §15）。</summary>
    public string StateText => Exists ? "可用" : "文件缺失";
}

/// <summary>
/// 项目工作台 VM（所属 Mojing.App/Modules/Workbench，A03 壳归属 + A04 数据；
/// UI/UX 重构专项：首页卡片网格，卡片统计/交互扩展在 Modules/Workbench/WorkbenchViewModel.Cards.cs）。
/// 职责：最近项目列表加载（加载/空/错误三态，UX/06 §1）、新建/打开/删除项目编排。
/// 列表刷新时机（GUI 验收缺陷修复）：服务层 CreateAsync/OpenAsync 成功路径登记 recents.json；
/// 本 VM 在 ①每次切入工作台（壳层 ShowPage→Activate→RefreshAsync）与 ②新建/打开/删除成功后
/// （OpenByPathAsync/DeleteProjectAsync 内 await RefreshAsync）真实重载，保证"登记后 UI 必同步"。
/// 边界：全部业务动作经 IProjectService（Mojing.Data 唯一收口）；本类只做状态编排、
/// 错误转译（MojingException.UserMessage 直出）与壳层上下文同步，禁止直连数据库。
/// </summary>
public partial class WorkbenchViewModel : ObservableObject
{
    private readonly IProjectService _projects; // 项目生命周期服务（Mojing.Data）
    private readonly IDialogService _dialogs;   // 对话框编排收敛口（窗口开合不经 VM）
    private readonly ILogWriter _log;           // 应用日志
    private MainWindowViewModel? _shell;        // 壳层引用（组装根回填，面包屑/状态栏/Toast 依赖）

    /// <param name="projects">项目生命周期服务。</param>
    /// <param name="stats">写作统计服务（卡片统计取数口，仅可读"当前打开项目"；partial 扩展文件使用）。</param>
    /// <param name="dialogs">对话框服务。</param>
    /// <param name="log">应用日志器。</param>
    public WorkbenchViewModel(IProjectService projects, IWritingStatsService stats, IDialogService dialogs, ILogWriter log)
    {
        _projects = projects;
        _stats = stats; // 字段声明在 Modules/Workbench/WorkbenchViewModel.Cards.cs（partial 扩展）
        _dialogs = dialogs;
        _log = log;
        RecentProjects = new ObservableCollection<RecentProjectItemViewModel>();
        _ = LoadRecentAsync(); // 构造即首载（启动进入工作台）；异常在内部转错误态，不上抛
    }

    /// <summary>组装根建立壳层引用（面包屑/状态栏/Toast 依赖；App.xaml.cs 在装配时回填）。</summary>
    public void SetShell(MainWindowViewModel shell) => _shell = shell;

    /// <summary>最近项目列表（按 LastOpenedUtc 倒序，数据层保证）。</summary>
    public ObservableCollection<RecentProjectItemViewModel> RecentProjects { get; }

    /// <summary>加载态：首次载入显示骨架屏（列表布局可预知 → 骨架，UX/06 §2.2）。</summary>
    [ObservableProperty]
    private bool _isLoading;

    /// <summary>空态：recents.json 为空列表（新装软件首次启动）。</summary>
    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>错误态：列表读取失败（L3 横幅 + 重试，UX/06 §2.3）。</summary>
    [ObservableProperty]
    private bool _isError;

    /// <summary>错误横幅文案（MojingException.UserMessage 或通用话术）。</summary>
    [ObservableProperty]
    private string _errorMessage = "";

    /// <summary>正常态：列表有内容可展示。</summary>
    [ObservableProperty]
    private bool _hasList;

    /// <summary>操作互斥标记：打开/新建/删除进行中禁止重复触发（防双击并发）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>载入最近项目列表（GetRecentAsync）：加载 → 正常/空/错误 三态切换（UX/06 §1.1）。</summary>
    [RelayCommand]
    private async Task LoadRecentAsync()
    {
        IsError = false;
        IsLoading = true;
        try
        {
            // 读 recents.json（文件不存在返回空列表；Exists 由数据层实时计算）
            var items = await _projects.GetRecentAsync(CancellationToken.None);
            RecentProjects.Clear();
            foreach (var item in items)
            {
                var itemVm = new RecentProjectItemViewModel(item);
                itemVm.Owner = this; // 卡片命令经 Owner 委托到本 VM（Modules/Workbench/WorkbenchViewModel.Cards.cs）
                RecentProjects.Add(itemVm);
            }
            IsEmpty = RecentProjects.Count == 0;
            HasList = RecentProjects.Count > 0;
            // 卡片统计回放 + 当前项目统计补取（partial 扩展：缓存命中显示真实统计，未命中显示"打开后统计"）
            ApplyCachedStatsToCards();
            _ = TryRefreshCurrentProjectStatsAsync();
        }
        catch (MojingException ex)
        {
            // 业务异常：UserMessage 直接进错误横幅（Architecture/06 异常转译纪律）
            SetError(ex.UserMessage);
            _log.Error("Workbench", "读取最近项目列表失败", ex);
        }
        catch (Exception ex)
        {
            // 非业务异常：给通用话术 + 完整异常链写日志
            SetError("读取最近项目列表失败，请点击重试。");
            _log.Error("Workbench", "读取最近项目列表失败", ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>进入错误态：横幅文案 + 关闭列表/空态（加载与错误不得同时呈现，UX/06 §1.1）。</summary>
    private void SetError(string message)
    {
        ErrorMessage = message;
        IsError = true;
        IsEmpty = false;
        HasList = false;
        RecentProjects.Clear();
    }

    /// <summary>
    /// 公共刷新入口：真实重载最近项目列表（GUI 验收缺陷修复）。
    /// 数据层 ProjectService.CreateAsync/OpenAsync 成功路径均已登记 recents.json（PinRecentAsync），
    /// 本方法负责把登记结果同步到 UI——供壳层每次切入工作台（ShowPage→Activate）与新建/打开成功后调用。
    /// </summary>
    public Task RefreshAsync() => LoadRecentAsync();

    /// <summary>每次切入工作台刷新（真实重载，保持列表与 recents.json 一致；由壳层 ShowPage 调用）。</summary>
    public void Activate() => _ = RefreshAsync();

    /// <summary>顶栏/页头"打开项目…"入口：经文件对话框选择任意 .chajian 项目库后打开。</summary>
    /// <remarks>列表行"打开"命令已随卡片化重构退役：卡片单击经 RecentProjectItemViewModel.OpenSelfCommand
    /// → Owner.OpenCardAsync（Modules/Workbench/WorkbenchViewModel.Cards.cs）委托至 OpenByPathAsync 同一流程。</remarks>
    [RelayCommand]
    private async Task OpenFromFileAsync()
    {
        if (IsBusy)
        {
            return;
        }
        var path = _dialogs.PickProjectDbFile(); // 文件对话框属视图技术细节，收敛在 DialogService
        if (string.IsNullOrEmpty(path))
        {
            return; // 用户取消
        }
        await OpenByPathAsync(path);
    }

    /// <summary>
    /// 打开项目共用流程：OpenAsync（含完整性校验与迁移）→ 壳层上下文同步 → Toast → 列表刷新。
    /// MojingException 的 UserMessage 经 Toast 呈现（L2 失败级，UX/06 §2.3）。
    /// </summary>
    private async Task OpenByPathAsync(string dbPath)
    {
        IsBusy = true;
        try
        {
            var info = await _projects.OpenAsync(dbPath, CancellationToken.None);
            _shell?.UpdateProjectContext(info.Name); // 顶栏/状态栏/面包屑同步
            _shell?.ShowToast($"已打开项目「{info.Name}」");
            // 卡片统计装载（partial 扩展）：打开成功后聚合一次真实统计入缓存，刷新后卡片即可展示
            await LoadCardStatsForOpenProjectAsync(dbPath);
            await RefreshAsync();                    // 打开成功立即刷新列表（服务层 OpenAsync 已 PinRecent 登记时间，重载更新排序）
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            _log.Error("Workbench", $"打开项目失败：{dbPath}", ex);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("打开项目失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("Workbench", $"打开项目失败：{dbPath}", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 新建项目：名称表单对话框内完成 CreateAsync（重名/非法字符由数据层校验并在对话框内提示）；
    /// 创建成功后自动打开，进入"已打开项目"状态（状态栏/面包屑随之更新）。
    /// </summary>
    [RelayCommand]
    private async Task NewProjectAsync()
    {
        if (IsBusy)
        {
            return;
        }
        var result = _dialogs.ShowNewProjectDialog();
        if (!result.Confirmed || result.Project is null)
        {
            return; // 用户取消；创建失败的原因已在对话框内展示（UserMessage）
        }
        await OpenByPathAsync(result.Project.DbPath);
    }

    /// <summary>
    /// 删除项目：输入项目名模态确认（危险操作矩阵，Architecture/06 §5）→ DeleteAsync。
    /// 删除的是当前打开项目时，同步复位壳层上下文（ProjectService 已内部关闭连接）。
    /// </summary>
    [RelayCommand]
    private async Task DeleteProjectAsync(RecentProjectItemViewModel? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }
        var confirmed = _dialogs.ShowDeleteProjectDialog(item.Name, item.DbPath);
        if (!confirmed)
        {
            return;
        }
        IsBusy = true;
        try
        {
            await _projects.DeleteAsync(item.DbPath, CancellationToken.None); // 删库+attachments+backups（路径校验防穿越）
            // 卡片统计缓存同步失效（partial 扩展）：被删项目的快照不再有效，当前路径标记复位
            _cardStatsCache.Remove(item.DbPath);
            if (string.Equals(_currentDbPath, item.DbPath, StringComparison.OrdinalIgnoreCase))
            {
                _currentDbPath = null;
            }
            if (_shell is not null && string.Equals(_shell.CurrentProjectName, item.Name, StringComparison.Ordinal))
            {
                _shell.ResetProjectContext(); // 删除的是当前项目：顶栏/状态栏复位为"未打开项目"
            }
            _shell?.ShowToast($"项目「{item.Name}」已删除。", ToastLevel.Warning);
            await LoadRecentAsync();
        }
        catch (MojingException ex)
        {
            _shell?.ShowToast(ex.UserMessage, ToastLevel.Error);
            _log.Error("Workbench", $"删除项目失败：{item.Name}", ex);
        }
        catch (Exception ex)
        {
            _shell?.ShowToast("删除项目失败，请查看日志后重试。", ToastLevel.Error);
            _log.Error("Workbench", $"删除项目失败：{item.Name}", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 缺失条目"移除"入口已升级为真实 RemoveRecentAsync 流程（UI/UX 重构专项）：
    /// 命令实现迁移至 Modules/Workbench/WorkbenchViewModel.Cards.cs（RemoveCardAsync，
    /// 经卡片 VM 的 RemoveSelfCommand 触发：确认弹窗 → RemoveRecentAsync → Toast → 重载）。
    /// </summary>
}
