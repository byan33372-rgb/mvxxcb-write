namespace Mojing.App.Modules.Materials;

/// <summary>
/// 素材插入正文请求消息（Architecture/04 §4 登记 ExcerptInsertRequested / MaterialInsertRequested；
/// 因本任务禁止改 Mojing.Core，消息 record 暂由 Mojing.App 承载实现——Core 侧登记文案见 Docs/Architecture/04 §4，
/// 后续若 Core 收编此二消息，仅需替换本文件的 using 指向，收发两端类型名保持不变）。
/// 发起方：素材中心"插入正文"按钮 / 素材抽屉；订阅方：WritingDeskViewModel（光标处原子插入 + 触发自动保存环）。
/// </summary>
/// <param name="MaterialId">待插入素材主键（编辑器侧经 IMaterialService.BuildInsertPayloadAsync 取载荷）。</param>
public sealed record MaterialInsertRequestedMessage(long MaterialId);

/// <summary>摘录插入正文请求消息（AD-040 摘录一等公民：插入正文优先从摘录进行）。</summary>
/// <param name="ExcerptId">待插入摘录主键（编辑器侧经 IMaterialExcerptService.BuildInsertPayloadAsync 取载荷）。</param>
public sealed record ExcerptInsertRequestedMessage(long ExcerptId);
