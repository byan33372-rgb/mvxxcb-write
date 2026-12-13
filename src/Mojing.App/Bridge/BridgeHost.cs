using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Mojing.Core.Diagnostics;
using Mojing.Data.Storage;
using System.Windows;

namespace Mojing.App.Bridge;

/// <summary>
/// WebView2 宿主初始化器（AD-076 架构迁移 + AD-078 Bridge 安全规范；所属 Mojing.App/Bridge）。
/// 职责：
///   1) 虚拟主机映射：SetVirtualHostNameToFolderMapping("app.local", 前端产物目录, Allow)——
///      前端经 https://app.local/ 只能读到打包产物（禁 file:// 与外部源）；
///   2) WebMessage 协议：不使用 AddHostObjectToScript（暴露面过宽，AD-078 禁宽泛宿主暴露）——
///      前端 window.chrome.webview.postMessage({id,method,params}) → WebMessageReceived →
///      BridgeDispatcher 白名单分发 → PostWebMessageAsJson({id,result,error}) 回送；
///   3) 导航管控：NavigationStarting 只放行 https://app.local/*，其余一律取消并记日志；
///   4) 发布配置禁开发者工具、禁默认右键菜单；新窗口请求一律取消（防弹窗/外链逃逸）；
///   5) 占位兜底：frontend/dist 不存在（并行前端 Agent 未完成）时写入内置最小占位页，保证宿主可启动。
/// </summary>
public sealed class BridgeHost
{
    /// <summary>前端产物候选根（从 exe 目录向上探测 frontend/dist；均未命中走占位页）。</summary>
    private const string FrontendDistRelative = "frontend/dist";

    /// <summary>WebView2 用户数据目录与占位页所在的数据根子目录名。</summary>
    private const string WebView2RootName = "webview2";

    /// <summary>词条图片等本地附件虚拟主机名（批次 5）：前端经 https://assets.local/&lt;relPath&gt; 只读显示。</summary>
    public const string AssetHostName = "assets.local";

    private readonly ILogWriter _log;
    private readonly AppPaths _paths;
    private readonly BridgeDispatcher _dispatcher;

    /// <summary>初始化后可用：CoreWebView2 实例（事件推送通道的发送端；未初始化前为 null）。</summary>
    private CoreWebView2? _core;

    /// <summary>事件推送序列化选项（批次 2 事件通道）：载荷键 camelCase + 枚举字符串，与前端 TS 契约对齐。</summary>
    private static readonly JsonSerializerOptions EventJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>初始化后可用：实际映射的本地目录（frontend/dist 或占位页目录）。</summary>
    public string ContentRoot { get; private set; } = string.Empty;

    /// <summary>WebView2 用户数据目录（v0.7.8：侧栏 WebView2 共用，并入同一浏览器进程）。</summary>
    public string UserDataFolder { get; private set; } = string.Empty;

    /// <summary>初始化后可用：宿主起始导航 URI（https://app.local/index.html）。</summary>
    public Uri StartUri { get; private set; } = new("https://app.local/index.html");

