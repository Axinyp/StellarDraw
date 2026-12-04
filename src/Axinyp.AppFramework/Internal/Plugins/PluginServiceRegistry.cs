using Axinyp.AppFramework.Abstractions.Modules;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 宿主构建成功后登记的「插件模块 → 插件服务容器」映射。
/// 生命周期协调器据此为插件模块构造 <see cref="ModuleContext"/>，并在启动任务阶段执行插件侧 <c>IStartupTask</c>。
/// 该映射只填充一次、运行期只读；容器释放仍由对应句柄独占。
/// </summary>
internal sealed class PluginServiceRegistry
{
    private IReadOnlyDictionary<IModule, IServiceProvider> _providers =
        new Dictionary<IModule, IServiceProvider>(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<IServiceProvider> _containers = [];

    /// <summary>插件模块对应的服务容器；宿主模块返回 null。</summary>
    public IServiceProvider? ProviderFor(IModule module)
        => Volatile.Read(ref _providers).TryGetValue(module, out var provider) ? provider : null;

    /// <summary>被接受插件的服务容器（登记顺序），供启动任务枚举。</summary>
    public IReadOnlyList<IServiceProvider> Containers => Volatile.Read(ref _containers);

    internal void Populate(IReadOnlyList<StartupPluginLoadHandle> acceptedHandles)
    {
        var providers = new Dictionary<IModule, IServiceProvider>(ReferenceEqualityComparer.Instance);
        var containers = new List<IServiceProvider>(acceptedHandles.Count);
        foreach (var handle in acceptedHandles)
        {
            var services = handle.PluginServices;
            if (services is null) continue;

            containers.Add(services);
            foreach (var module in handle.Modules)
                providers[module] = services;
        }

        Volatile.Write(ref _providers, providers);
        Volatile.Write(ref _containers, containers);
    }

    /// <summary>
    /// 宿主清理完成后清空容器引用：注册表可能随 builder 被调用方保留，
    /// 若继续持有插件 ServiceProvider 会阻止插件 ALC 被回收。
    /// </summary>
    public void Clear()
    {
        Volatile.Write(ref _providers, new Dictionary<IModule, IServiceProvider>(ReferenceEqualityComparer.Instance));
        Volatile.Write(ref _containers, []);
    }
}
