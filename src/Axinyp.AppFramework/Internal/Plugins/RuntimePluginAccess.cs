namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 宿主和按需创建的运行期服务共享的写入口。登记与关门互斥：要么宿主取得服务并等待
/// 它排空，要么操作被拒绝。宿主不为停机主动解析服务，也不在锁内执行插件代码。
/// </summary>
internal sealed class RuntimePluginAccess
{
    private readonly object _sync = new();
    private PluginLifecycleService? _service;
    private volatile bool _open;

    public bool IsOpen => _open;

    // Open 与 Close 由 PluginAwareHost 的生命周期锁串行化。
    public void Open() => _open = true;

    public bool TryRegisterWriter(PluginLifecycleService service)
    {
        lock (_sync)
        {
            if (!_open) return false;
            _service = service;
            return true;
        }
    }

    public PluginLifecycleService? Close()
    {
        lock (_sync)
        {
            _open = false;
            var service = _service;
            _service = null;
            return service;
        }
    }
}