    /// <param name="log">日志写入器（构造注入，模块名 Bridge）。</param>
    /// <param name="paths">数据根路径（构造注入；用户数据目录/占位页落在数据根 webview2/ 下）。</param>
    /// <param name="dispatcher">Bridge 分发器（构造注入；WebMessageReceived 回调入口）。</param>
    public BridgeHost(ILogWriter log, AppPaths paths, BridgeDispatcher dispatcher)
    {
        _log = log;
        _paths = paths;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// 初始化 WebView2 环境、安全策略、虚拟主机映射与 WebMessage 回路，并导航到起始页。
    /// 完成后写日志"WebView2 宿主初始化完成"（启动冒烟验证锚点）。
    /// </summary>
    /// <param name="webView">宿主窗口中的 WebView2 控件（由 HostWindow 提供）。</param>
    public async Task InitializeAsync(WebView2 webView)
    {
        // ---- 用户数据目录：数据根 webview2/user-data（避免落在 exe 旁或 AppData 默认位） ----
        var webview2Root = Path.Combine(_paths.DataRoot, WebView2RootName);
        var userDataFolder = Path.Combine(webview2Root, "user-data");
        Directory.CreateDirectory(userDataFolder);
        UserDataFolder = userDataFolder;

        // ---- 内容根探测：frontend/dist 存在则映射之；否则写入内置占位页兜底 ----
        ContentRoot = ResolveFrontendDist() ?? EnsurePlaceholderPage(webview2Root);

        // ---- 环境创建：显式指定用户数据目录（多进程隔离，卸载不留 AppData 垃圾） ----
        // v1.0.17：浏览器磁盘缓存上限 50MB（数据根内 webview2 目录此前的无界增长点）
        var envOptions = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--disk-cache-size=52428800",
        };
        var environment = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder,
            options: envOptions).ConfigureAwait(true);
        await webView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);
        var core = webView.CoreWebView2;
        _core = core; // 事件推送通道发送端就绪（PushEvent/PushNavigation 自此可用）

        // ---- 虚拟主机映射（AD-076）：前端静态资源经 https://app.local/ 只读访问 ----
        core.SetVirtualHostNameToFolderMapping(
            BridgeDispatcher.VirtualHostName,
            ContentRoot,
            CoreWebView2HostResourceAccessKind.Allow);

        // ---- 项目附件虚拟主机（批次 5）：必须在本页导航前映射，映射后新文档才可见 ----
        // 映射项目根目录（<数据根>/projects）而非单项目 attachments——项目要到运行期才打开，
        // 而实测 WebView2 对“页面加载后再新增的虚拟主机”不生效（ERR_NAME_NOT_RESOLVED），
        // 故启动时固定映射 projects 根；前端按 <项目目录名>/attachments/<relPath> 取图。
        var projectsRoot = Path.Combine(_paths.DataRoot, "projects");
        Directory.CreateDirectory(projectsRoot);
        MapAssetRootCore(core, projectsRoot);

        // ---- 导航管控（AD-078）：只放行 app.local 虚拟主机，外链/文件协议一律取消 ----
        core.NavigationStarting += OnNavigationStarting;

        // ---- 新窗口一律取消（防 window.open 外逃；webview 内 target=_blank 同样被拦截） ----
        core.NewWindowRequested += (_, e) =>
        {
            _log.Warn("Bridge", $"新窗口请求已拦截：{SanitizeUrl(e.Uri)}");
            e.Handled = true;
        };

        // ---- WebMessage 回路：{id,method,params} 进 → 白名单分发 → {id,result,error} 出 ----
        core.WebMessageReceived += OnWebMessageReceived;

        // ---- 安全设置：发布配置禁开发者工具；两态均禁默认右键菜单（缩小攻击面） ----
        var settings = core.Settings;
#if DEBUG
        settings.AreDevToolsEnabled = true; // Debug 保留 DevTools 便于 Bridge 联调
#else
        settings.AreDevToolsEnabled = false; // 发布禁开发者工具（任务安全要求）
