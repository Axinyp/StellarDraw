namespace Axinyp.AppFramework.Abstractions.Collaboration;

/// <summary>宿主或单插件拥有的后台工作。退出时取消并等待已登记任务，不跟踪自行启动的任务。</summary>
public interface IBackgroundTasks
{
    /// <summary>当前所有者正在执行的任务标识。</summary>
    IReadOnlyList<string> Running { get; }

    /// <summary>在线程池执行，拒绝同一所有者重复使用在途标识。调用方应等待返回任务。</summary>
    Task RunAsync(string id, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default);

    /// <summary>请求取消指定任务，不等待任务退出。</summary>
    bool Cancel(string id);
}
