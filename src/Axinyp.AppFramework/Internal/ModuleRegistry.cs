using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Internal;

/// <summary>Host 构建前暂存模块注册，确保能先计算完整依赖图再修改 DI 服务集合。</summary>
internal sealed class ModuleRegistry
{
    private const string AbandonedMessage =
        "上一次模块装配已终结失败，暂存模块已丢弃且 builder 不可复用；请重建 HostApplicationBuilder。";

    private const string MaterializedMessage =
        "模块已完成装配，Host.Build 后不能再添加模块或装载插件。";

    private const string MaterializingMessage =
        "模块正在装配，不能在模块 ConfigureServices 内再登记模块或装载插件。";

    private const string RebuildMessage =
        "模块正在装配，不能在模块回调内再次构建同一个 builder。";

    // 插件模块与宿主模块共享排序，但服务写入各自的插件容器，不进入宿主根集合。
    private readonly List<(IModule Module, PluginModuleTarget? Target)> _modules = [];
    private bool _faulted;
    private bool _materializing;

    public bool IsMaterialized { get; private set; }

    /// <summary>
    /// 终结性装配失败后丢弃暂存模块并禁止复用。插件句柄随宿主构建失败一起释放，
    /// 此时保留模块引用（含插件 ALC 中的实例）会阻止回收；重试也没有意义。
    /// 纯宿主模块的排序失败仍走 <see cref="Materialize"/> 的可重试路径。
    /// </summary>
    public void Discard()
    {
        _modules.Clear();
        _faulted = true;
    }

    /// <summary>拒绝在已终结失败、装配进行中或已装配的 builder 上继续登记模块或装载插件。</summary>
    public void EnsureUsable()
    {
        if (_faulted)
            throw new InvalidOperationException(AbandonedMessage);
        // 装配进行中新增的注册不在已取快照内：外层构建已判定没有插件状态，
        // 放行只会留下返回普通 Host 后无人负责释放的句柄。
        if (_materializing)
            throw new InvalidOperationException(MaterializingMessage);
        // 已装配的 builder 无法再接收服务注册：此时装载插件只会留下宿主不拥有的句柄。
        if (IsMaterialized)
            throw new InvalidOperationException(MaterializedMessage);
    }

    /// <summary>
    /// 构建入口的重入检查：模块回调（<c>GetDescriptor</c>/<c>ConfigureServices</c>）内再次构建同一个 builder 时，
    /// 内层可能先返回可用的插件宿主，而外层随后因服务集合冻结失败，并在清理分支里释放内层正在使用的插件状态。
    /// 必须在外层进入拥有清理责任的 try 之前拒绝。
    /// </summary>
    public void EnsureNotMaterializing()
    {
        if (_materializing)
            throw new InvalidOperationException(RebuildMessage);
    }

    /// <summary>
    /// 构建入口的重复构建检查：已装配的 builder 再次构建时，失败分支会释放首个宿主持有的同一份插件状态
    /// （插件容器与服务映射随之失效）。必须在进入清理区之前拒绝。
    /// </summary>
    public void EnsureNotMaterialized()
    {
        if (IsMaterialized)
            throw new InvalidOperationException("模块已完成装配，不能重复构建同一个 builder。");
    }

    public void Add(IModule module, PluginModuleTarget? target = null)
    {
        EnsureUsable();
        _modules.Add((module, target));
    }