#endif
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        // v1.0.9：启用 WebView2 非客户区转发——CSS app-region: drag（顶栏拖动）依赖此开关，
        // 默认关闭时 app-region 完全不生效（物理鼠标拖动失效根因）。
        settings.IsNonClientRegionSupportEnabled = true;

        // ---- 渲染进程崩溃兜底：留证后不静默（宿主窗口仍可展示失败态） ----
        core.ProcessFailed += (_, e) =>
            _log.Error("Bridge", $"WebView2 进程失败：{e.ProcessFailedKind}", null);

        // ---- 起始导航：虚拟主机映射下的 index.html ----
        webView.Source = StartUri;

        _log.Info("Bridge", $"WebView2 宿主初始化完成：内容根={ContentRoot}，起始页={StartUri}");
    }

    /// <summary>宿主窗口关闭时调用：通知分发器取消全部在途请求。</summary>
    public void Shutdown() => _dispatcher.Shutdown();

    // =====================================================================================
    // 事件推送通道（批次 2：宿主 → React 单向事件）
    // =====================================================================================

    /// <summary>
    /// 推送一条宿主事件给前端（批次 2 事件通道核心）。
    /// 协议：{kind:'event', name, payload}（frontend/src/bridge/bridgeClient.ts 已按 kind 分发事件总线）。
    /// 线程安全：可从任意线程调用——内部经 UI Dispatcher 调度回 UI 线程后再 PostWebMessageAsJson
    /// （WebView2 线程亲和）；WebView2 未就绪或已失效时静默丢弃并留证（事件属增强通道，不阻断业务）。
    /// </summary>
    /// <param name="name">事件名（如 ChapterSaved / MaterialChanged / app.navigate）。</param>
    /// <param name="payload">载荷对象（序列化键 camelCase，枚举转字符串）。</param>
    public void PushEvent(string name, object? payload)
    {
        var core = _core;
        if (core is null)
        {
            return; // WebView2 未初始化（启动早期事件）：无接收端，丢弃即可
        }
        var json = JsonSerializer.Serialize(new EventEnvelope("event", name, payload), EventJsonOptions);
        var uiDispatcher = Application.Current?.Dispatcher;
        if (uiDispatcher is null)
        {
            return; // 应用已退出（Application 为 null）：无处投递，丢弃
        }
        _ = uiDispatcher.InvokeAsync(() =>
        {
            try
            {
                core.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                // WebView2 已失效（窗口关闭/渲染进程崩溃）：留证后放弃本条事件
                _log.Warn("Bridge", $"事件推送失败（WebView2 可能已关闭）：{name}，{ex.Message}");
            }
        });
    }

    /// <summary>
    /// WPF→JS 路由反向通知（批次 2 路由级混合架构）：宿主/WPF 侧发起导航时，
    /// 以事件 'app.navigate'（payload {page}）通知 React HashRouter 同步跳转对应路由。
    /// </summary>
    public void PushNavigation(string page) => PushEvent("app.navigate", new { page });

    /// <summary>事件信封（序列化为 {kind, name, payload}；kind 恒为 'event'，前端按此判别事件与响应）。</summary>
    private sealed record EventEnvelope(string Kind, string Name, object? Payload);

    /// <summary>日志脱敏：URL 截断（防超长查询串刷爆日志；日志红线：不落正文内容）。</summary>
    private static string SanitizeUrl(string url)
        => url.Length <= 120 ? url : url[..120] + "…";

    // =====================================================================================
    // 事件回调
    // =====================================================================================

    /// <summary>导航启动拦截：只放行 https://app.local/*；其余（外链/file://等）取消并记日志。</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri.StartsWith($"https://{BridgeDispatcher.VirtualHostName}/", StringComparison.OrdinalIgnoreCase)
            || e.Uri.StartsWith($"http://{BridgeDispatcher.VirtualHostName}/", StringComparison.OrdinalIgnoreCase))
        {
            return; // 白名单虚拟主机内导航放行
        }
        _log.Warn("Bridge", $"非法导航已拦截：{SanitizeUrl(e.Uri)}");
        e.Cancel = true;
    }

    /// <summary>
    /// WebMessage 接收回调：原文 JSON 交 BridgeDispatcher 白名单分发，响应 PostWebMessageAsJson 回送。
    /// 分发在后台执行（不阻塞 UI 线程），回送经 UI Dispatcher 调度回 UI 线程（WebView2 线程亲和）。
    /// </summary>
    /// <summary>
    /// v1.0.10 窗口控制快路径解析：拖拽 begin/move/end 与窗控三钮必须零延迟——
    /// 走异步分发链（Task.Run→HandleMessageAsync→事件→BeginInvoke）实测产生 ~50-100ms 拖拽迟滞。
    /// 本方法在 UI 线程（WebMessageReceived 本身就发于 UI 线程）同步识别并派发。
    /// </summary>
    private static bool TryFastWindowControl(string rawJson, out string action, out int x, out int y)
    {
        action = string.Empty; x = 0; y = 0;
        try
        {
            using var outer = System.Text.Json.JsonDocument.Parse(rawJson);
            var root = outer.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.String)
                root = System.Text.Json.JsonDocument.Parse(root.GetString()).RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!root.TryGetProperty("method", out var m) || m.ValueKind != System.Text.Json.JsonValueKind.String) return false;
            var method = m.GetString();
            if (method != "App.WindowDragBegin" && method != "App.WindowDragMoveTo" && method != "App.WindowDragEnd"
                && method != "App.WindowMaximizeToggle" && method != "App.WindowMinimize" && method != "App.WindowClose")
                return false;
            action = method;
            if (root.TryGetProperty("params", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (p.TryGetProperty("x", out var xe) && xe.ValueKind == System.Text.Json.JsonValueKind.Number) x = xe.GetInt32();
                if (p.TryGetProperty("y", out var ye) && ye.ValueKind == System.Text.Json.JsonValueKind.Number) y = ye.GetInt32();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var requestJson = e.WebMessageAsJson; // 已 JSON 转义的原始消息文本
        var core = (CoreWebView2)sender!;      // 事件由 CoreWebView2 引发（WPF 包装层转发）
        var uiDispatcher = Application.Current?.Dispatcher;

        // v1.0.10 快路径：窗口控制零延迟——同步 HandleMessageAsync（内部方法全同步执行，
        // 事件在 UI 线程直达 HostWindow，Left/Top 立即落位），回包同步 PostWebMessage。
        if (TryFastWindowControl(requestJson, out _, out _, out _))
        {
            try
            {
                var fastResponse = _dispatcher.HandleMessageAsync(requestJson).GetAwaiter().GetResult();
                core.PostWebMessageAsJson(fastResponse);
            }
            catch (Exception ex)
            {
                // v1.0.19：关闭阶段 WebView2 已 dispose 时回包必然失败（既有竞态，非故障）——降级为 Info，不刷 ERROR
                var closing = ex is InvalidOperationException iex && iex.Message.Contains("disposed");
                if (closing) _log.Info("Bridge", "窗口控制快路径在关闭阶段丢弃（WebView2 已 dispose，正常竞态）");
                else _log.Error("Bridge", "窗口控制快路径异常", ex);
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var responseJson = await _dispatcher.HandleMessageAsync(requestJson).ConfigureAwait(false);
                if (uiDispatcher is not null)
                {
                    await uiDispatcher.InvokeAsync(() => core.PostWebMessageAsJson(responseJson));
                }
            }
            catch (Exception ex)
            {
                // 分发外层兜底（HandleMessageAsync 内已自捕获；此处防序列化/调度层意外）：留证并尽力回错误
                _log.Error("Bridge", "WebMessage 回送异常", ex);
                try
                {
                    var fallback = _dispatcher.Serialize(new { id = (string?)null, result = (object?)null,
                        error = new { code = "InternalError", message = "响应回送失败，详情已写入应用日志。" } });
                    if (uiDispatcher is not null)
                    {
                        await uiDispatcher.InvokeAsync(() => core.PostWebMessageAsJson(fallback));
                    }
                }
                catch
                {
                    // WebView2 已失效（窗口关闭等）：只能放弃回送，日志已留证
                }
            }
        });
    }

    // =====================================================================================
    // 项目附件虚拟主机（批次 5：词条图片直显）
    // =====================================================================================

    /// <summary>
    /// 实际执行虚拟主机映射并留证（core 必须已初始化；只在 InitializeAsync 中、导航前调用）。
    /// 说明：WebView2 对“页面加载后新增的虚拟主机”不生效（实测 ERR_NAME_NOT_RESOLVED），
    /// 因此映射必须在启动时一次完成，不能随项目切换重映射。
    /// </summary>
    private void MapAssetRootCore(CoreWebView2 core, string root)
    {
        core.SetVirtualHostNameToFolderMapping(
            AssetHostName,
            root,
            CoreWebView2HostResourceAccessKind.Allow);
        _log.Info("Bridge", $"项目资源虚拟主机映射完成：https://{AssetHostName}/ → {root}");
    }

    // =====================================================================================
    // 内容根探测与占位页
    // =====================================================================================

    /// <summary>前端内容根探测：先查发布布局（exe 旁 webview2/app），再逐级上探开发布局 frontend/dist。</summary>
    /// <remarks>
    /// 修复（批次 2 冒烟发现）：AppContext.BaseDirectory 以目录分隔符结尾，
    /// Path.GetDirectoryName 对尾分隔符路径首次返回"同级目录"（不剔除段），原 6 层循环
    /// 白耗一次探测、走不到仓库根，导致 frontend/dist 已存在仍回落占位页。
    /// 现先剥离尾部分隔符再逐级上探，并将层深放宽到 8（兼容 Release/win-x64 更深的发布布局）。
    /// 批次 4 追加：发布版（单文件 EXE）安装目录通常不在仓库内，向上探测必然落空；
    /// 因此优先检查“exe 同级 webview2/app/index.html”——该目录由 csproj AfterPublish 目标
    /// 从 frontend/dist 拷贝而来（见 Mojing.App.csproj 注释），发布后无需仓库在场也能加载 React 界面。
    /// </remarks>
    private string? ResolveFrontendDist()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // ① 发布布局：<exe 目录>/webview2/app/index.html（csproj AfterPublish 拷贝产出）
        var published = Path.Combine(baseDir, WebView2RootName, "app", "index.html");
        if (File.Exists(published))
        {
            return Path.GetDirectoryName(published);
        }

        // ② 开发布局：从 exe 目录向上逐级找 <仓库根>/frontend/dist/index.html（dotnet run / IDE 调试）
        var dir = baseDir;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "frontend", "dist", "index.html");
            if (File.Exists(candidate))
            {
                return Path.GetDirectoryName(candidate);
            }
            dir = Path.GetDirectoryName(dir);
        }

        // ③ 均未命中：返回 null，由调用方写入内置占位页兜底
        return null;
    }

    /// <summary>
    /// 占位页兜底：把内置最小 HTML 写入数据根 webview2/placeholder/index.html（每次启动覆盖，保证版本号最新）。
    /// 页面含标题/版本/"前端构建产物待接入"提示与一个可用的 Bridge 自检脚本（Ping 报告）。
    /// </summary>
    private string EnsurePlaceholderPage(string webview2Root)
    {
        var placeholderDir = Path.Combine(webview2Root, "placeholder");
        Directory.CreateDirectory(placeholderDir);
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        File.WriteAllText(
            Path.Combine(placeholderDir, "index.html"),
            BuildPlaceholderHtml(version),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return placeholderDir;
    }

    /// <summary>内置占位页 HTML（前端 dist 缺失兜底；CSP 禁外部资源，AD-078）。</summary>
    private static string BuildPlaceholderHtml(string version) => """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8" />
          <!-- CSP：禁外部资源（AD-078 Bridge 安全规范第 7 条：CSP 禁外部资源） -->
          <meta http-equiv="Content-Security-Policy"
                content="default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self'" />
          <title>茶间</title>
          <style>
            body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
                   background: #F5F2EB; color: #3D5A47; font-family: "Source Han Serif SC", "思源宋体", serif; }
            .card { text-align: center; padding: 48px 64px; border: 1px solid #73877A33; border-radius: 12px;
                    background: #FAF8F3; box-shadow: 0 4px 16px #3d5a4711; }
            h1 { font-size: 20px; margin: 0 0 8px; }
            .ver { font-size: 14px; color: #73877A; margin-bottom: 24px; }
            .tip { font-size: 14px; color: #556; }
            .ok  { font-size: 12px; color: #3D5A47; margin-top: 16px; }
          </style>
        </head>
        <body>
          <div class="card">
            <h1>茶间</h1>
            <div class="ver">v<!--VERSION--></div>
            <div class="tip">前端构建产物待接入：frontend/dist 就绪后将自动加载 React 界面。</div>
            <div class="ok" id="bridge-report">Bridge 自检：等待中…</div>
          </div>
          <script>
            // 占位页 Bridge 自检：发一条白名单内方法（WritingStats.GetGoal 会被业务拒绝为未打开项目，
            // 但只要能收到结构化响应即证明 WebMessage 回路通畅）；白名单外方法用于验证拒绝路径。
            function report(text) { document.getElementById("bridge-report").textContent = "Bridge 自检：" + text; }
            function callBridge(method) {
              return new Promise(function (resolve) {
                var id = "probe-" + method;
                function onMessage(ev) {
                  if (ev.data && ev.data.id === id) {
                    window.chrome.webview.removeEventListener("message", onMessage);
                    resolve(ev.data);
                  }
                }
                window.chrome.webview.addEventListener("message", onMessage);
                window.chrome.webview.postMessage({ id: id, method: method, params: {} });
              });
            }
            (async function () {
              var ok = await callBridge("Project.GetRecent");
              report(ok && ok.error === null
                ? "WebMessage 回路正常（Project.GetRecent 已回包）"
                : "WebMessage 回路异常：" + JSON.stringify(ok));
            })();
          </script>
        </body>
        </html>
        """
            .Replace("<!--VERSION-->", version);
}
