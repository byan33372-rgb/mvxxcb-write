using System.Threading.Channels;
using System.Text;
using System.Security.Cryptography;
using Mojing.Core;
using Mojing.Core.Enums;
using Mojing.Core.Parsing;
using Mojing.Core.Services;
using Mojing.Data.Database;

namespace Mojing.Data.Services;

/// <summary>
/// 素材导入队列服务（IMaterialImportService 实现，Architecture/04 §3 + Modules/03 §3）。
/// 主要职责：后台单工作线程串行消费（AD-042，避免多份大文件并发内存峰值）、
/// 六态状态机 Queued→Parsing→Succeeded/Failed/Duplicate/Cancelled（Modules/03 §3.1）、
/// 落库前零副作用（解析完成才走 IMaterialService.ImportParsedAsync 单事务写）、
/// sha256 指纹重复检测（命中→Duplicate，源文件保留）、进度与状态经 QueueChanged 事件上报、逐项取消。
/// 所属 Mojing.Data；解析经 IParserRegistry、落库经 IMaterialService 注入（均为 Core 契约）。
/// </summary>
public sealed class MaterialImportService : IMaterialImportService
{
    /// <summary>解析阶段在进度条上的落点（指纹→解析合并进 ImportPreviewAsync，占 0~60%）。</summary>
    private const double ProgressAfterParse = 60;

    /// <summary>重复检测完成后的进度落点。</summary>
    private const double ProgressAfterDuplicateCheck = 70;

    private readonly IProjectDbProvider _provider;        // 当前项目库（未打开时入队即拒绝）
    private readonly IMaterialService _materials;         // 落库/重复检测/预览（Core 契约）
    private readonly IParserRegistry _registry;           // 剪贴板内容解析（Core 契约）
    private readonly IClipboardSource? _clipboard;        // STA 剪贴板取值（UI 层注入；测试路径可空）

    private readonly Channel<WorkItem> _channel =         // 队列本体：无界通道 + 单读者串行消费
        Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly object _workerLock = new();          // 工作线程惰性启动锁
    private readonly object _itemsLock = new();           // 队列项快照列表锁
    private readonly List<WorkItem> _items = new();       // 全量队列项（含终态，供快照渲染）
    private Task? _worker;                                // 后台单工作线程任务
    private long _itemIdSeed;                             // 队列项 id 发生器（实例内自增）

    /// <summary>队列状态变更事件（六态上报；VM 负责调度回 UI 线程）。</summary>
    public event EventHandler<ImportQueueEventArgs>? QueueChanged;

    /// <param name="provider">当前项目库提供方（由 ProjectService 注入自身）。</param>
    /// <param name="materials">素材库服务（指纹/解析/落库经其完成，保证落库口径唯一）。</param>
    /// <param name="registry">解析器注册表（剪贴板内容解析）。</param>
    /// <param name="clipboard">STA 剪贴板取值实现（EnqueueClipboardAsync(ct) 路径必需；可为 null，届时该路径拒绝）。</param>
    public MaterialImportService(IProjectDbProvider provider, IMaterialService materials, IParserRegistry registry,
        IClipboardSource? clipboard = null)
    {
        _provider = provider;
        _materials = materials;
        _registry = registry;
        _clipboard = clipboard;
    }

    /// <summary>队列工作项（内部状态容器；终态后仍保留供快照）。</summary>
    private sealed class WorkItem
    {
        public long Id;                          // 队列项主键
        public string FileName = string.Empty;   // 显示名（文件名或 clipboard-html/clipboard-text）
        public SourceType SourceType;            // 来源类型
        public ImportQueueState State = ImportQueueState.Queued; // 当前状态
        public double Progress;                  // 0~100
        public long? MaterialId;                 // 成功落库的素材主键
        public string? ErrorCode;                // 失败错误码名
        public string? Message;                  // 中文提示
        public string? FilePath;                 // 文件路径（文件项）
        public string? Html;                     // CF_HTML 原文（剪贴板项）
        public string? PlainText;                // 纯文本（剪贴板项）
        public string? TitleOverride;            // 用户拟定标题（可空）
        public CancellationTokenSource Cts = new(); // 逐项取消令牌源

        /// <summary>转为对外快照记录。</summary>
        public ImportQueueItem ToSnapshot() => new(Id, FileName, SourceType, State, Progress, MaterialId, ErrorCode, Message);
    }

    // ============ 入队 ============

