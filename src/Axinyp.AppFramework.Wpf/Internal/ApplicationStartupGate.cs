namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>
/// 启动期间的退出请求门闩。
/// <see cref="WpfApplicationLifecycle.RunAsync"/> 在首次异步等待前登记本对象：
/// 此时宿主可能已启动、协调器却尚未注册，直接返回会把「启动尚未完成」误报成「清理完成」。
/// 退出请求等待这里的结果，取代协调器的注册时机成为可观察信号。
/// </summary>
/// <remarks>
/// 注册协调器表示启动已进入可停机阶段；协调器为 null 表示启动失败，且
/// <see cref="WpfApplicationLifecycle.RunAsync"/> 已完成停止与释放，等待方无需再清理。
/// 启动失败时若宿主释放失败，清理异常随结果一并发布：等待方必须收到失败，
/// 不能把「启动失败」统一当作「清理完成」。
/// 清理所有权（协调器或退出兜底）只允许认领一次：两条路径同时持有同一宿主会并发停止与释放。
/// </remarks>
internal sealed class ApplicationStartupGate
{
    private const int NoOwner = 0;
    private const int CoordinatorOwner = 1;
    private const int ExitFallbackOwner = 2;

    private readonly TaskCompletionSource<(CoordinatedShutdown? Coordinator, Exception? CleanupFailure)> _registration =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cleanupOwner;

    public Task<(CoordinatedShutdown? Coordinator, Exception? CleanupFailure)> Registration => _registration.Task;

    /// <summary>
    /// 认领清理所有权并发布协调器。返回 false 表示清理所有权已被退出兜底认领
    /// （或结论已由其他路径发布）：调用方不得发布协调器，否则等待方会绕开已有结论、
    /// 与退出兜底并发停止同一宿主。
    /// </summary>
    public bool TryRegister(CoordinatedShutdown coordinator)
    {
        if (Interlocked.CompareExchange(ref _cleanupOwner, CoordinatorOwner, NoOwner) != NoOwner)
            return false;

        if (_registration.TrySetResult((coordinator, null)))
            return true;

        // 结论已由「宿主尚未创建」等路径发布：撤回认领，启动路径按清理已被接管处理。
        Interlocked.CompareExchange(ref _cleanupOwner, NoOwner, CoordinatorOwner);
        return false;
    }

    /// <summary>
    /// 退出兜底认领清理所有权。返回 false 表示协调器已发布或另一次退出请求已认领：
    /// 清理与退出等待由所有者负责，不得再启动第二个清理。
    /// </summary>
    public bool TryClaimExitFallback()
        => Interlocked.CompareExchange(ref _cleanupOwner, ExitFallbackOwner, NoOwner) == NoOwner;

    public void FailWithoutCoordinator(Exception? cleanupFailure)
        => _registration.TrySetResult((null, cleanupFailure));
}