    public (IReadOnlyList<ModuleRegistration> Modules, IReadOnlyList<PluginModuleFailure> Failures) Materialize(
        IServiceCollection services, IConfiguration configuration)
    {
        if (_faulted)
            throw new InvalidOperationException(AbandonedMessage);
        if (IsMaterialized)
            throw new InvalidOperationException("模块只能装配一次。");

        var pending = _modules.ToArray();
        // 从取快照到 ConfigureServices 结束都处于「装配中」：读取模块描述、排序与配置
        // 都会执行外部代码，期间新增的模块/插件不在本轮快照内，放行只会留下无人释放的句柄。
        // 排序失败发生在本轮任何服务写入之前，恢复后可重试，故不标记终结性失败。
        _materializing = true;
        try
        {
            var failures = new List<PluginModuleFailure>();
            var failedTargets = new HashSet<PluginModuleTarget>();
            var entries = new List<(IModule Module, PluginModuleTarget? Target, ModuleDescriptor Descriptor)>(pending.Length);
            foreach (var entry in pending)
            {
                if (entry.Target is not null && failedTargets.Contains(entry.Target)) continue;
                ModuleDescriptor descriptor;
                try
                {
                    descriptor = GetDescriptor(entry.Module);
                }
                catch (Exception exception) when (entry.Target is not null)
                {
                    if (!TryFailOptionalTarget(entry.Target, exception, failures, failedTargets))
                    {
                        _faulted = true;
                        _modules.Clear();
                        throw PluginAssemblyFailures.Required(
                            PluginAssemblyFailures.ConfigureServicesStage,
                            entry.Target.Handle.Descriptor,
                            exception);
                    }
                    continue;
                }

                entries.Add((entry.Module, entry.Target, descriptor));
            }

            var registrations = entries.Select((entry, index) => new ModuleRegistration(
                entry.Module,
                entry.Descriptor,
                index)).ToList();

            // 依赖排序在写入服务集合之前完成：排序类异常（重复/缺依赖/环）不会污染 builder，可安全重试。
            var sorted = ModuleGraphSorter.Sort(registrations);

            try
            {
                foreach (var registration in sorted)
                {
                    var entry = entries[registration.RegistrationIndex];
                    if (entry.Target is null)
                    {
                        registration.Module.ConfigureServices(services, configuration);
                        continue;
                    }

                    if (failedTargets.Contains(entry.Target)) continue;
                    try
                    {
                        registration.Module.ConfigureServices(entry.Target.Container.Services, configuration);
                    }
                    catch (Exception exception)
                    {
                        if (TryFailOptionalTarget(entry.Target, exception, failures, failedTargets)) continue;
                        throw PluginAssemblyFailures.Required(
                            PluginAssemblyFailures.ConfigureServicesStage,
                            entry.Target.Handle.Descriptor,
                            exception);
                    }
                }
            }
            catch
            {
                // ConfigureServices 中途失败后无法回滚已写入的服务注册，标记损坏禁止重试。
                // 同时清空暂存模块：装配已终止，保留引用只会让模块实例（及插件 ALC）无法回收。
                _faulted = true;
                _modules.Clear();
                throw;
            }

            _modules.Clear();
            IsMaterialized = true;
            var modules = sorted
                .Where(registration => entries[registration.RegistrationIndex].Target is not { } target
                    || !failedTargets.Contains(target))
                .ToList();
            return (modules, failures);
        }
        finally
        {
            _materializing = false;
        }
    }

    private static bool TryFailOptionalTarget(
        PluginModuleTarget target,
        Exception exception,
        List<PluginModuleFailure> failures,
        HashSet<PluginModuleTarget> failedTargets)
    {
        if (target.Handle.Required) return false;
        // 同一插件目标的首个模块失败后其余模块无需再执行：该插件已整体跳过。
        failedTargets.Add(target);
        failures.Add(new PluginModuleFailure(target.Handle, PluginAssemblyFailures.ConfigureServicesStage, exception));
        return true;
    }

    private static ModuleDescriptor GetDescriptor(IModule module)
    {
        if (module is IModuleDescriptorProvider provider)
            return provider.GetDescriptor();

        var type = module.GetType();
        return new ModuleDescriptor(type.FullName ?? type.Name);
    }
}

/// <summary>可选插件模块在装配阶段被跳过时的原始失败；由宿主构建流程记入生命周期与诊断日志。</summary>
internal sealed record PluginModuleFailure(StartupPluginLoadHandle Handle, string Stage, Exception Exception);
