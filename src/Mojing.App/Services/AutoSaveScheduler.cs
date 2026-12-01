using System.Windows.Threading;

namespace Mojing.App.Services;

/// <summary>
/// 可替换的节拍计时器抽象（AutoSaveScheduler 的依赖倒置点）：产品实现走 UI 线程 DispatcherTimer，
/// 测试可注入假时钟（手动触发 Tick）验证防抖与 Flush 语义。
/// </summary>
public interface ITickTimer : IDisposable
{
    /// <summary>两次 Tick 之间的间隔。</summary>
    TimeSpan Interval { get; set; }

    /// <summary>计时器是否在运行。</summary>
    bool IsEnabled { get; set; }

    /// <summary>到点事件（防抖结束时触发一次）。</summary>
    event EventHandler? Tick;
}

/// <summary>
/// DispatcherTimer 适配器（所属 Mojing.App/Services）：把 UI 线程计时器包装成 ITickTimer，
/// 让防抖调度器与具体计时实现解耦。
/// </summary>
public sealed class DispatcherTickTimer : ITickTimer
{
    private readonly DispatcherTimer _timer = new(); // UI 线程节拍器（WPF 桌面单 UI 线程模型）

    /// <summary>构造：把 DispatcherTimer.Tick 转接为 ITickTimer.Tick。</summary>
    public DispatcherTickTimer()
    {
        _timer.Tick += (_, _) => Tick?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public TimeSpan Interval
    {
        get => _timer.Interval;
        set => _timer.Interval = value;
    }

    /// <inheritdoc />
    public bool IsEnabled
    {
        get => _timer.IsEnabled;
        set => _timer.IsEnabled = value;
    }

    /// <inheritdoc />
    public event EventHandler? Tick;

    /// <summary>停止计时器并释放（防抖调度器销毁时调用）。</summary>
    public void Dispose() => _timer.Stop();
}

/// <summary>
/// 自动保存防抖调度器（AD-008：5 秒无输入防抖单事务保存；所属 Mojing.App/Services）。
/// 职责：把"编辑器仍在输入"翻译成"重新计时"，把"防抖到点 / 手动 Flush"翻译成保存回调触发；
/// 间隔从 Preference editor.autosave_debounce_ms 读取（0 = 关闭自动保存，仅手动）。
/// 边界：本类不做任何数据操作——保存本身由 WritingDeskViewModel 执行。
/// </summary>
public sealed class AutoSaveScheduler : IDisposable
{
    private readonly ITickTimer _timer; // 防抖节拍器（可注入假时钟）
    private TimeSpan _debounce;         // 当前防抖时长（Preference 可改）
    private bool _pending;              // 是否存在待保存的编辑（NotifyContentChanged 置位）

    /// <param name="debounce">初始防抖时长；≤0 表示仅手动保存（不启动计时）。</param>
    /// <param name="timer">节拍器实现；缺省用 DispatcherTimer（UI 线程）。</param>
    public AutoSaveScheduler(TimeSpan debounce, ITickTimer? timer = null)
    {
        _debounce = debounce;
        _timer = timer ?? new DispatcherTickTimer();
        _timer.Tick += OnTimerTick;
    }

    /// <summary>防抖到点事件（订阅方执行保存动作；每轮防抖只触发一次）。</summary>
    public event EventHandler? DebounceElapsed;

    /// <summary>是否处于"仅手动保存"模式（防抖时长 ≤0，编辑不启动计时）。</summary>
    public bool IsManualOnly => _debounce <= TimeSpan.Zero;

    /// <summary>是否存在待保存编辑（切章/退出 Flush 的判定依据）。</summary>
    public bool HasPending => _pending;

    /// <summary>
    /// 更新防抖时长（Preference 变化后调用）；≤0 时停表进入仅手动模式。
    /// </summary>
    public void ChangeDebounce(TimeSpan debounce)
    {
        _debounce = debounce;
        if (IsManualOnly)
        {
            _timer.IsEnabled = false; // 仅手动：停表不再自动触发
        }
    }

    /// <summary>
    /// 编辑内容变化入口（TextChange → 重新计时）：重置计时器为整段防抖时长后重新倒数。
    /// 仅手动模式下不计时（保存完全由 Ctrl+S 驱动）。
    /// </summary>
    public void NotifyContentChanged()
    {
        if (IsManualOnly)
        {
            _pending = true; // 手动模式下仍记录"有脏改动"，Flush 语义保持一致
            return;
        }
        _pending = true;
        _timer.Interval = _debounce;
        _timer.IsEnabled = false; // 先停表再重启，实现"无输入 N 秒才触发"的防抖
        _timer.IsEnabled = true;
    }

    /// <summary>取消挂起的防抖（如章节切换后旧章的倒计时不再有意义）。</summary>
    public void CancelPending()
    {
        _timer.IsEnabled = false;
        _pending = false;
    }

    /// <summary>
    /// 立即冲刷挂起的保存（切章保护 / 退出前兜底）：停表并在确有挂起编辑时同步触发一次 DebounceElapsed。
    /// </summary>
    public void FlushPending()
    {
        _timer.IsEnabled = false;
        if (_pending)
        {
            _pending = false;
            DebounceElapsed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>到点：一轮防抖结束，清挂起标记并触发保存回调。</summary>
    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.IsEnabled = false; // 单发：触发后停表，下一轮编辑重新计时
        _pending = false;
        DebounceElapsed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>销毁调度器（停表 + 解除事件）。</summary>
    public void Dispose()
    {
        _timer.Tick -= OnTimerTick;
        _timer.Dispose();
    }
}
