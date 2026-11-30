namespace Mojing.Core.Messages;

/// <summary>
/// 提及扫描完成广播（Architecture/04 §4 消息登记表；ScanService → Worldview UI）。
/// 每完成一章扫描（单章重扫/全书重扫逐章）发送一条，驱动候选可视化面板刷新与计数徽标。
/// </summary>
/// <param name="ChapterId">本轮完成扫描的章节主键。</param>
/// <param name="CandidateCount">本章扫描完成后的候选（Candidate）提及总数。</param>
public sealed record MentionScanCompletedMessage(int ChapterId, int CandidateCount);
