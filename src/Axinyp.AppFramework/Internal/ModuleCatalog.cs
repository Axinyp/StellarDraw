using Axinyp.AppFramework.Abstractions.Modules;

namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 模块目录实现：装配完成后按启动顺序暴露，运行期插件激活时追加、卸载时移除。
/// 读取方拿到的是不可变快照，写入与读取通过写时复制切换，避免枚举期间被修改。
/// 宿主终结路径可清空其引用：调用方保留 builder 时，服务描述符仍持有本目录，
/// 不清空会让插件模块实例（及其 ALC）无法回收。
/// </summary>
internal sealed class ModuleCatalog : IModuleCatalog
{
    private readonly object _gate = new();
    private IReadOnlyList<ModuleRegistration> _modules;

    public ModuleCatalog(IReadOnlyList<ModuleRegistration> modules) => _modules = modules;

    public IReadOnlyList<ModuleRegistration> Modules => Volatile.Read(ref _modules);

    /// <summary>
    /// 追加运行期插件激活的模块注册；既有模块的相对顺序不变。
    /// </summary>
    internal void AddRuntime(ModuleRegistration registration)
    {
        lock (_gate)
        {
            var next = new List<ModuleRegistration>(_modules) { registration };
            Volatile.Write(ref _modules, next);
        }
    }

    /// <summary>
    /// 移除运行期插件的模块注册；插件容器释放前必须调用，避免目录继续持有插件模块实例。
    /// </summary>
    internal void RemoveRuntime(ModuleRegistration registration)
    {
        lock (_gate)
        {
            var next = new List<ModuleRegistration>(_modules.Count);
            foreach (var module in _modules)
            {
                if (!ReferenceEquals(module, registration)) next.Add(module);
            }
            Volatile.Write(ref _modules, next);
        }
    }

    /// <summary>
    /// 切断目录对模块注册的引用；仅由宿主终结路径调用，之后读取到的模块列表为空。
    /// </summary>
    internal void ReleaseModules()
    {
        lock (_gate)
        {
            Volatile.Write(ref _modules, []);
        }
    }
}