    /// <summary>
    /// 文件入队：存在性 + 扩展名可识别性前置校验（不可识别入队即拒绝，不入列）；
    /// 校验通过后写队列并惰性启动后台工作线程。
    /// </summary>
    /// <exception cref="MojingException">文件不存在 / 扩展名不可识别 / 未打开项目 → InvalidArgument。</exception>
    public async Task EnqueueFileAsync(string filePath, CancellationToken ct)
    {
        if (_provider.Current is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，无法导入素材。");
        }

        if (!File.Exists(filePath))
        {
            throw new MojingException(ErrorCode.InvalidArgument, $"文件不存在或已被移动：{filePath}。");
        }

        // 扩展名探测前置：无法识别的类型在入队时即拒绝（话术见 DetectFromFileExtension）
        var sourceType = _registry.DetectFromFileExtension(filePath);

        var item = new WorkItem
        {
            Id = Interlocked.Increment(ref _itemIdSeed),
            FileName = Path.GetFileName(filePath),
            SourceType = sourceType,
            FilePath = filePath,
        };
        AddItem(item);                       // 登记快照列表
        Publish(item);                       // Queued 初态上报
        EnsureWorker();                      // 惰性启动后台消费线程
        await _channel.Writer.WriteAsync(item, ct); // 入列（写端无界，不会阻塞）
    }

    /// <summary>
    /// 剪贴板入队（Architecture/04 §3 权威签名）：内容经 IClipboardSource（UI 层 STA 取值）注入。
    /// </summary>
    /// <exception cref="MojingException">未注入 IClipboardSource → InvalidArgument；剪贴板无文本 → ClipboardEmpty。</exception>
    public Task EnqueueClipboardAsync(CancellationToken ct)
    {
        if (_clipboard is null)
        {
            // 架构约束：剪贴板读取必须在 STA 线程（M0 §1.6），Core/Data 禁引 WPF——必须由 UI 层注入取值实现
            throw new MojingException(ErrorCode.InvalidArgument, "剪贴板导入需从软件界面发起。");
        }

        var html = _clipboard.GetHtml();
        var plainText = _clipboard.GetPlainText();
        return EnqueueClipboardAsync(html, plainText, null, ct);
    }

    /// <summary>
    /// 剪贴板入队重载（Modules/03 §11）：UI 层已取好内容时直接传入；html 与 plainText 均为空拒绝。
    /// </summary>
    /// <exception cref="MojingException">未打开项目 / 内容为空 → InvalidArgument / ClipboardEmpty。</exception>
    public async Task EnqueueClipboardAsync(string? html, string? plainText, string? title, CancellationToken ct)
    {
        if (_provider.Current is null)
        {
            throw new MojingException(ErrorCode.InvalidArgument, "尚未打开任何项目，无法导入素材。");
        }

        bool hasHtml = !string.IsNullOrWhiteSpace(html);
        bool hasText = !string.IsNullOrWhiteSpace(plainText);
        if (!hasHtml && !hasText)
        {
            throw new ParseMojingException(ParseErrorCode.ClipboardEmpty, "剪贴板中没有可导入的文本。");
        }

        var item = new WorkItem
        {
            Id = Interlocked.Increment(ref _itemIdSeed),
            FileName = hasHtml ? "clipboard-html" : "clipboard-text", // 解析器按此提示选择 CF_HTML/纯文本路径
            SourceType = SourceType.Clipboard,
            Html = hasHtml ? html : null,
            PlainText = hasText ? plainText : null,
            TitleOverride = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
        };
        AddItem(item);
        Publish(item);
        EnsureWorker();
        await _channel.Writer.WriteAsync(item, ct);
    }

    /// <summary>队列项当前快照（线程安全副本）。</summary>
    public IReadOnlyList<ImportQueueItem> Snapshot()
    {
        lock (_itemsLock)
        {
            return _items.Select(i => i.ToSnapshot()).ToList();
        }
    }

    /// <summary>
    /// 取消指定队列项（仅 Queued/Parsing 允许，Modules/03 §3.1）：置逐项取消令牌；
    /// 已处于终态（Succeeded/Failed/Duplicate/Cancelled）的项为无操作。
    /// </summary>
    public Task CancelAsync(long itemId, CancellationToken ct)
    {
        WorkItem? item;
        lock (_itemsLock)
        {
            item = _items.FirstOrDefault(i => i.Id == itemId);
        }

        if (item is null || item.State is not (ImportQueueState.Queued or ImportQueueState.Parsing))
        {
            return Task.CompletedTask; // 终态/未知项：取消为无操作（幂等）
        }

        item.Cts.Cancel(); // 触发逐项令牌：解析中断即丢弃内存中间态，落库前零副作用
        SetState(item, ImportQueueState.Cancelled, item.Progress, "已取消。"); // 立即上报（不等工作线程轮询）
        return Task.CompletedTask;
    }

