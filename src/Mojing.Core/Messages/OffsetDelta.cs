namespace Mojing.Core;

/// <summary>
/// 正文偏移增量（Architecture/04 §3 权威定义）：编辑器上报的一次编辑在正文中的位置变化。
/// Position=变更点（UTF-16 char 索引 0 基，AD-007）；Delta=该点造成的字符数变化（插入为正、删除为负）。
/// 下游按 Deltas 顺序累加即可将既有偏移平移到新正文坐标（批注锚点跟随主机制，Architecture/05 §5）。
/// </summary>
public readonly record struct OffsetDelta(int Position, int Delta);
