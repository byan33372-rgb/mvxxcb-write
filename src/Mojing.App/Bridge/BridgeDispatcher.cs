using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Mojing.Core;
using Mojing.Core.Diagnostics;
using Mojing.Core.Dtos;
using Mojing.Core.Enums;
using Mojing.Core.Messages;
using Mojing.Core.Services;

namespace Mojing.App.Bridge;

/// <summary>
/// JS Bridge 方法表分发器（AD-078 白名单纪律的执行点；所属 Mojing.App/Bridge）。
/// 职责：
///   1) 把前端 WebMessage（JSON 文本：{id, method, params}）按【白名单方法表】分发到 IBridgeApi；
///   2) params 按 JSON 反序列化为白名单签名参数（大小写不敏感 + 枚举字符串兼容）；
///   3) 异常统一转译为 {error:{code,message}}——业务异常取错误码与中文话术，其余一律 InternalError；
///   4) 防重复请求令牌：同一请求 id 在处理中重复到达立即拒绝（DuplicateRequest），防 UI 双击重放；
///   5) 白名单外方法一律拒绝并记日志（UnknownMethod），绝不反射调用。
/// 响应协议（回给前端，result/error 互补恒回填其一为 null）：
///   成功：{"id":...,"result":<DTO JSON>,"error":null}
///   失败：{"id":...,"result":null,"error":{"code":"<错误码>","message":"<中文话术>"}}
/// </summary>
/// <summary>窗口拖拽动作（屏幕物理像素坐标；action=begin/move/end/minimize/maximize-toggle/close）。</summary>
/// v1.0.12：int → double——人手拖拽的 screenX/Y 是小数 DIP，STJ 绑定小数到 int 抛 JsonException，
/// 事件从不触发、move 全部静默丢弃（真实鼠标「拖不动」的最终根因；此前测试全靠整数坐标侥幸）。
public sealed record WindowDragAction(string Action, double X, double Y, string? Edge = null);

/// <summary>窗口拖拽点参数（JSON 反序列化用）。</summary>
public sealed record WindowDragPointParams(double X, double Y);

/// <summary>窗口缩放开始参数（edge: l/r/t/b/tl/tr/bl/br；坐标=DIP）。</summary>
public sealed record WindowResizeBeginParams(string Edge, double X, double Y);

public sealed class BridgeDispatcher
{
    /// <summary>WebView2 虚拟主机名（前端经 https://app.local/ 访问打包资源，见 BridgeHost）。</summary>
    public const string VirtualHostName = "app.local";

    private readonly IBridgeApi _api;
    private readonly ILogWriter _log;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ConcurrentDictionary<string, byte> _inFlightIds = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    /// <summary>
    /// 混合架构路由请求事件（批次 2 路由级混合架构）：前端经 Bridge 调 App.Navigate(page) 时触发。
    /// 订阅方 HostWindow 在 UI 线程切 WebView2/WPF 两层 Visibility（事件可能从后台分发线程引发，订阅方自行调度）。
    /// </summary>
    public event Action<string>? NavigationRequested;

    /// <summary>
    /// 章节跳转定位请求事件（批次 6，v0.6.2 缺陷修复）：前端 App.Navigate 携带 chapterId 时触发——
    /// 混合宿主下 React 页（全局搜索/时间线/出场记录）的 searchJump 意图无人消费，编辑器无法定位；
    /// 订阅方 HostWindow 切到写作台层后调用壳层 JumpToChapterWithOffsetAsync 完成定位。
    /// </summary>
    public event Action<long, int?, int?>? ChapterJumpRequested;

    /// <summary>
    /// 项目打开成功事件（批次 5）：参数为库文件绝对路径（.chajian）与项目名。
    /// 订阅方 HostWindow 据此把项目 attachments 目录映射到 assets.local 虚拟主机（词条图片直显），
    /// 并同步壳层 VM 的项目名（写作台原生层据此进入"已打开"状态）。
    /// 事件在分发线程引发，订阅方自行调度到 UI 线程。
    /// </summary>
    public event Action<string, string>? ProjectOpened;

    /// <summary>
    /// 全局设置变更事件（v0.6.3 P2-2）：前端 App.SetGlobalSetting 写入成功后触发（key, value）。
    /// 订阅方 HostWindow 据此热更新全局搜索快捷键（事件在分发线程引发，订阅方自行调度 UI 线程）。
    /// </summary>
    public event Action<string, string>? GlobalSettingChanged;

    /// <summary>
    /// 内嵌浏览器侧栏请求事件（v0.7.8）：App.BrowserToggle（url=null 开关）/ App.BrowserNavigate（url）。
    /// 订阅方 HostWindow 经 Dispatcher.BeginInvoke 打开侧栏并导航。
    /// </summary>
    public event Action<string?>? BrowserRequested;

    /// <summary>
    /// 集成式标题栏窗口控制事件（v1.0.1）：参数为 drag / minimize / maximize-toggle / close。
    /// 订阅方 HostWindow 在 UI 线程执行 DragMove / WindowState / Close。
    /// </summary>
    /// <summary>集成式标题栏窗口控制事件（v1.0.5 手动移动版）。订阅方 HostWindow 在 UI 线程执行。</summary>
    public event Action<WindowDragAction>? WindowControlRequested;

    /// <summary>v1.0.10 快路径入口：由 BridgeHost 在 UI 线程同步调用（窗口控制零延迟）。</summary>
    public void DispatchWindowControlFast(string action, int x, int y)
    {
        var mapped = action switch
        {
            "App.WindowDragBegin" => "begin",
            "App.WindowDragMoveTo" => "move",
            "App.WindowDragEnd" => "end",
            "App.WindowMaximizeToggle" => "maximize-toggle",
            "App.WindowMinimize" => "minimize",
            _ => "close",
        };
        WindowControlRequested?.Invoke(new WindowDragAction(mapped, x, y));
    }

    /// <summary>
    /// 词条选中导航事件（v0.6.3 P2-1）：前端 App.Navigate 携带 entryId 时触发。
    /// 订阅方 HostWindow 记录当前选中词条 id（内存态，供原生层/调试日志使用），并留痕操作日志。
    /// </summary>
    public event Action<long>? EntryNavigationRequested;

    /// <summary>宿主窗口关闭时取消息取消令牌（全部在途请求随之取消，避免悬挂）。</summary>
    public CancellationToken ShutdownToken => _shutdownCts.Token;

