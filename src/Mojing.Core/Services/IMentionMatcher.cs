using Mojing.Core.Dtos;

namespace Mojing.Core.Services;

/// <summary>
/// 提及匹配器（Architecture/04 §3 权威签名）：模式集重建 + 全文多模式匹配的纯内存组件。
/// </summary>
/// <remarks>
/// 模式集 = 词条正名 + 别名；AD-025 红线：模式 &lt;2 个 UTF-16 字符不入自动扫描（单字别名可登记但排除），
/// 过滤在本实现内强制执行。词条/别名增删改后由扫描服务调用 Rebuild 重建（重建与 MatchAll 的并发由实现类串行化）。
/// 匹配语义：一次遍历产出全部命中；左端点优先 + 最长优先消解重叠（Modules/04 提及识别口径）；
/// 同文本多模式（同名词条）各自保留一条命中，交由上层逐词条生成候选（Modules/04 §9.2 禁止自动消歧）。
/// </remarks>
public interface IMentionMatcher
{
    /// <summary>
    /// 重建模式集（全量替换：内部丢弃旧自动机，构建新自动机）。
    /// </summary>
    /// <param name="patterns">(EntryId, Pattern) 模式集；空/单字符模式自动忽略（AD-025）。</param>
    void Rebuild(IReadOnlyList<(int EntryId, string Pattern)> patterns);

    /// <summary>
    /// 扫描文本，返回消解重叠后的命中列表（按 Start 升序）。
    /// </summary>
    /// <param name="text">被扫文本（UTF-16；偏移 0 基 char，AD-007）。</param>
    IReadOnlyList<MatchHit> MatchAll(string text);
}
