using System;
using CommunityToolkit.Mvvm.Messaging;
using Mojing.Core.Diagnostics;
using Mojing.Core.Messages;

namespace Mojing.App.Bridge;

/// <summary>
/// Bridge 事件推送桥（批次 2：宿主→React 单向事件通道；所属 Mojing.App/Bridge）。
/// 职责：订阅 Mojing.Core 既有 WeakReferenceMessenger 广播（Architecture/04 §4 消息登记表），
///       逐条转译为 {kind:'event', name, payload} JSON 经 BridgeHost.PushEvent 推给 React 前端；
///       前端 bridgeClient.subscribe(name, listener) 即可接收（bridgeClient.ts 已定义事件接收协议）。
/// 事件名即 Core 消息名（前端按名订阅，语义与 Desktop 侧一致）：
///   ChapterSaved / MaterialChanged / MaterialExcerptChanged / EntriesChanged / StatsChanged /
///   TimelineChanged / CardStatusChanged / ForeshadowChanged。
/// 说明：指令清单中的 ImportQueueChanged 在 Mojing.Core/Messages 尚无对应广播消息——素材导入完成后
///       实际广播的是 MaterialChangedMessage（Created），故导入队列联动经 MaterialChanged 事件承载；
///       如需独立 ImportQueueChanged 事件，须先在 Core 层新增消息（本 Agent 无权改 Core 既有文件）。
/// 载荷规则：只传 ID/元数据（与 Core 消息契约一致，不携带正文内容——日志与事件红线）。
/// 线程规则：Core 消息可能从后台事务线程发送；PushEvent 内部已调度回 UI 线程，此处无需额外调度。
/// </summary>
public sealed class BridgeEventPusher : IDisposable
{
    private readonly BridgeHost _host;
    private readonly ILogWriter _log;

    /// <param name="host">WebView2 宿主（DI 单例；PushEvent 发送端）。</param>
    /// <param name="log">日志写入器（DI 单例；推送链路留证）。</param>
    public BridgeEventPusher(BridgeHost host, ILogWriter log)
    {
        _host = host;
        _log = log;

        // ---- 订阅登记：同一接收者 token（this）+ 内联转译（WeakReferenceMessenger，Architecture/04 §4）----
        WeakReferenceMessenger.Default.Register<ChapterSavedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnChapterSaved(m));
        WeakReferenceMessenger.Default.Register<MaterialChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnMaterialChanged(m));
        WeakReferenceMessenger.Default.Register<MaterialExcerptChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnMaterialExcerptChanged(m));
        WeakReferenceMessenger.Default.Register<EntriesChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnEntriesChanged(m));
        WeakReferenceMessenger.Default.Register<StatsChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnStatsChanged(m));
        WeakReferenceMessenger.Default.Register<TimelineChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnTimelineChanged(m));
        WeakReferenceMessenger.Default.Register<CardStatusChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnCardStatusChanged(m));
        WeakReferenceMessenger.Default.Register<ForeshadowChangedMessage>(this, (r, m) => ((BridgeEventPusher)r).OnForeshadowChanged(m));
    }

    /// <summary>宿主窗口关闭时调用：注销全部订阅（防 Messenger 强引用悬挂与重复推送）。</summary>
    public void Dispose() => WeakReferenceMessenger.Default.UnregisterAll(this);

    // ---- 各消息 → 事件转译（事件名 = Core 消息名；payload 键经 BridgeHost camelCase 序列化） ----

    /// <summary>章节保存完成 → 事件 ChapterSaved：{chapterId, savedAtUtc, deltas}（deltas 空=整章级替换）。</summary>
    private void OnChapterSaved(ChapterSavedMessage m)
        => _host.PushEvent("ChapterSaved", new { m.ChapterId, SavedAtUtc = m.SavedAtUtc, m.Deltas });

    /// <summary>素材变更 → 事件 MaterialChanged：{materialId, changeKind}（含导入完成 Created，联动导入队列页面）。</summary>
    private void OnMaterialChanged(MaterialChangedMessage m)
        => _host.PushEvent("MaterialChanged", new { m.MaterialId, m.ChangeKind });

    /// <summary>摘录变更 → 事件 MaterialExcerptChanged：{excerptId, changeKind}。</summary>
    private void OnMaterialExcerptChanged(MaterialExcerptChangedMessage m)
        => _host.PushEvent("MaterialExcerptChanged", new { m.ExcerptId, m.ChangeKind });

    /// <summary>词条集合变更 → 事件 EntriesChanged：{entryIds, kind}（设定库/关系图/一致性面板联动）。</summary>
    private void OnEntriesChanged(EntriesChangedMessage m)
        => _host.PushEvent("EntriesChanged", new { m.EntryIds, m.Kind });

    /// <summary>写作统计变更 → 事件 StatsChanged：{statDate}（统计与进度页/状态栏联动）。</summary>
    private void OnStatsChanged(StatsChangedMessage m)
        => _host.PushEvent("StatsChanged", new { m.StatDate });

    /// <summary>时间线变更 → 事件 TimelineChanged：{eventIds}（受影响事件 id 集合）。</summary>
    private void OnTimelineChanged(TimelineChangedMessage m)
        => _host.PushEvent("TimelineChanged", new { m.EventIds });

    /// <summary>剧情卡状态流转 → 事件 CardStatusChanged：{cardId, oldStatus, newStatus}。</summary>
    private void OnCardStatusChanged(CardStatusChangedMessage m)
        => _host.PushEvent("CardStatusChanged", new { m.CardId, m.OldStatus, m.NewStatus });

    /// <summary>伏笔变更 → 事件 ForeshadowChanged：{foreshadowId}。</summary>
    private void OnForeshadowChanged(ForeshadowChangedMessage m)
        => _host.PushEvent("ForeshadowChanged", new { m.ForeshadowId });
}