    // ============ 后台消费 ============

    /// <summary>惰性启动后台单工作线程（首次入队时创建；进程生命周期内常驻消费通道）。</summary>
    private void EnsureWorker()
    {
        lock (_workerLock)
        {
            if (_worker is null || _worker.IsCompleted)
            {
                _worker = Task.Run(ConsumeLoopAsync); // 单工作线程：同一时刻只处理一个队列项（AD-042）
            }
        }
    }

    /// <summary>消费主循环：逐项取流→流水线；循环随通道闭合/进程退出结束。</summary>
    private async Task ConsumeLoopAsync()
    {
        await foreach (var item in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            await ProcessItemAsync(item).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 单队列项流水线（Modules/03 §3.2）：解析（含指纹/重复检测）→ 单事务落库 → 广播；
    /// 取消/失败/重复分别落 Cancelled/Failed/Duplicate 终态；所有异常转译为中文话术，禁止裸抛。
    /// </summary>
    private async Task ProcessItemAsync(WorkItem item)
    {
        SetState(item, ImportQueueState.Parsing, 5, null); // 进入解析态
        var ct = item.Cts.Token;
        try
        {
            if (item.FilePath is not null)
            {
                await ProcessFileItemAsync(item, ct);
            }
            else
            {
                await ProcessClipboardItemAsync(item, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户取消：静默终态（M0 §4.2：无提示），内存中间态丢弃
            SetState(item, ImportQueueState.Cancelled, item.Progress, "已取消。");
        }
        catch (ParseMojingException pex)
        {
            // 解析失败：错误码 + 中文话术进 Failed（行内可重试=重新入列，Modules/03 §3.1）
            SetState(item, ImportQueueState.Failed, item.Progress, pex.UserMessage,
                errorCode: pex.ParseCode.ToString());
        }
        catch (MojingException mex)
        {
            // 业务失败（项目未开/素材异常等）：同样转译上报
            SetState(item, ImportQueueState.Failed, item.Progress, mex.UserMessage,
                errorCode: mex.Code.ToString());
        }
        catch (Exception ex)
        {
            // 未预期异常兜底：不得让工作线程死亡（Architecture/06 禁止裸抛）
            SetState(item, ImportQueueState.Failed, item.Progress,
                $"导入失败：{ex.GetType().Name}（详情见日志）。", errorCode: ParseErrorCode.Unknown.ToString());
        }
    }

    /// <summary>文件项流水线：ImportPreviewAsync（[1]指纹+[2]重复+[3]解析）→ 命中即 Duplicate，否则落库。</summary>
    private async Task ProcessFileItemAsync(WorkItem item, CancellationToken ct)
    {
        var preview = await _materials.ImportPreviewAsync(item.FilePath!, ct); // 全程不落库（零副作用）
        SetState(item, ImportQueueState.Parsing, ProgressAfterParse, null);

        if (preview.FingerprintHit)
        {
            // 指纹命中=精确重复：转 Duplicate 终态，源文件保留（AD-063 默认跳过；"仍导入"由 UI 经 ImportFileAsync 直达）
            SetState(item, ImportQueueState.Duplicate, 100,
                "已存在相同指纹的素材，默认跳过导入，源文件保留。");
            return;
        }

        // 落库瞬间禁用取消：传入 CancellationToken.None，避免写事务中途取消产生半成品（Modules/03 §3.1）
        var dto = await _materials.ImportParsedAsync(new MaterialImportRequest(
            preview.Title, preview.SourceType, item.FilePath!, JoinChapters(preview.Parsed),
            preview.SourceSha256), CancellationToken.None);
        SetState(item, ImportQueueState.Succeeded, 100, $"导入成功（{preview.Chapters.Count} 章 / {preview.TotalChars} 字）。",
            materialId: dto.Id);
    }

    /// <summary>剪贴板项流水线：解析（不切章）→ 指纹（文本 UTF-8）→ 重复检测 → 落库。</summary>
    private async Task ProcessClipboardItemAsync(WorkItem item, CancellationToken ct)
    {
        // 构造解析流：优先 CF_HTML（M0 §1.6），无则纯文本
        string raw = item.Html ?? item.PlainText!;
        var bytes = Encoding.UTF8.GetBytes(raw);
        var parser = _registry.Resolve(SourceType.Clipboard);
        string text;
        using (var ms = new MemoryStream(bytes))
        {
            // 剪贴板不执行章节切分（M0 §1.6）：SplitOptions 强制关闭
            var parsed = await parser.ParseAsync(
                new ParseRequest(SourceType.Clipboard, ms, item.FileName, new ChapterSplitOptions(Enabled: false)), ct);
            text = parsed.Chapters.Count > 0 ? parsed.Chapters[0].BodyText : string.Empty;
        }

        SetState(item, ImportQueueState.Parsing, ProgressAfterParse, null);
        var title = item.TitleOverride ?? DeriveClipboardTitle(text);
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(); // 文本指纹（Modules/03 §5）
        var dup = await _materials.CheckDuplicateAsync(sha256, title, ct);
        SetState(item, ImportQueueState.Parsing, ProgressAfterDuplicateCheck, null);

        if (dup.FingerprintHit)
        {
            SetState(item, ImportQueueState.Duplicate, 100, "剪贴板内容与既有素材指纹相同，默认跳过导入。");
            return;
        }

        // 溯源 ref=clipboard://<导入时刻 ISO-8601 UTC>（M0 §6 origin_ref 规则）
        var originRef = $"clipboard://{DateTime.UtcNow.ToString("O")}";
        var dto = await _materials.ImportParsedAsync(
            new MaterialImportRequest(title, SourceType.Clipboard, originRef, text, sha256),
            CancellationToken.None); // 落库瞬间禁用取消（零副作用纪律）
        SetState(item, ImportQueueState.Succeeded, 100, $"导入成功（{text.Length} 字）。", materialId: dto.Id);
    }

    /// <summary>状态流转：去重后更新快照并发布事件（终态间互转不会重复发布）。</summary>
    private void SetState(WorkItem item, ImportQueueState state, double progress, string? message,
        long? materialId = null, string? errorCode = null)
    {
        lock (_itemsLock)
        {
            if (item.State == state && item.Progress == progress)
            {
                return; // 同态去重：防止取消竞态下重复发布（CancelAsync 与工作线程并发）
            }

            item.State = state;
            item.Progress = Math.Clamp(progress, 0, 100);
            if (message is not null)
            {
                item.Message = message;
            }

            item.MaterialId = materialId ?? item.MaterialId; // 终态回填素材 id
            item.ErrorCode = errorCode ?? (state == ImportQueueState.Failed ? item.ErrorCode : null);
        }

        Publish(item);
    }

    /// <summary>发布状态事件（快照已加锁更新，事件在锁外发布防 UI 回调死锁）。</summary>
    private void Publish(WorkItem item)
    {
        ImportQueueItem snapshot;
        lock (_itemsLock)
        {
            snapshot = item.ToSnapshot();
        }

        QueueChanged?.Invoke(this, new ImportQueueEventArgs(
            snapshot.ItemId, snapshot.State, snapshot.Progress, snapshot.Message,
            snapshot.MaterialId, snapshot.ErrorCode));
    }

    /// <summary>登记队列项（快照列表；终态项保留供 UI 历史展示）。</summary>
    private void AddItem(WorkItem item)
    {
        lock (_itemsLock)
        {
            _items.Add(item);
        }
    }

    /// <summary>章节拼接（M0 §2 落库口径：每章=标题行+空行+正文，章间空行）。</summary>
    private static string JoinChapters(ParsedDocument parsed)
    {
        var sb = new StringBuilder();
        foreach (var chapter in parsed.Chapters)
        {
            if (sb.Length > 0)
            {
                sb.Append("\n\n");
            }

            if (!string.IsNullOrEmpty(chapter.Title))
            {
                sb.Append(chapter.Title).Append("\n\n");
            }

            sb.Append(chapter.BodyText);
        }

        return sb.ToString();
    }

    /// <summary>剪贴板默认标题：首行 ≤20 字（Modules/03 §8.1 口径）。</summary>
    private static string DeriveClipboardTitle(string text)
    {
        int lineEnd = text.IndexOf('\n');
        var firstLine = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (firstLine.Length == 0)
        {
            return "剪贴板素材";
        }

        return firstLine.Length <= 20 ? firstLine : firstLine[..20];
    }
}
