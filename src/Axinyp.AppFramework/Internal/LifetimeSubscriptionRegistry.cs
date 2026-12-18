using Axinyp.AppFramework.Abstractions.Lifecycle;

namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 生命周期感知组件订阅的统一所有权。
/// 宿主与插件容器中的 <see cref="IApplicationLifetimeAware"/> 都经此挂接与退订：
/// 允许部分挂接失败时回滚，也允许包装器在清理前直接退订，
/// 而不必枚举 <c>IHostedService</c>（枚举会触发无关服务工厂）。
/// 运行期插件按插件粒度挂接与退订，不能影响其他插件的订阅。
/// </summary>
internal sealed class LifetimeSubscriptionRegistry(ApplicationLifetime lifetime)
{
    private readonly object _gate = new();
    private readonly List<(IApplicationLifetimeAware Component, EventHandler<ApplicationState> Handler)> _entries = [];

    public ApplicationState CurrentState => lifetime.State;

    /// <summary>
    /// 挂接单个组件；组件只被挂接一次，重复调用不会产生双重回调。
    /// </summary>
    public void Attach(IApplicationLifetimeAware component)
    {
        lock (_gate)
        {
            if (_entries.Any(entry => ReferenceEquals(entry.Component, component))) return;

            EventHandler<ApplicationState> handler = (_, state) => component.OnStateChanged(state);
            lifetime.StateChanged += handler;
            _entries.Add((component, handler));
        }
    }

    /// <summary>
    /// 退订指定组件；未挂接的组件被忽略，可重复调用。
    /// </summary>
    public void Detach(IApplicationLifetimeAware component)
    {
        lock (_gate)
        {
            for (var index = _entries.Count - 1; index >= 0; index--)
            {
                if (!ReferenceEquals(_entries[index].Component, component)) continue;
                lifetime.StateChanged -= _entries[index].Handler;
                _entries.RemoveAt(index);
            }
        }
    }

    public void AttachAll(IEnumerable<IApplicationLifetimeAware> components)
    {
        foreach (var component in components)
            Attach(component);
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
