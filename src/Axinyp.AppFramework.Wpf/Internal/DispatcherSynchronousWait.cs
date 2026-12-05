using System.Diagnostics;
using System.Windows.Threading;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>
/// Exit 回调内的有界同步等待。真实退出（<c>Application.Shutdown()</c> 的
/// <c>DoShutdown</c>/<c>Exit</c>）同步阻塞 Dispatcher 线程：排队到 Dispatcher 的续体
/// （例如宿主启动期的本地化初始化、消费者的 UI 收尾）只能靠嵌套消息泵推进。
/// 直接 <see cref="Task.Wait(TimeSpan)"/> 会让这些任务永远等不到派发，
/// 宿主启动与清理直到上限都无从开始。
/// </summary>
/// <remarks>
/// 只在调用线程属于一个存活的 Dispatcher 时泵消息；线程池或已关闭的 Dispatcher
/// 保持普通阻塞等待，语义与 <see cref="Task.Wait(TimeSpan)"/> 一致。
/// 泵消息期间排队中的操作会执行——这正是退出路径需要的语义：框架不取消业务排队的工作，
/// 只是让它们有机会在 Exit 返回前完成。
/// 停止嵌套帧只能在消息循环回到可派发点后生效：正在执行的 UI 回调不会被抢占，
/// 期限到达后等待会延后到该回调返回（协作式上限，不保证精确到期）。
/// </remarks>
internal static class DispatcherSynchronousWait
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// 在 <paramref name="budget"/> 内等待任务结束；到点未完成返回 false。
    /// 任务以失败或取消结束与原 <see cref="Task.Wait(TimeSpan)"/> 一致抛出聚合异常：
    /// 取消不是「清理完成」，两种等待分支必须给出相同语义。
    /// </summary>
    public static bool Wait(Task task, TimeSpan budget)
    {
        ArgumentNullException.ThrowIfNull(task);

        var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return WaitBlocking(task, budget);

        return WaitPumping(task, budget, dispatcher);
    }

    private static bool WaitBlocking(Task task, TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero)
            return IsCompletedSuccessfully(task);

        return task.Wait(budget);
    }

    private static bool WaitPumping(Task task, TimeSpan budget, Dispatcher dispatcher)
    {
        if (task.IsCompleted || budget <= TimeSpan.Zero)
            return IsCompletedSuccessfully(task);

        // 轮询而非挂续体：等待方本身可能在任务完成前把 Dispatcher 卡在这里，
        // 注册到 Dispatcher 的续体同样得不到派发。
        // 计时器不能用 DispatcherTimer：持续投递的 Normal 优先级工作会让 Background
        // 计时器永远轮不到，到达上限时嵌套帧也不能退出。线程池计时器 + Send 优先级的
        // 停止操作不依赖 Dispatcher 队列是否有空档（Send 在每个消息循环迭代中优先执行）。
        var frame = new DispatcherFrame();
        var startedAt = Stopwatch.GetTimestamp();
        var stopped = 0;
        using var timer = new Timer(_ =>
        {
            if (Volatile.Read(ref stopped) != 0)
                return;
            if (!task.IsCompleted && Stopwatch.GetElapsedTime(startedAt) < budget)
                return;

            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false));
            }
            catch (InvalidOperationException)
            {
                // Dispatcher 已开始/完成关闭：嵌套帧会随关闭退出，无需再停止。
            }
        }, state: null, PollInterval, PollInterval);

        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            Volatile.Write(ref stopped, 1);
        }

        return IsCompletedSuccessfully(task);
    }

    /// <summary>
    /// 单次终态读取：先确认任务已完成，再观察失败/取消。分开读会把
    /// 「已失败但 IsCompleted 尚未观察到」的瞬间当成仍在运行，或被调用方当成成功。
    /// </summary>
    private static bool IsCompletedSuccessfully(Task task)
    {
        if (!task.IsCompleted)
            return false;

        ThrowIfFailed(task);
        return true;
    }

    /// <summary>
    /// 与 <see cref="Task.Wait(TimeSpan)"/> 对齐：失败抛聚合异常；
    /// 取消同样抛 <see cref="AggregateException"/>（内含 <see cref="TaskCanceledException"/>），
    /// 绝不能把已取消的任务返回为「已完成」——调用方会据此发布成功结论。
    /// </summary>
    private static void ThrowIfFailed(Task task)
    {
        if (task.IsFaulted && task.Exception is { } aggregate)
            throw aggregate;
        if (task.IsCanceled)
            throw new AggregateException(new TaskCanceledException(task));
    }
}
