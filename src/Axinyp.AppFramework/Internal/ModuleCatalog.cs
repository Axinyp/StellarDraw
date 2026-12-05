using Axinyp.AppFramework.Abstractions.Modules;

namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 冻结的模块目录实现。
/// 宿主终结路径可清空其引用：调用方保留 builder 时，服务描述符仍持有本目录，
/// 不清空会让插件模块实例（及其 ALC）无法回收。
/// </summary>
internal sealed class ModuleCatalog : IModuleCatalog
{
    private IReadOnlyList<ModuleRegistration> _modules;

    public ModuleCatalog(IReadOnlyList<ModuleRegistration> modules) => _modules = modules;

    public IReadOnlyList<ModuleRegistration> Modules => Volatile.Read(ref _modules);

    /// <summary>
    /// 切断目录对模块注册的引用；仅由宿主终结路径调用，之后读取到的模块列表为空。
    /// </summary>
    internal void ReleaseModules() => Volatile.Write(ref _modules, []);
}
