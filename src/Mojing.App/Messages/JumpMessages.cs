namespace Mojing.App.Messages;

/// <summary>
/// 跳转剧情卡请求消息（Modules/11 §4 JumpToPlotCard；发作者：全局搜索结果行/壳层跳转入口；
/// 订阅者：PlotBoardViewModel——切到卡片看板页签并定位目标卡）。
/// 因本批次禁止改 Mojing.Core，消息 record 暂由 Mojing.App 承载（先例：MaterialInsertRequestedMessage），
/// 后续 Core 收编时仅需替换本文件指向，收发两端类型名保持不变。
/// </summary>
/// <param name="CardId">目标剧情卡主键。</param>
public sealed record JumpToPlotCardMessage(long CardId);

/// <summary>
/// 跳转伏笔请求消息（Modules/11 §4 JumpToForeshadow；发作者：全局搜索结果行/壳层跳转入口；
/// 订阅者：PlotBoardViewModel——切到伏笔页签并定位目标伏笔行）。
/// </summary>
/// <param name="ForeshadowId">目标伏笔主键。</param>
public sealed record JumpToForeshadowMessage(long ForeshadowId);
