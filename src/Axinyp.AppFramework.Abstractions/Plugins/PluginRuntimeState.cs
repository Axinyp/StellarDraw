namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 运行期插件对外可见的生命周期状态。
/// </summary>
public enum PluginRuntimeState
{
    /// <summary>程序集已装载，但尚未参与宿主生命周期。</summary>
    Loaded,

    /// <summary>模块已初始化并启动，服务可被插件自身解析。</summary>
    Active,

    /// <summary>已收到停止请求，正在停止模块。</summary>
    StopRequested,

    /// <summary>模块已停止；资源可能尚未释放。</summary>
    Stopped,

    /// <summary>服务容器与模块引用已释放，加载上下文等待卸载。</summary>
    Disposed,

    /// <summary>加载上下文已卸载。</summary>
    Unloaded,

    /// <summary>启动失败且已回滚。</summary>
    Faulted,
}
