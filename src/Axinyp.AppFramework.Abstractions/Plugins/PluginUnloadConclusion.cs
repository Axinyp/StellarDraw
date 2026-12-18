namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 卸载事务的结论。
/// </summary>
public enum PluginUnloadConclusion
{
    /// <summary>受控 GC 后确认插件对象与加载上下文均已回收。</summary>
    Released,

    /// <summary>卸载已完成，但弱引用仍存活；不得立即重装，建议重启宿主。</summary>
    Unconfirmed,

    /// <summary>停止、服务容器释放或加载上下文卸载阶段失败。</summary>
    Failed,
}
