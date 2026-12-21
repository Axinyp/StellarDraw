namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 运行期插件管理：查询插件状态，并在受信进程内装载、卸载与重装插件。
/// 所有写操作串行执行；插件代码被视作受信任代码，加载上下文只做依赖隔离，不提供安全沙箱。
/// 写操作仅在宿主启动成功且未请求停止时开放，否则返回 host-state。停机等待已准入的写操作完成。
/// 使用前需通过 <c>AddStartupPlugins</c> 配置插件根目录，运行期只能加载这些根目录下的插件子目录。
/// </summary>
public interface IPluginLifecycleService
{
    /// <summary>
    /// 读取当前已知插件（启动期发现与运行期装载）的状态快照。
    /// </summary>
    IReadOnlyList<PluginStateSnapshot> GetPlugins();

    /// <summary>
    /// 从已配置的插件根目录下装载单个插件子目录并完成激活。
    /// 插件 ID 重复、目录越界、清单无效、依赖未激活或激活失败时返回失败结果，不改变宿主状态。
    /// 上次卸载失败或回收未确认时，原目录和插件 ID 均拒绝重新装载，直至重启宿主。
    /// </summary>
    Task<PluginOperationResult> LoadAsync(string pluginDirectory, CancellationToken cancellationToken = default);

    /// <summary>
    /// 停止并卸载运行期装载的插件，执行受控 GC 与弱引用检查。
    /// 启动期发现的插件由宿主统一管理，不能单独卸载。存在活动依赖方时返回 dependency，不级联卸载。
    /// 当前协作调用链仍占用目标插件时，返回 self-wait，不启动卸载；可在回调返回后重试。
    /// 取得写入许可前取消会放弃请求；准入后取消只结束当前调用方的等待，不中断清理。
    /// 宿主仍接受请求时，可再次请求正在卸载的同一 ID，等待该事务的最终结论。
    /// 取消等待不代表已经释放；未指定取消令牌时等待事务结束。
    /// </summary>
    Task<PluginUnloadResult> UnloadAsync(string pluginId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 重新装载此前已卸载的插件；仅在上一次卸载确认回收后执行，否则返回失败并提示重启宿主。
    /// </summary>
    Task<PluginOperationResult> ReloadAsync(string pluginId, CancellationToken cancellationToken = default);
}