    /// <param name="api">白名单门面（DI 单例，构造注入）。</param>
    /// <param name="log">日志写入器（构造注入；白名单外拒绝/内部分发失败留证）。</param>
    public BridgeDispatcher(IBridgeApi api, ILogWriter log)
    {
        _api = api;
        _log = log;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true, // 前端 camelCase / Core PascalCase 双向兼容
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // 响应/事件载荷键统一 camelCase（与前端 TS 契约对齐；占位页自检也按小写 id/error 匹配）
            Converters = { new JsonStringEnumConverter() }, // 枚举按名字符串传输（前端可读，禁裸数字）
        };
    }

    /// <summary>宿主窗口关闭时调用：取消全部在途请求并停止接收新请求。</summary>
    public void Shutdown()
    {
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { /* 已释放则忽略 */ }
    }

    /// <summary>以共享序列化选项把任意响应对象转为 JSON 文本（BridgeHost 发送前调用）。</summary>
    public string Serialize(object? value) => JsonSerializer.Serialize(value, _jsonOptions);

    // =====================================================================================
    // 请求入口
    // =====================================================================================

    /// <summary>
    /// 处理一条前端请求：解析 → 双协议识别 → 白名单查表 → 反序列化参数 → 调用门面 → 组织响应。
    /// 任何分支（解析失败/白名单外/参数非法/业务异常/重复 id/内部异常）都保证返回一条响应，
    /// 绝不让前端请求悬挂无回音。
    /// </summary>
    /// <param name="json">前端 WebMessage 原文。支持两种协议形态（批次 2 双协议兼容）：
    ///   React 前端（frontend/src/bridge/bridgeClient.ts）：{kind:'request', requestId, method, payload}；
    ///   占位页/旧版约定：{id, method, params}（params 可省略）。</param>
    /// <returns>响应 JSON 文本。与请求形态对应：
    ///   React 形态：{kind:'response', requestId, ok, data, error(字符串)}（frontend/src/bridge/types.ts 契约）；
    ///   旧版形态：{id, result, error:{code,message}}。</returns>
    public async Task<string> HandleMessageAsync(string json)
    {
        string? id = null; // 尽早可写：解析失败分支也要能带回 id（可能仍为 null）
        var frontendMode = false; // false = 占位/旧版 {id,method,params}；true = React {kind:'request',requestId,method,payload}
        try
        {
            // 解析请求根（支持前端字符串包裹形与占位页对象形，见 ParseRequestRoot 注释）
            var doc = ParseRequestRoot(json);
            using var _docScope = doc; // 文档生命周期仅覆盖本次分发（root 为其视图，离开作用域前用完）
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("method", out var methodEl)
                || methodEl.ValueKind != JsonValueKind.String)
            {
                _log.Warn("Bridge", "收到格式非法的请求消息（缺 method 或非对象）：已拒绝");
                return BuildResponse(frontendMode, id, null, "InvalidRequest", "请求格式非法：缺少 method 字段。");
            }
            // ---- 双协议识别：带 kind:'request' 即 React 前端形态；否则按占位/旧版 {id,method,params} 处理 ----
            frontendMode = root.TryGetProperty("kind", out var kindEl)
                           && kindEl.ValueKind == JsonValueKind.String
                           && string.Equals(kindEl.GetString(), "request", StringComparison.Ordinal);
            id = ExtractId(root);
            var method = methodEl.GetString()!;
            _log.Info("Bridge", $"收到桥消息：{method}"); // v1.0.12 探针：全量放行（move 是否到达是拖拽死因判据）

            // ---- 参数提取：React 形态取 payload；旧版形态取 params；两者都缺省时按空对象处理 ----
            var hasParams = false;
            JsonElement paramsEl = default;
            if (root.TryGetProperty("payload", out var payloadEl) && payloadEl.ValueKind == JsonValueKind.Object)
            {
                hasParams = true;
                paramsEl = payloadEl;
            }
            else if (root.TryGetProperty("params", out var legacyParamsEl) && legacyParamsEl.ValueKind == JsonValueKind.Object)
            {
                hasParams = true;
                paramsEl = legacyParamsEl;
            }

            // ---- 防重复请求令牌：同 id 在途即拒绝（TryAdd 原子占位，finally 释放） ----
            var flightKey = id ?? Guid.NewGuid().ToString("N");
            if (!_inFlightIds.TryAdd(flightKey, 0))
            {
                _log.Warn("Bridge", $"重复请求 id={flightKey}（同 id 在途处理中）：已拒绝（DuplicateRequest）");
                return BuildResponse(frontendMode, id, null, "DuplicateRequest",
                    $"请求 id={flightKey} 正在处理中，请勿重复提交。");
            }
            try
            {
                var result = await InvokeWhitelistedAsync(method, hasParams ? paramsEl : default).ConfigureAwait(false);
                return BuildResponse(frontendMode, id, result, null, null);
            }
            finally
            {
                _inFlightIds.TryRemove(flightKey, out _);
            }
        }
        catch (JsonException ex)
        {
            _log.Warn("Bridge", "请求 JSON 解析失败：" + ex.Message);
            return BuildResponse(frontendMode, id, null, "InvalidRequest", "请求 JSON 解析失败，请检查消息格式。");
        }
        catch (OperationCanceledException)
        {
            return BuildResponse(frontendMode, id, null, "Cancelled", "请求已被取消（宿主窗口关闭或超时）。");
        }
        catch (BridgeRejectException ex)
        {
            // 白名单拒绝/参数非法/业务错误码/内部错误：统一转为结构化响应（BridgeRejectException 已各自留证）
            return BuildResponse(frontendMode, id, null, ex.Code, ex.Message2);
        }
        catch (Exception ex)
        {
            // 分发框架自身的未知异常：完整留证，返回统一内部错误（不让前端悬挂）
            _log.Error("Bridge", "请求分发内部异常", ex);
            return BuildResponse(frontendMode, id, null, "InternalError", "内部处理异常，详情已写入应用日志。");
        }
    }

    /// <summary>
    /// 按协议形态组装响应（双协议兼容核心）：两形态的 result/data 与 error 互补，恒其一为空。
    /// </summary>
    private string BuildResponse(bool frontendMode, string? id, object? result, string? errorCode, string? errorMessage)
    {
        if (frontendMode)
        {
            // React 契约：ok=true → data 携带结果；ok=false → error 为中文话术字符串
            var ok = errorCode is null;
            return Serialize(new FrontendResponse("response", ok, id, ok ? result : null, ok ? null : errorMessage ?? "未知错误。"));
        }
        return Serialize(new BridgeResponse(id, errorCode is null ? result : null,
            errorCode is null ? null : new BridgeError(errorCode, errorMessage ?? "未知错误。")));
    }

    /// <summary>
    /// 解析请求根文档（批次 2 冒烟修复）：前端 React 经 postMessage(JSON.stringify({...})) 发送的是
    /// 【JSON 字符串】，WebView2 的 WebMessageAsJson 会把它再包一层引号成 JSON 字符串字面量；
    /// 占位页 postMessage({...}) 发送的是对象（WebMessageAsJson 即对象本体）。
    /// 本方法统一两种形态：根为字符串字面量时解包为内层 JSON 文档；根已是对象则原样返回。
    /// </summary>
    private static JsonDocument ParseRequestRoot(string json)
    {
        var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.String)
        {
            // 前端字符串包裹形：解出内层 JSON 再解析（内层解析失败交外层 JsonException 分支）
            var inner = doc.RootElement.GetString();
            doc.Dispose();
            return JsonDocument.Parse(inner ?? throw new JsonException("请求消息为空字符串。"));
        }
        return doc;
    }

    /// <summary>提取请求 id（字符串或数字均接受；缺失/非法回 null，响应仍尽力带回）。</summary>
    private static string? ExtractId(JsonElement root)
        => root.TryGetProperty("id", out var idEl)
            ? idEl.ValueKind switch
            {
                JsonValueKind.String => idEl.GetString(),
                JsonValueKind.Number => idEl.GetRawText(),
                _ => null,
            }
            : null;

    // =====================================================================================
    // 白名单方法表 + 参数绑定 + 异常转译
    // =====================================================================================

    /// <summary>单条白名单调用：params 反序列化为强类型后调 IBridgeApi；异常转译为响应错误。</summary>
    private async Task<object?> InvokeWhitelistedAsync(string method, JsonElement paramsEl)
    {
        // 方法名归一化（批次 2）：前端 dot 小写命名（如 'app.navigate' / 'project.create'）→ 白名单 PascalCase；
        // 仅提升每段首字母，不做模糊匹配——白名单外的名字（如前端 Mock 的 'workspace.status'）仍被 UnknownMethod 拒绝。
        var handler = GetHandler(NormalizeMethodName(method));
        if (handler is null)
        {
            // 白名单外方法一律拒绝并记日志（AD-078：禁宽泛宿主暴露；此处不做任何反射调用）
            _log.Warn("Bridge", $"白名单外方法拒绝：{method}");
            throw new BridgeRejectException("UnknownMethod", $"方法 {method} 不在白名单内，已拒绝。");
        }
        try
        {
            return await handler(paramsEl, ShutdownToken).ConfigureAwait(false);
        }
        catch (MojingException ex)
        {
            // 业务异常：错误码 + 中文话术（Architecture/06 统一错误码契约）
            throw new BridgeRejectException(ex.Code.ToString(), ex.UserMessage, ex);
        }
        catch (JsonException ex)
        {
            throw new BridgeRejectException("InvalidParams", "参数反序列化失败，请检查 params 字段类型：" + ex.Message, ex);
        }
        catch (OperationCanceledException)
        {
            throw; // 交给 HandleMessageAsync 统一转为 Cancelled
        }
        catch (Exception ex)
        {
            _log.Error("Bridge", $"方法 {method} 执行异常", ex);
            throw new BridgeRejectException("InternalError", "内部处理异常，详情已写入应用日志。", ex);
        }
    }

    /// <summary>Bridge 内部拒绝异常：承载错误码与话术，由 HandleMessageAsync 捕获转响应。</summary>
    private sealed class BridgeRejectException : Exception
    {
        public string Code { get; }
        public string Message2 { get; }
        public BridgeRejectException(string code, string message, Exception? inner = null)
            : base(message, inner)
        {
            Code = code;
            Message2 = message;
        }
    }

    /// <summary>Bridge 响应错误对象（序列化为 {code, message}）。</summary>
    private sealed record BridgeError(string Code, string Message);

    /// <summary>Bridge 响应对象（序列化为 {id, result, error}；result/error 互补，恒其一为 null）。</summary>
    private sealed record BridgeResponse(string? Id, object? Result, BridgeError? Error);

    /// <summary>
    /// React 前端协议响应（frontend/src/bridge/types.ts BridgeResponse 契约；批次 2 双协议兼容）。
    /// 序列化为 {kind:'response', ok, requestId, data, error}——ok/data/error 互补，error 为中文话术字符串。
    /// </summary>
    private sealed record FrontendResponse(string Kind, bool Ok, string? RequestId, object? Data, string? Error);

    /// <summary>
    /// 方法名归一化：按 '.' 分段，每段首字母大写（camelCase/dot 小写前端命名 → 白名单 PascalCase）。
    /// 例：'app.navigate' → 'App.Navigate'；'Project.create' → 'Project.Create'。
    /// </summary>
    private static string NormalizeMethodName(string method)
    {
        var trimmed = method.Trim();
        if (trimmed.Length == 0)
        {
            return trimmed;
        }
        var parts = trimmed.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0 && char.IsLower(parts[i][0]))
            {
                parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
            }
        }
        return string.Join('.', parts);
    }

    /// <summary>查白名单方法表（不存在返回 null）。</summary>
    private Func<JsonElement, CancellationToken, Task<object?>>? GetHandler(string method)
        => method switch
        {
            // ---- 项目域：生命周期与最近列表 ----
            "Project.Create" => P(async (ProjectCreateParams p, CancellationToken ct) => await _api.ProjectCreateAsync(p.Name, p.ParentDir, ct)),
            "Project.Open" => P(async (DbPathParams p, CancellationToken ct) =>
            {
                var info = await _api.ProjectOpenAsync(p.DbPath, ct);
                // 批次 5：通知宿主把 <项目目录>/attachments 映射到 assets.local，并同步壳层项目名
                ProjectOpened?.Invoke(info.DbPath, info.Name);
                return (object?)info;
            }),
            "Project.Close" => P(async (EmptyParams _, CancellationToken ct) => await _api.ProjectCloseAsync(ct)),
            "Project.GetRecent" => P(async (EmptyParams _, CancellationToken ct) => await _api.ProjectGetRecentAsync(ct)),
            "Project.RemoveRecent" => P(async (DbPathParams p, CancellationToken ct) => await _api.ProjectRemoveRecentAsync(p.DbPath, ct)),
            "Project.Delete" => P(async (DbPathParams p, CancellationToken ct) => await _api.ProjectDeleteAsync(p.DbPath, ct)), // 批次 2 白名单补充

            // ---- 偏好域：项目库内 KV 设置 ----
            "Preference.Get" => P(async (KeyParams p, CancellationToken ct) => await _api.PreferenceGetAsync(p.Key, ct)),
            "Preference.Set" => P(async (KeyValueParams p, CancellationToken ct) => await _api.PreferenceSetAsync(p.Key, p.Value, ct)),

            // ---- 章节文档域：编辑器数据门面 ----
            "ChapterDocument.Load" => P(async (ChapterIdParams p, CancellationToken ct) => await _api.ChapterDocumentLoadAsync(p.ChapterId, ct)),
            "ChapterDocument.SaveBody" => P(async (SaveBodyParams p, CancellationToken ct) => await _api.ChapterDocumentSaveBodyAsync(p.ChapterId, p.BodyText, p.WordCount, p.Deltas, ct)),
            "ChapterDocument.CreateVersion" => P(async (CreateVersionParams p, CancellationToken ct) => await _api.ChapterDocumentCreateVersionAsync(p.ChapterId, p.Body, p.Name, p.Note, p.Source, ct)),
            "ChapterDocument.ListVersions" => P(async (ChapterIdParams p, CancellationToken ct) => await _api.ChapterDocumentListVersionsAsync(p.ChapterId, ct)),
            "ChapterDocument.GetAnnotations" => P(async (ChapterIdParams p, CancellationToken ct) => await _api.ChapterDocumentGetAnnotationsAsync(p.ChapterId, ct)),
            "ChapterDocument.SaveAnnotations" => P(async (AnnotationsParams p, CancellationToken ct) => await _api.ChapterDocumentSaveAnnotationsAsync(p.ChapterId, p.Annotations, ct)),
            "ChapterDocument.Compare" => P(async (CompareParams p, CancellationToken ct) => await _api.ChapterDocumentCompareAsync(p.VersionAId, p.VersionBId, ct)),
            "ChapterDocument.RestoreVersion" => P(async (VersionIdParams p, CancellationToken ct) => await _api.ChapterDocumentRestoreVersionAsync(p.VersionId, ct)),
            "ChapterDocument.ListRecycled" => P(async (EmptyParams _, CancellationToken ct) => await _api.ChapterDocumentListRecycledAsync(ct)),

            // ---- 卷章树域：章节树数据操作 ----
            "ChapterTree.GetTree" => P(async (EmptyParams _, CancellationToken ct) => await _api.ChapterTreeGetTreeAsync(ct)),
            "ChapterTree.CreateVolume" => P(async (TitleParams p, CancellationToken ct) => await _api.ChapterTreeCreateVolumeAsync(p.Title, ct)),
            "ChapterTree.CreateChapter" => P(async (VolumeIdTitleParams p, CancellationToken ct) => await _api.ChapterTreeCreateChapterAsync(p.VolumeId, p.Title, ct)),
            "ChapterTree.Rename" => P(async (NodeRenameParams p, CancellationToken ct) => await _api.ChapterTreeRenameAsync(p.Kind, p.Id, p.NewTitle, ct)),
            "ChapterTree.DeleteToRecycle" => P(async (NodeDeleteParams p, CancellationToken ct) => await _api.ChapterTreeDeleteToRecycleAsync(p.Kind, p.Id, ct)),
            "ChapterTree.MoveReorder" => P(async (NodeMoveParams p, CancellationToken ct) => await _api.ChapterTreeMoveReorderAsync(p.Kind, p.Id, p.NewVolumeId, p.NewSortOrder, ct)),
            "ChapterTree.RestoreRecycled" => P(async (ChapterIdParams p, CancellationToken ct) => await _api.ChapterTreeRestoreRecycledAsync(p.ChapterId, ct)),
            "ChapterTree.PurgeRecycled" => P(async (ChapterIdParams p, CancellationToken ct) => await _api.ChapterTreePurgeRecycledAsync(p.ChapterId, ct)),

            // ---- 导出域（v0.6.4 单一技术栈：React 写作台导出弹窗） ----
            // v1.0.14：工作台项目级导出（按库文件路径直读，支持任意登记项目的自动分卷分章）
            "Export.ProjectBundle" => P(async (ExportBundleParams p, CancellationToken ct) => await ExportProjectBundleAsync(p, ct)),
            "Export.Txt" => P(async (ExportTxtParams p, CancellationToken ct) => await _api.ExportTxtAsync(p.VolumeId, p.ChapterIds, p.VolumeSeparator, p.Encoding, p.TargetPath, ct)),
            "Export.Markdown" => P(async (ExportMarkdownParams p, CancellationToken ct) => await _api.ExportMarkdownAsync(p.VolumeId, p.ChapterIds, p.TargetPath, ct)),

            // ---- 文件保存域（v0.7.0 大众版：草稿另存到自选磁盘位置） ----
            "App.PickSaveFile" => P(async (PickSaveParams p, CancellationToken _) => await PickSaveFileAsync(p)),
            "App.SaveTextFile" => P(async (SaveTextParams p, CancellationToken _) =>
            {
                SaveTextFile(p);
                return (object?)null;
            }),
            "App.PickFolder" => P(async (PickFolderParams p, CancellationToken _) => await PickFolderAsync(p)),
            "App.PickOpenFile" => P(async (PickOpenFileParams p, CancellationToken _) => await PickOpenFileAsync(p)),

            // ---- 素材域：素材库 ----
            "Material.Search" => P(async (MaterialSearchParams p, CancellationToken ct) => await _api.MaterialSearchAsync(p.Keyword, p.TagNames, p.Limit, ct)),
            "Material.ListTags" => P(async (EmptyParams _, CancellationToken ct) => await _api.MaterialListTagsAsync(ct)),
            "Material.ImportFile" => P(async (FilePathParams p, CancellationToken ct) => await _api.MaterialImportFileAsync(p.FilePath, ct)),
            "Material.Update" => P(async (MaterialDto p, CancellationToken ct) => await _api.MaterialUpdateAsync(p, ct)), // 批次 2 白名单补充（整条 DTO 覆盖式更新）
            "Material.Delete" => P(async (MaterialIdParams p, CancellationToken ct) => await _api.MaterialDeleteAsync(p.MaterialId, ct)), // 批次 2 白名单补充
            "Material.LinkTag" => P(async (MaterialTagParams p, CancellationToken ct) => await _api.MaterialLinkTagAsync(p.MaterialId, p.TagName, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Material.UnlinkTag" => P(async (MaterialTagParams p, CancellationToken ct) => await _api.MaterialUnlinkTagAsync(p.MaterialId, p.TagName, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Material.ImportText" => P(async (MaterialImportTextParams p, CancellationToken ct) => await _api.MaterialImportTextAsync(p.RawText, p.SourceType, p.OriginRef, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）

            // ---- 素材域：摘录系列 ----
            "Excerpt.CreateFromMaterial" => P(async (ExcerptCreateParams p, CancellationToken ct) => await _api.ExcerptCreateFromMaterialAsync(p.MaterialId, p.Start, p.End, ct)),
            "Excerpt.CreateFromClipboard" => P(async (ClipboardExcerptParams p, CancellationToken ct) => await _api.ExcerptCreateFromClipboardAsync(p.ContentText, p.Title, ct)),
            "Excerpt.Update" => P(async (ExcerptDto p, CancellationToken ct) => await _api.ExcerptUpdateAsync(p, ct)),
            "Excerpt.Delete" => P(async (ExcerptIdParams p, CancellationToken ct) => await _api.ExcerptDeleteAsync(p.ExcerptId, ct)),
            "Excerpt.List" => P(async (ExcerptQuery p, CancellationToken ct) => await _api.ExcerptListAsync(p, ct)),
            "Excerpt.SetFavorite" => P(async (ExcerptFavoriteParams p, CancellationToken ct) => await _api.ExcerptSetFavoriteAsync(p.ExcerptId, p.Favorite, ct)),
            "Excerpt.BuildInsertPayload" => P(async (ExcerptIdParams p, CancellationToken ct) => await _api.ExcerptBuildInsertPayloadAsync(p.ExcerptId, ct)),

            // ---- 词条域：设定库 ----
            "Entry.Search" => P(async (EntrySearchParams p, CancellationToken ct) => await _api.EntrySearchAsync(p.Keyword, p.EntryType, ct)),
            "Entry.GetDetail" => P(async (EntryIdParams p, CancellationToken ct) => await _api.EntryGetDetailAsync(p.EntryId, ct)),
            "Entry.Create" => P(async (EntryCreateParams p, CancellationToken ct) => await _api.EntryCreateAsync(p.EntryType, p.Name, p.Summary ?? string.Empty, ct)), // summary 可省，null 空串化（Core 契约非空）
            "Entry.Update" => P(async (EntryUpdateParams p, CancellationToken ct) => await _api.EntryUpdateAsync(p.EntryId, p.Name, p.Summary, p.DetailText, ct)),
            "Entry.Delete" => P(async (EntryIdParams p, CancellationToken ct) => await _api.EntryDeleteAsync(p.EntryId, ct)),
            "Entry.GetRelations" => P(async (EntryIdParams p, CancellationToken ct) => await _api.EntryGetRelationsAsync(p.EntryId, ct)),
            "Entry.GetAppearance" => P(async (AppearanceParams p, CancellationToken ct) => await _api.EntryGetAppearanceAsync(p.EntryId, p.IncludeCandidates, ct)),
            "Entry.SaveField" => P(async (EntrySaveFieldParams p, CancellationToken ct) => await _api.EntrySaveFieldAsync(p.EntryId, p.DefinitionId, p.ValueText, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Entry.AddAlias" => P(async (EntryAddAliasParams p, CancellationToken ct) => await _api.EntryAddAliasAsync(p.EntryId, p.AliasText, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Entry.RemoveAlias" => P(async (EntryRemoveAliasParams p, CancellationToken ct) => await _api.EntryRemoveAliasAsync(p.AliasId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Entry.AddRelation" => P(async (EntryAddRelationParams p, CancellationToken ct) => await _api.EntryAddRelationAsync(p.FromEntryId, p.ToEntryId, p.RelType, p.RelText, p.Bidirectional, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Entry.RemoveRelation" => P(async (EntryRemoveRelationParams p, CancellationToken ct) => await _api.EntryRemoveRelationAsync(p.RelationId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            // v0.7.3 补齐：React 词条图片导入/删除（WPF 版功能在 v0.6.4 迁移时曾缺失）
            "Entry.AddImage" => P(async (EntryImageAddParams p, CancellationToken ct) => await _api.EntryAddImageAsync(p.EntryId, p.FilePath, ct)),
            "Entry.RemoveImage" => P(async (EntryImageIdParams p, CancellationToken ct) => await _api.EntryRemoveImageAsync(p.EntryImageId, ct)),

            // ---- 提及域（批次 4：IMentionScanService 仅开放确认/忽略，不含重扫） ----
            "Mention.Confirm" => P(async (MentionIdParams p, CancellationToken ct) => await _api.MentionConfirmAsync(p.MentionId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Mention.Ignore" => P(async (MentionIdParams p, CancellationToken ct) => await _api.MentionIgnoreAsync(p.MentionId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）

            // ---- 时间线域 ----
            "Timeline.GetEras" => P(async (EmptyParams _, CancellationToken ct) => await _api.TimelineGetErasAsync(ct)),
            // v0.7.2 补齐：React 时间线纪元创建入口（WPF 版功能在 v0.6.4 迁移时曾缺失，新项目无法登记第一个事件）
            "Timeline.CreateEra" => P(async (EraCreateParams p, CancellationToken ct) => await _api.TimelineCreateEraAsync(p.Name, ct)),
            "Timeline.RenameEra" => P(async (EraRenameParams p, CancellationToken ct) => await _api.TimelineRenameEraAsync(p.EraId, p.Name, ct)), // v1.0.16 纪元重命名
            "Timeline.DeleteEra" => P(async (EraIdParams p, CancellationToken ct) => await _api.TimelineDeleteEraAsync(p.EraId, ct)), // v1.0.16 纪元删除（有事件拒绝）
            "Timeline.GetEvents" => P(async (TimelineFilter p, CancellationToken ct) => await _api.TimelineGetEventsAsync(p, ct)),
            "Timeline.CreateEvent" => P(async (TimelineEventEditDto p, CancellationToken ct) => await _api.TimelineCreateEventAsync(p, ct)),
            "Timeline.UpdateEvent" => P(async (UpdateEventParams p, CancellationToken ct) => await _api.TimelineUpdateEventAsync(p.EventId, p.Edit, ct)),
            "Timeline.DeleteEvent" => P(async (TimelineEventIdParams p, CancellationToken ct) => await _api.TimelineDeleteEventAsync(p.EventId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Timeline.LinkEntry" => P(async (TimelineEntryLinkParams p, CancellationToken ct) => await _api.TimelineLinkEntryAsync(p.EventId, p.EntryId, p.Role, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发；TimelineRole 经 JsonStringEnumConverter 按名传输）
            "Timeline.UnlinkEntry" => P(async (TimelineEntryLinkParams p, CancellationToken ct) => await _api.TimelineUnlinkEntryAsync(p.EventId, p.EntryId, p.Role, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "Timeline.GetLinkedEntries" => P(async (TimelineEventIdParams p, CancellationToken ct) => await _api.TimelineGetLinkedEntriesAsync(p.EventId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）

            // ---- 剧情板域 ----
            "PlotBoard.GetArcs" => P(async (EmptyParams _, CancellationToken ct) => await _api.PlotBoardGetArcsAsync(ct)),
            // v0.7.2 补齐：React 剧情板故事线创建入口（WPF 版功能在 v0.6.4 迁移时曾缺失，新项目无法创建剧情卡）
            "PlotBoard.CreateArc" => P(async (ArcCreateParams p, CancellationToken ct) => await _api.PlotBoardCreateArcAsync(p.Name, p.Kind, ct)),
            "PlotBoard.GetCards" => P(async (ArcIdParams p, CancellationToken ct) => await _api.PlotBoardGetCardsAsync(p.ArcId, ct)),
            "PlotBoard.MoveCard" => P(async (MoveCardParams p, CancellationToken ct) => await _api.PlotBoardMoveCardAsync(p.CardId, p.NewStatus, p.NewSortOrder, ct)),
            "PlotBoard.CreateCard" => P(async (PlotCardEditDto p, CancellationToken ct) => await _api.PlotBoardCreateCardAsync(p, ct)), // 批次 2 白名单补充
            "PlotBoard.UpdateCard" => P(async (UpdateCardParams p, CancellationToken ct) => await _api.PlotBoardUpdateCardAsync(p.CardId, p.Edit, ct)), // 批次 2 白名单补充
            "PlotBoard.LinkChapter" => P(async (CardChapterLinkParams p, CancellationToken ct) => await _api.PlotBoardLinkChapterAsync(p.CardId, p.ChapterId, ct)), // 批次 2 白名单补充
            "PlotBoard.UnlinkChapter" => P(async (CardChapterLinkParams p, CancellationToken ct) => await _api.PlotBoardUnlinkChapterAsync(p.CardId, p.ChapterId, ct)), // 批次 2 白名单补充
            "PlotBoard.GetProgress" => P(async (EmptyParams _, CancellationToken ct) => await _api.PlotBoardGetProgressAsync(ct)), // 批次 2 白名单补充
            "PlotBoard.LinkEvent" => P(async (PlotCardEventParams p, CancellationToken ct) => await _api.PlotBoardLinkEventAsync(p.CardId, p.EventId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）
            "PlotBoard.UnlinkEvent" => P(async (PlotCardEventParams p, CancellationToken ct) => await _api.PlotBoardUnlinkEventAsync(p.CardId, p.EventId, ct)), // 批次 4 白名单对齐（零业务逻辑，纯转发）

            // ---- 伏笔域 ----
            "Foreshadow.GetList" => P(async (ForeshadowStatusParams p, CancellationToken ct) => await _api.ForeshadowGetListAsync(p.Status, ct)),
            "Foreshadow.Create" => P(async (ForeshadowEditDto p, CancellationToken ct) => await _api.ForeshadowCreateAsync(p, ct)),
            "Foreshadow.MarkPaid" => P(async (MarkPaidParams p, CancellationToken ct) => await _api.ForeshadowMarkPaidAsync(p.Id, p.PayoffChapterId, ct)),
            "Foreshadow.Update" => P(async (ForeshadowUpdateParams p, CancellationToken ct) => await _api.ForeshadowUpdateAsync(p.ForeshadowId, p.Title, p.Description, p.ExpectedPayoffChapterId, ct)), // 批次 2 白名单补充
            "Foreshadow.MarkPlanted" => P(async (ForeshadowAuditParams p, CancellationToken ct) => await _api.ForeshadowMarkPlantedAsync(p.Id, p.AuditNote, ct)), // 批次 2 白名单补充
            "Foreshadow.MarkPendingPayoff" => P(async (ForeshadowAuditParams p, CancellationToken ct) => await _api.ForeshadowMarkPendingPayoffAsync(p.Id, p.AuditNote, ct)), // 批次 2 白名单补充
            "Foreshadow.MarkDropped" => P(async (ForeshadowDropParams p, CancellationToken ct) => await _api.ForeshadowMarkDroppedAsync(p.Id, p.Note, ct)), // 批次 2 白名单补充
            "Foreshadow.GetUnpaidReminders" => P(async (ForeshadowRemindersParams p, CancellationToken ct) => await _api.ForeshadowGetUnpaidRemindersAsync(p.MinGapChapters, ct)), // 批次 2 白名单补充
            "Foreshadow.LinkEntry" => P(async (ForeshadowEntryLinkParams p, CancellationToken ct) => await _api.ForeshadowLinkEntryAsync(p.Id, p.EntryId, ct)), // 批次 2 白名单补充
            "Foreshadow.UnlinkEntry" => P(async (ForeshadowEntryLinkParams p, CancellationToken ct) => await _api.ForeshadowUnlinkEntryAsync(p.Id, p.EntryId, ct)), // 批次 2 白名单补充

            // ---- 宿主路由域（批次 2 路由级混合架构）：前端请求切换页面层，宿主订阅事件切 Visibility ----
            "App.Navigate" => P(async (NavigateParams p, CancellationToken _) =>
            {
                NavigationRequested?.Invoke(p.Page ?? string.Empty); // 触发宿主窗口路由（HostWindow 在 UI 线程切层）
                if (p.ChapterId is long chapterId)
                {
                    // 批次 6（v0.6.2）：携带章节定位参数时触发跳章事件——混合宿主下 React 页的
                    // searchJump 意图无人消费，编辑器无法定位（v0.6.1 实机缺陷）。
                    ChapterJumpRequested?.Invoke(chapterId, p.Offset, p.Length);
                }
                if (p.EntryId is long entryId)
                {
                    // v0.6.3 P2-1：携带词条 id 时触发选中事件——宿主记录当前词条（内存态 + 日志留痕）
                    EntryNavigationRequested?.Invoke(entryId);
                }
                return (object?)null; // 响应 result 恒 null；前端以事件 'app.navigate' 接收最终路由确认
            }),

            // ---- 全局设置域（v0.6.3 P2-2）：数据根 settings.json 全局键；仅开放 ui.* 前缀键 ----
            "App.GetGlobalSetting" => P(async (KeyParams p, CancellationToken ct) =>
            {
                EnsureUiSettingKey(p.Key);
                return (object?)await _api.AppGetGlobalSettingAsync(p.Key, ct);
            }),
            "App.SetGlobalSetting" => P(async (KeyValueParams p, CancellationToken ct) =>
            {
                EnsureUiSettingKey(p.Key);
                await _api.AppSetGlobalSettingAsync(p.Key, p.Value, ct);
                GlobalSettingChanged?.Invoke(p.Key, p.Value); // 写入成功广播（HostWindow 热更新快捷键）
                return (object?)null;
            }),

            // ---- 内嵌浏览器侧栏（v0.7.8）：React「浏览器」按钮开关侧栏 / 导航网址 ----
            // ---- 集成式标题栏窗口控制（v1.0.1）：经事件交由 HostWindow 在 UI 线程执行 ----
            // v1.0.8：回退 v1.0.4 实测有效的 HTCAPTION PostMessage 拖拽（app-region/手动移动均实测失效）
            // v1.0.9：手动窗口移动（实测有效机制；HTCAPTION 投递在现配置下不生效已弃用）
            // v1.0.12 探针：前端 pointerdown 诊断回传（顶栏拖拽流死因定位用，随后续版本移除）
            "App.DebugLog" => P(async (System.Text.Json.JsonElement p, CancellationToken _) =>
            {
                var text = p.ValueKind == JsonValueKind.String ? p.GetString() : (p.TryGetProperty("text", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() : p.ToString());
                _log.Info("Bridge", $"[前端探针] {text}");
                return (object?)null;
            }),
            "App.WindowDragBegin" => P(async (WindowDragPointParams p, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("begin", p.X, p.Y));
                return (object?)null;
            }),
            "App.WindowDragMoveTo" => P(async (WindowDragPointParams p, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("move", p.X, p.Y));
                return (object?)null;
            }),
            "App.WindowDragEnd" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("end", 0, 0));
                return (object?)null;
            }),
            // v1.0.13：前端 8px 热区驱动的窗口缩放（零环方案）
            "App.WindowResizeBegin" => P(async (WindowResizeBeginParams p, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("resize-begin", p.X, p.Y, p.Edge));
                return (object?)null;
            }),
            "App.WindowResizeMoveTo" => P(async (WindowDragPointParams p, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("resize-move", p.X, p.Y));
                return (object?)null;
            }),
            "App.WindowResizeEnd" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("resize-end", 0, 0));
                return (object?)null;
            }),
            "App.WindowMinimize" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("minimize", 0, 0));
                return (object?)null;
            }),
            "App.WindowMaximizeToggle" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("maximize-toggle", 0, 0));
                return (object?)null;
            }),
            "App.WindowClose" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                WindowControlRequested?.Invoke(new WindowDragAction("close", 0, 0));
                return (object?)null;
            }),

            "App.BrowserToggle" => P(async (EmptyParams _, CancellationToken ct) =>
            {
                BrowserRequested?.Invoke(null);
                return (object?)null;
            }),
            "App.BrowserNavigate" => P(async (BrowserNavigateParams p, CancellationToken ct) =>
            {
                BrowserRequested?.Invoke(p.Url);
                return (object?)null;
            }),

            // ---- 写作统计域 ----
            "WritingStats.GetGoal" => P(async (EmptyParams _, CancellationToken ct) => await _api.WritingStatsGetGoalAsync(ct)),
            "WritingStats.GetDaily" => P(async (DailyParams p, CancellationToken ct) => await _api.WritingStatsGetDailyAsync(p.Range, ct)),
            "WritingStats.GetProgress" => P(async (EmptyParams _, CancellationToken ct) => await _api.WritingStatsGetProgressAsync(ct)),
            "WritingStats.GetChapterStats" => P(async (EmptyParams _, CancellationToken ct) => await _api.WritingStatsGetChapterStatsAsync(ct)),   // 批次 3 白名单补充（AD-079 对齐）
            "WritingStats.SaveGoal" => P(async (WritingGoalDto p, CancellationToken ct) => await _api.WritingStatsSaveGoalAsync(p, ct)),

            // ---- 备份域 ----
            "Backup.BackupNow" => P(async (BackupTypeParams p, CancellationToken ct) => await _api.BackupBackupNowAsync(p.Type, ct)),
            "Backup.List" => P(async (EmptyParams _, CancellationToken ct) => await _api.BackupListAsync(ct)),
            "Backup.Restore" => P(async (RestoreParams p, CancellationToken ct) => await _api.BackupRestoreAsync(p.BackupPath, p.TargetDir, ct)),
            "Backup.RunIntegrityCheck" => P(async (IntegrityParams p, CancellationToken ct) => await _api.BackupRunIntegrityCheckAsync(p.Full, ct)),

            // ---- 全局搜索域 ----
            "GlobalSearch.Search" => P(async (GlobalSearchQuery p, CancellationToken ct) => await _api.GlobalSearchSearchAsync(p, ct)),

            _ => null, // 白名单外：InvokeWhitelistedAsync 统一拒绝并记日志
        };

    /// <summary>参数绑定适配器：把 params JSON 反序列化为 T 再交给门面调用（有返回值方法）。</summary>
    private static Func<JsonElement, CancellationToken, Task<object?>> P<T>(
        Func<T, CancellationToken, Task<object?>> call)
        => async (JsonElement el, CancellationToken ct) => await call(DeserializeParams<T>(el), ct);

    /// <summary>无返回值方法适配器（Task）：调用后回 null 占位（响应 result 恒为 null）。</summary>
    private static Func<JsonElement, CancellationToken, Task<object?>> P<T>(
        Func<T, CancellationToken, Task> call)
        => async (JsonElement el, CancellationToken ct) =>
        {
            await call(DeserializeParams<T>(el), ct);
            return (object?)null;
        };

    /// <summary>
    /// params 反序列化（共享选项：大小写不敏感 + 枚举字符串）。
    /// params 缺省/为 null/为空对象时走默认构造——DTO 记录类型的可缺省参数全部落默认值。
    /// </summary>
    private static T DeserializeParams<T>(JsonElement el)
    {
        if (el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return JsonSerializer.Deserialize<T>("{}", _staticOptions)
                   ?? throw new JsonException("params 反序列化结果为 null。");
        }
        return el.Deserialize<T>(_staticOptions)
               ?? throw new JsonException("params 反序列化结果为 null。");
    }

    /// <summary>静态共享序列化选项（DeserializeParams 静态上下文使用；与实例 _jsonOptions 行为一致）。</summary>
    private static readonly JsonSerializerOptions _staticOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // 与实例 _jsonOptions 行为一致（批次 2：响应键 camelCase 对齐前端契约）
        Converters = { new JsonStringEnumConverter() },
    };

    // =====================================================================================
    // 参数绑定记录类型（与 IBridgeApi 白名单签名一一对应；字段名经大小写不敏感匹配前端 camelCase）
    // =====================================================================================

    /// <summary>无参方法的占位绑定（params 可省略）。</summary>
    private sealed record EmptyParams;

    /// <summary>
    /// 全局设置键前缀校验（v0.6.3 P2-2）：仅开放 "ui." 前缀键。
    /// 数据根 dataRoot 等系统键存于同一 settings.json，禁止前端读写（AD-078 白名单纪律的参数级落实）。
    /// 非法键抛业务异常（InvalidArgument），由 InvokeWhitelistedAsync 统一转译为响应错误。
    /// </summary>
    private static void EnsureUiSettingKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)
            || !key.StartsWith("ui.", StringComparison.OrdinalIgnoreCase))
        {
            throw new MojingException(
                ErrorCode.InvalidArgument,
                $"全局设置键 \"{key}\" 不在允许范围：仅开放 ui.* 前缀键（如 ui.globalSearchShortcut）。");
        }
    }

    /// <summary>素材 id 参数（Material.Delete，批次 2 白名单补充）：{materialId}</summary>
    private sealed record MaterialIdParams(long MaterialId);

    /// <summary>剧情卡挂/解章节（LinkChapter/UnlinkChapter，批次 2 白名单补充）：{cardId, chapterId}</summary>
    private sealed record CardChapterLinkParams(long CardId, long ChapterId);

    /// <summary>更新剧情卡：{cardId, edit(PlotCardEditDto)}（批次 2 白名单补充）</summary>
    private sealed record UpdateCardParams(long CardId, PlotCardEditDto Edit);

    /// <summary>更新伏笔：{foreshadowId, title, description, expectedPayoffChapterId(可省)}（批次 2 白名单补充）</summary>
    private sealed record ForeshadowUpdateParams(long ForeshadowId, string Title, string Description, long? ExpectedPayoffChapterId);

    /// <summary>伏笔状态审计（MarkPlanted/MarkPendingPayoff，批次 2 白名单补充）：{id, auditNote(可省)}</summary>
    private sealed record ForeshadowAuditParams(long Id, string? AuditNote);

    /// <summary>伏笔弃置（MarkDropped，批次 2 白名单补充）：{id, note}</summary>
    private sealed record ForeshadowDropParams(long Id, string Note);

    /// <summary>未回收提醒（GetUnpaidReminders，批次 2 白名单补充）：{minGapChapters}</summary>
    private sealed record ForeshadowRemindersParams(int MinGapChapters);

    /// <summary>伏笔词条关联（LinkEntry/UnlinkEntry，批次 2 白名单补充）：{id, entryId}</summary>
    private sealed record ForeshadowEntryLinkParams(long Id, long EntryId);

    /// <summary>
    /// 宿主路由请求（App.Navigate，批次 2 路由级混合架构）：{page}
    /// page 为前端 HashRouter 路径（/workbench /writing-desk /annotations /materials /worldbuilding /
    /// relation-graph /timeline /plot-planning /statistics /global-search /data-management /settings）。
    /// </summary>
    /// <summary>宿主路由（批次 6 扩参）：{page, chapterId(可省), offset(可省), length(可省)}；chapterId 有值时触发跳章定位。</summary>
    /// <summary>宿主路由（v0.6.3 P2-1 扩参）：entryId(可省)——宿主记录当前选中词条（内存态）。</summary>
    private sealed record NavigateParams(string Page, long? ChapterId = null, int? Offset = null, int? Length = null, long? EntryId = null);

    /// <summary>项目新建：{name, parentDir?}</summary>
    private sealed record ProjectCreateParams(string Name, string? ParentDir = null);

    /// <summary>库路径参数（Project.Open / Project.RemoveRecent）：{dbPath}</summary>
    private sealed record DbPathParams(string DbPath);

    /// <summary>
    /// 原生「另存为」对话框（v0.7.0）：在 UI 线程弹窗，返回用户选择的绝对路径（取消返回 null）。
    /// 用于草稿/稿件保存到自选磁盘位置；不写库、不改变项目数据。
    /// </summary>
    private static Task<string?> PickSaveFileAsync(PickSaveParams p)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            tcs.SetResult(null);
            return tcs.Task;
        }
        dispatcher.Invoke(() =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = string.IsNullOrWhiteSpace(p.Title) ? "保存草稿" : p.Title,
                FileName = string.IsNullOrWhiteSpace(p.DefaultName) ? "草稿.txt" : p.DefaultName,
                Filter = string.IsNullOrWhiteSpace(p.Filter)
                    ? "文本文件 (*.txt)|*.txt|Markdown (*.md)|*.md"
                    : p.Filter,
                AddExtension = true,
                OverwritePrompt = true,
            };
            tcs.SetResult(dialog.ShowDialog() == true ? dialog.FileName : null);
        });
        return tcs.Task;
    }

    /// <summary>写文本草稿（v0.7.0）：仅允许 .txt / .md，UTF-8 无 BOM；目标目录必须存在。</summary>
    private static void SaveTextFile(SaveTextParams p)
    {
        var path = Path.GetFullPath(p.Path ?? string.Empty);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".txt" or ".md" or ".markdown"))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "草稿仅支持保存为 .txt / .md 文件。");
        }
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            throw new MojingException(ErrorCode.InvalidArgument, "目标文件夹不存在，请重新选择保存位置。");
        }
        File.WriteAllText(path, p.Content ?? string.Empty, new UTF8Encoding(false));
    }

    // ================= v1.0.14：工作台项目级导出（自动分卷分章） =================

    /// <summary>项目导出参数：{dbPath, outDir(空=文档\茶间导出), format: txt-split|txt-single|markdown}。</summary>
    private sealed record ExportBundleParams(string DbPath, string? OutDir, string? Format);

    private sealed class ExportVolRow { public long Id { get; set; } public string Title { get; set; } = ""; public long SortOrder { get; set; } }
    private sealed class ExportChapRow
    {
        public long Id { get; set; }
        public long? VolumeId { get; set; }
        public string Title { get; set; } = "";
        public string BodyText { get; set; } = "";
        public long SortOrder { get; set; }
    }

    /// <summary>文件名净化：非法字符替换、限长、去尾点；空名回退。</summary>
    private static string SafeFileName(string name, string fallback)
    {
        var s2 = (name ?? string.Empty).Trim();
        foreach (var ch in Path.GetInvalidFileNameChars()) s2 = s2.Replace(ch, '_');
        s2 = s2.Replace('\r', '_').Replace('\n', '_').Replace('\t', '_');
        if (s2.Length > 60) s2 = s2[..60];
        s2 = s2.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(s2) ? fallback : s2;
    }

    /// <summary>
    /// 项目级导出：按库文件路径只读打开（无需先打开项目），卷按 sort_order、章按 sort_order 排序，
    /// 恒排除回收站章；txt-split = 每卷一个文件夹、每章一个 txt（UTF-8 BOM 保证记事本中文直读）+ 全文合并文件；
    /// txt-single / markdown = 单文件。返回 { projectName, volumeCount, chapterCount, outputPath }。
    /// </summary>
    private static async Task<object?> ExportProjectBundleAsync(ExportBundleParams p, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(p.DbPath) || !File.Exists(p.DbPath))
            throw new MojingException(ErrorCode.InvalidArgument, "项目库文件不存在，无法导出。");
        var outRoot = string.IsNullOrWhiteSpace(p.OutDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "茶间导出")
            : p.OutDir!;
        Directory.CreateDirectory(outRoot);

        await using var conn = new SqliteConnection($"Data Source={p.DbPath};Mode=ReadOnly");
        await conn.OpenAsync(ct);
        var projectName = await conn.ExecuteScalarAsync<string?>("SELECT name FROM Project ORDER BY id LIMIT 1")
                          ?? Path.GetFileNameWithoutExtension(p.DbPath);
        var vols = (await conn.QueryAsync<ExportVolRow>(
            "SELECT id, title, sort_order AS SortOrder FROM Volume ORDER BY sort_order, id")).ToList();
        var chaps = (await conn.QueryAsync<ExportChapRow>(
            "SELECT id, volume_id AS VolumeId, title, body_text AS BodyText, sort_order AS SortOrder " +
            "FROM Chapter WHERE deleted_at IS NULL ORDER BY sort_order, id")).ToList();

        var groups = vols
            .Select(v => (VolumeId: (long?)v.Id, Title: v.Title, Chapters: chaps.Where(c => c.VolumeId == v.Id).ToList()))
            .Where(g => g.Chapters.Count > 0)
            .Concat(new[] { (VolumeId: (long?)null, Title: "未分卷", Chapters: chaps.Where(c => c.VolumeId is null).ToList()) }
                .Where(g => g.Chapters.Count > 0))
            .ToList();

        var format = (p.Format ?? "txt-split").Trim().ToLowerInvariant();
        var safeProject = SafeFileName(projectName, "未命名项目");
        var root = Path.Combine(outRoot, safeProject);
        Directory.CreateDirectory(root);

        var combined = new StringBuilder();
        var volumeCount = 0;
        var chapterCount = 0;
        var volumeIndex = 0;

        if (format == "txt-split")
        {
            foreach (var g in groups)
            {
                volumeCount++;
                var folderName = g.VolumeId is null ? "00_未分卷" : $"{++volumeIndex:D2}_{SafeFileName(g.Title, "第" + volumeIndex + "卷")}";
                var dir = Path.Combine(root, folderName);
                Directory.CreateDirectory(dir);
                if (g.VolumeId is not null) combined.AppendLine("【" + g.Title + "】").AppendLine();
                var ci = 0;
                foreach (var c in g.Chapters)
                {
                    ci++;
                    chapterCount++;
                    var title = string.IsNullOrWhiteSpace(c.Title) ? $"第{ci}章" : c.Title;
                    var file = Path.Combine(dir, $"{ci:D3}_{SafeFileName(title, $"第{ci}章")}.txt");
                    File.WriteAllText(file, title + "\n\n" + (c.BodyText ?? string.Empty), new UTF8Encoding(true));
                    combined.AppendLine(title).AppendLine().AppendLine(c.BodyText ?? string.Empty).AppendLine();
                }
            }
            var combinedPath = Path.Combine(root, safeProject + "_全文.txt");
            File.WriteAllText(combinedPath, combined.ToString(), new UTF8Encoding(true));
            return new { projectName, volumeCount, chapterCount, outputPath = root };
        }

        if (format == "markdown")
        {
            foreach (var g in groups)
            {
                volumeCount++;
                if (g.VolumeId is not null) combined.AppendLine("# " + g.Title).AppendLine();
                foreach (var c in g.Chapters)
                {
                    chapterCount++;
                    combined.AppendLine("## " + (string.IsNullOrWhiteSpace(c.Title) ? $"第{chapterCount}章" : c.Title)).AppendLine();
                    combined.AppendLine(c.BodyText ?? string.Empty).AppendLine();
                }
            }
            var mdPath = Path.Combine(root, safeProject + ".md");
            File.WriteAllText(mdPath, combined.ToString(), new UTF8Encoding(false));
            return new { projectName, volumeCount, chapterCount, outputPath = mdPath };
        }

        // 默认：txt-single（卷分隔行 + 章标题 + 正文，单文件）
        foreach (var g in groups)
        {
            volumeCount++;
            if (g.VolumeId is not null) combined.AppendLine("—— " + g.Title + " ——").AppendLine();
            foreach (var c in g.Chapters)
            {
                chapterCount++;
                var title = string.IsNullOrWhiteSpace(c.Title) ? $"第{chapterCount}章" : c.Title;
                combined.AppendLine(title).AppendLine().AppendLine(c.BodyText ?? string.Empty).AppendLine();
            }
        }
        var txtPath = Path.Combine(root, safeProject + ".txt");
        File.WriteAllText(txtPath, combined.ToString(), new UTF8Encoding(true));
        return new { projectName, volumeCount, chapterCount, outputPath = txtPath };
    }

    /// <summary>原生文件夹选择框（v0.7.1）：选择项目保存位置等；取消返回 null。</summary>
    private static Task<string?> PickFolderAsync(PickFolderParams p)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            tcs.SetResult(null);
            return tcs.Task;
        }
        dispatcher.Invoke(() =>
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = string.IsNullOrWhiteSpace(p.Title) ? "选择文件夹" : p.Title,
                ShowNewFolderButton = true,
                SelectedPath = !string.IsNullOrWhiteSpace(p.InitialDir) && Directory.Exists(p.InitialDir)
                    ? p.InitialDir
                    : string.Empty,
            };
            tcs.SetResult(dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null);
        });
        return tcs.Task;
    }

    /// <summary>原生打开文件框（v0.7.1）：从磁盘打开项目库等；取消返回 null。</summary>
    private static Task<string?> PickOpenFileAsync(PickOpenFileParams p)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            tcs.SetResult(null);
            return tcs.Task;
        }
        dispatcher.Invoke(() =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = string.IsNullOrWhiteSpace(p.Title) ? "打开文件" : p.Title,
                Filter = string.IsNullOrWhiteSpace(p.Filter) ? "所有文件 (*.*)|*.*" : p.Filter,
                CheckFileExists = true,
            };
            tcs.SetResult(dialog.ShowDialog() == true ? dialog.FileName : null);
        });
        return tcs.Task;
    }

    /// <summary>键名参数（Preference.Get）：{key}</summary>
    private sealed record KeyParams(string Key);

    /// <summary>纪元名参数（Timeline.CreateEra）：{name}（sortOrder 由服务端自动追加末尾）。</summary>
    private sealed record EraCreateParams(string Name);
    private sealed record EraRenameParams(long EraId, string Name);
    private sealed record EraIdParams(long EraId);

    /// <summary>故事线参数（PlotBoard.CreateArc）：{name, kind}（color 由服务端按种类预填）。</summary>
    private sealed record ArcCreateParams(string Name, StoryArcKind Kind);

    /// <summary>词条图片参数（Entry.AddImage）：{entryId, filePath}（文件经 AssetService 白名单/大小校验后导入）。</summary>
    private sealed record EntryImageAddParams(int EntryId, string FilePath);

    /// <summary>词条图片行主键参数（Entry.RemoveImage）：{entryImageId}。</summary>
    private sealed record EntryImageIdParams(int EntryImageId);

    /// <summary>键值参数（Preference.Set）：{key, value}</summary>
    private sealed record KeyValueParams(string Key, string Value);

    /// <summary>浏览器侧栏导航参数（App.BrowserNavigate）：{url}（空/缺省=开关侧栏）。</summary>
    private sealed record BrowserNavigateParams(string Url);

    /// <summary>章节 id 参数（Load/ListVersions/GetAnnotations）：{chapterId}</summary>
    private sealed record ChapterIdParams(int ChapterId);

    /// <summary>保存正文：{chapterId, bodyText, wordCount, deltas[]}</summary>
    private sealed record SaveBodyParams(int ChapterId, string BodyText, int WordCount, IReadOnlyList<OffsetDelta> Deltas);

    /// <summary>创建版本快照：{chapterId, body, name, note, source(Manual/Auto/PreRestore/Import)}</summary>
    private sealed record CreateVersionParams(int ChapterId, string Body, string Name, string Note, VersionSource Source);

    /// <summary>全量同步批注：{chapterId, annotations[]}</summary>
    private sealed record AnnotationsParams(int ChapterId, IReadOnlyList<AnnotationDto> Annotations);

    /// <summary>双版本对比：{versionAId, versionBId}</summary>
    private sealed record CompareParams(int VersionAId, int VersionBId);

    /// <summary>恢复版本：{versionId}</summary>
    private sealed record VersionIdParams(int VersionId);

    /// <summary>区内换序：{kind, id, newVolumeId, newSortOrder}</summary>
    private sealed record NodeMoveParams(ChapterNodeKind Kind, int Id, int? NewVolumeId, int NewSortOrder);

    /// <summary>导出 TXT：{volumeId?, chapterIds?, volumeSeparator?, encoding, targetPath}</summary>
    private sealed record ExportTxtParams(int? VolumeId, IReadOnlyList<int>? ChapterIds, string? VolumeSeparator, ExportTextEncoding Encoding, string TargetPath);

    /// <summary>导出 Markdown：{volumeId?, chapterIds?, targetPath}</summary>
    private sealed record ExportMarkdownParams(int? VolumeId, IReadOnlyList<int>? ChapterIds, string TargetPath);

    /// <summary>保存对话框：{title?, defaultName?, filter?}</summary>
    private sealed record PickSaveParams(string? Title, string? DefaultName, string? Filter);

    /// <summary>写文本文件：{path, content}</summary>
    private sealed record SaveTextParams(string Path, string? Content);

    /// <summary>选择文件夹：{title?, initialDir?}</summary>
    private sealed record PickFolderParams(string? Title, string? InitialDir);

    /// <summary>选择文件：{title?, filter?}</summary>
    private sealed record PickOpenFileParams(string? Title, string? Filter);

    /// <summary>标题参数（ChapterTree.CreateVolume）：{title}</summary>
    private sealed record TitleParams(string Title);

    /// <summary>新建章：{volumeId(null=未分卷), title}</summary>
    private sealed record VolumeIdTitleParams(int? VolumeId, string Title);

    /// <summary>重命名节点：{kind(Chapter/Volume), id, newTitle}</summary>
    private sealed record NodeRenameParams(ChapterNodeKind Kind, int Id, string NewTitle);

    /// <summary>删除到回收站：{kind, id}</summary>
    private sealed record NodeDeleteParams(ChapterNodeKind Kind, int Id);

    /// <summary>素材检索：{keyword, tagNames[](可省), limit}</summary>
    private sealed record MaterialSearchParams(string Keyword, IReadOnlyList<string>? TagNames, int Limit);

    /// <summary>文件路径参数（Material.ImportFile）：{filePath}</summary>
    private sealed record FilePathParams(string FilePath);

    /// <summary>素材选区摘录：{materialId, start, end}（UTF-16 char 索引 0 基）</summary>
    private sealed record ExcerptCreateParams(long MaterialId, int Start, int End);

    /// <summary>文本摘录：{contentText, title(可省)}</summary>
    private sealed record ClipboardExcerptParams(string ContentText, string? Title);

    /// <summary>摘录 id 参数（Delete/SetFavorite/BuildInsertPayload）：{excerptId}</summary>
    private sealed record ExcerptIdParams(long ExcerptId);

    /// <summary>摘录收藏：{excerptId, favorite}</summary>
    private sealed record ExcerptFavoriteParams(long ExcerptId, bool Favorite);

    /// <summary>词条搜索：{keyword, entryType(可省，null=全部)}</summary>
    private sealed record EntrySearchParams(string Keyword, string? EntryType);

    /// <summary>词条 id 参数（GetDetail/Delete/GetRelations）：{entryId}</summary>
    private sealed record EntryIdParams(int EntryId);

    /// <summary>新建词条：{entryType, name, summary(可省)}</summary>
    private sealed record EntryCreateParams(string EntryType, string Name, string? Summary);

    /// <summary>更新词条：{entryId, name/summary/detailText(可省，null=该列不变)}</summary>
    private sealed record EntryUpdateParams(int EntryId, string? Name, string? Summary, string? DetailText);

    /// <summary>出场查询：{entryId, includeCandidates}</summary>
    private sealed record AppearanceParams(int EntryId, bool IncludeCandidates);

    /// <summary>更新事件：{eventId, edit(TimelineEventEditDto)}</summary>
    private sealed record UpdateEventParams(long EventId, TimelineEventEditDto Edit);

    /// <summary>剧情卡列表：{arcId(null=全书)}</summary>
    private sealed record ArcIdParams(long? ArcId);

    /// <summary>卡片流转：{cardId, newStatus, newSortOrder}</summary>
    private sealed record MoveCardParams(long CardId, PlotCardStatus NewStatus, int NewSortOrder);

    /// <summary>伏笔列表：{status(null=全部)}</summary>
    private sealed record ForeshadowStatusParams(ForeshadowStatus? Status);

    /// <summary>标记已回收：{id, payoffChapterId}</summary>
    private sealed record MarkPaidParams(long Id, long PayoffChapterId);

    /// <summary>每日统计：{range{from,to}}（DateOnly 按 ISO yyyy-MM-dd 传输）</summary>
    private sealed record DailyParams(DateRange Range);

    /// <summary>立即备份：{type(Manual/AutoExit/PreMigration/PreRestore)}</summary>
    private sealed record BackupTypeParams(BackupType Type);

    /// <summary>备份恢复：{backupPath, targetDir(可省=null=当前项目目录)}</summary>
    private sealed record RestoreParams(string BackupPath, string? TargetDir);

    /// <summary>完整性检查：{full}</summary>
    private sealed record IntegrityParams(bool Full);

    // ---- 批次 4 白名单对齐新增的参数记录（字段名经大小写不敏感匹配前端 camelCase） ----

    /// <summary>素材挂/摘标签：{materialId, tagName}</summary>
    private sealed record MaterialTagParams(long MaterialId, string TagName);

    /// <summary>纯文本导入素材：{rawText, sourceType, originRef(可省)}</summary>
    private sealed record MaterialImportTextParams(string RawText, SourceType SourceType, string? OriginRef);

    /// <summary>词条自定义字段保存：{entryId, definitionId, valueText}</summary>
    private sealed record EntrySaveFieldParams(int EntryId, int DefinitionId, string ValueText);

    /// <summary>新增词条别名：{entryId, aliasText}（返回新别名 id）</summary>
    private sealed record EntryAddAliasParams(int EntryId, string AliasText);

    /// <summary>删除词条别名：{aliasId}</summary>
    private sealed record EntryRemoveAliasParams(int AliasId);

    /// <summary>新增词条关系：{fromEntryId, toEntryId, relType, relText, bidirectional}（返回新关系 id）</summary>
    private sealed record EntryAddRelationParams(int FromEntryId, int ToEntryId, string RelType, string RelText, bool Bidirectional);

    /// <summary>删除词条关系：{relationId}</summary>
    private sealed record EntryRemoveRelationParams(int RelationId);

    /// <summary>提及 id 参数（Confirm/Ignore）：{mentionId}（Core 侧为 long）</summary>
    private sealed record MentionIdParams(long MentionId);

    /// <summary>时间线事件 id 参数（DeleteEvent/GetLinkedEntries）：{eventId}</summary>
    private sealed record TimelineEventIdParams(long EventId);

    /// <summary>事件-词条关联：{eventId, entryId, role(6 值枚举，按名传输)}</summary>
    private sealed record TimelineEntryLinkParams(long EventId, long EntryId, TimelineRole Role);

    /// <summary>剧情卡-事件关联：{cardId, eventId}</summary>
    private sealed record PlotCardEventParams(long CardId, long EventId);
}
