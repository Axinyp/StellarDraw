using Axinyp.AppFramework.Abstractions.Lifecycle;

namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 生命周期感知组件订阅的统一所有权。
/// 宿主与插件容器中的 <see cref="IApplicationLifetimeAware"/> 都经此挂接与退订：
/// 允许部分挂接失败时回滚，也允许包装器在清理前直接退订，
/// 而不必枚举 <c>IHostedService</c>（枚举会触发无关服务工厂）。
/// </summary>
internal sealed class LifetimeSubscriptionRegistry(ApplicationLifetime lifetime)
{
    private readonly object _gate = new();
    private readonly List<(IApplicationLifetimeAware Component, EventHandler<ApplicationState> Handler)> _entries = [];

    public void AttachAll(IEnumerable<IApplicationLifetimeAware> components)
    {
        foreach (var aware in components)
        {
            var component = aware;
            EventHandler<ApplicationState> handler = (_, state) => component.OnStateChanged(state);
            lock (_gate)
            {
                lifetime.StateChanged += handler;
                _entries.Add((component, handler));
            }
        }
    }

    /// <summary>
    /// 退订全部组件；可重复调用，外部保留 <see cref="ApplicationLifetime"/> 时不再回调已清理对象。
    /// </summary>
    public void DetachAll()
    {
        lock (_gate)
        {
            foreach (var (_, handler) in _entries)
                lifetime.StateChanged -= handler;
            _entries.Clear();
        }
    }
}
