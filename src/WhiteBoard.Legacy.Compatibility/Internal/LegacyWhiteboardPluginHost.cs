using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows.Controls;
using System.Windows.Threading;
using WhiteBoard.Contracts.Plugin;
using WhiteBoard.Contracts.Wpf;

namespace WhiteBoard.Legacy.Compatibility.Internal;

/// <summary>
/// 在应用侧承载单个 frozen legacy WPF plugin 的内部生命周期实现。
/// 它只使用公开 plugin contracts，不是 Axinyp 模块，也不构成安全隔离边界。
/// </summary>
internal sealed class LegacyWhiteboardPluginHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private LegacyWhiteboardPluginLoadContext? _loadContext;
    private WeakReference<AssemblyLoadContext>? _weakLoadContext;
    private IWhiteboardWpfPlugin? _plugin;
    private IPluginViewHandle? _viewHandle;
    private CancellationTokenSource? _lifecycleCancellation;
    private ContentControl? _pluginHost;

    internal bool IsLoaded => _plugin is not null;

    internal async Task LoadAsync(
        string pluginAssemblyPath,
        ContentControl pluginHost,
        IPluginMessageBus messageBus,
        IHostCapabilities hostCapabilities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pluginHost);
        ArgumentNullException.ThrowIfNull(messageBus);
        ArgumentNullException.ThrowIfNull(hostCapabilities);
        ValidatePluginAssemblyPath(pluginAssemblyPath);

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            EnsureDispatcherCanHostView(pluginHost.Dispatcher);
            if (IsLoaded)
                throw new InvalidOperationException("Legacy 白板插件已加载；请先卸载当前插件。");
            if (pluginHost.Content is not null)
                throw new InvalidOperationException("Legacy 白板插件内容槽已被占用。");

            await LoadCoreAsync(pluginAssemblyPath, pluginHost, messageBus, hostCapabilities, cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task UnloadAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (!IsLoaded)
                return;

            var pluginHost = _pluginHost
                ?? throw new InvalidOperationException("Legacy 白板插件缺少内容槽状态。");
            EnsureDispatcherAccess(pluginHost.Dispatcher);

            var cleanupErrors = await TakeStateAndCleanUpAsync(pluginHost);
            if (cleanupErrors.Count > 0)
            {
                WriteDiagnostics("Legacy 白板插件卸载失败。", cleanupErrors);
                throw new InvalidOperationException("Legacy 白板插件卸载失败，请查看应用诊断。");
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal void VerifyAlcUnloaded()
    {
        if (_weakLoadContext is null)
            return;

        for (var i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (!_weakLoadContext.TryGetTarget(out _))
            {
                _weakLoadContext = null;
                return;
            }
        }

        System.Diagnostics.Debug.WriteLine(
            "[LegacyCompatibility] Collectible ALC is still pending collection after unload.");
    }

    public ValueTask DisposeAsync() =>
        IsLoaded
            ? ValueTask.FromException(new InvalidOperationException(
                "释放 LegacyWhiteboardPluginHost 前必须先调用 UnloadAsync。"))
            : ValueTask.CompletedTask;

    private async Task LoadCoreAsync(
        string pluginAssemblyPath,
        ContentControl pluginHost,
        IPluginMessageBus messageBus,
        IHostCapabilities hostCapabilities,
        CancellationToken cancellationToken)
    {
        var fullPath = ValidatePluginAssemblyPath(pluginAssemblyPath);
        var loadContext = new LegacyWhiteboardPluginLoadContext(fullPath);
        _weakLoadContext = new WeakReference<AssemblyLoadContext>(loadContext);

        IWhiteboardWpfPlugin? plugin = null;
        IPluginViewHandle? viewHandle = null;
        CancellationTokenSource? lifecycleCancellation = null;
        var attached = false;

        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(fullPath);
            plugin = CreatePlugin(assembly);
            lifecycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            await plugin.InitializeAsync(messageBus, hostCapabilities, lifecycleCancellation.Token);
            viewHandle = plugin.CreateView();
            await plugin.StartAsync(lifecycleCancellation.Token);

            pluginHost.Content = viewHandle.View;
            attached = true;
            CommitActiveState(pluginHost, plugin, viewHandle, lifecycleCancellation, loadContext);
        }
        catch (Exception loadException)
        {
            var cleanupErrors = await CleanupAsync(
                pluginHost,
                plugin,
                viewHandle,
                lifecycleCancellation,
                loadContext,
                attached);
            throw CreateLifecycleException("Legacy 白板插件加载失败。", loadException, cleanupErrors);
        }
    }

    private async Task<List<Exception>> TakeStateAndCleanUpAsync(ContentControl pluginHost)
    {
        var plugin = _plugin;
        var viewHandle = _viewHandle;
        var lifecycleCancellation = _lifecycleCancellation;
        var loadContext = _loadContext;
        ClearState();

        return await CleanupAsync(
            pluginHost,
            plugin,
            viewHandle,
            lifecycleCancellation,
            loadContext,
            attached: true);
    }

    private void CommitActiveState(
        ContentControl pluginHost,
        IWhiteboardWpfPlugin plugin,
        IPluginViewHandle viewHandle,
        CancellationTokenSource lifecycleCancellation,
        LegacyWhiteboardPluginLoadContext loadContext)
    {
        _pluginHost = pluginHost;
        _plugin = plugin;
        _viewHandle = viewHandle;
        _lifecycleCancellation = lifecycleCancellation;
        _loadContext = loadContext;
    }

    private static async Task<List<Exception>> CleanupAsync(
        ContentControl pluginHost,
        IWhiteboardWpfPlugin? plugin,
        IPluginViewHandle? viewHandle,
        CancellationTokenSource? lifecycleCancellation,
        LegacyWhiteboardPluginLoadContext? loadContext,
        bool attached)
    {
        var errors = new List<Exception>();

        if (attached && ReferenceEquals(pluginHost.Content, viewHandle?.View))
            await DetachVisualTreeAsync(pluginHost, errors);

        TryCancel(lifecycleCancellation, errors);
        if (plugin is not null)
            await TryAsync(() => plugin.StopAsync(CancellationToken.None), errors);
        if (viewHandle is not null)
            await TryAsync(() => viewHandle.DetachAsync(CancellationToken.None), errors);
        if (viewHandle is not null)
            await TryAsync(viewHandle.DisposeAsync, errors);
        if (plugin is not null)
            await TryAsync(plugin.DisposeAsync, errors);

        TryAction(lifecycleCancellation is null ? null : lifecycleCancellation.Dispose, errors);
        TryAction(loadContext is null ? null : loadContext.Unload, errors);
        return errors;
    }

    private static async Task DetachVisualTreeAsync(ContentControl pluginHost, ICollection<Exception> errors)
    {
        var dispatcher = pluginHost.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            System.Diagnostics.Debug.WriteLine(
                "[LegacyCompatibility] WPF Dispatcher is shutting down; skipped legacy view detachment.");
            return;
        }

        try
        {
            pluginHost.Content = null;
            pluginHost.UpdateLayout();
            await dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle).Task;
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private void ClearState()
    {
        _pluginHost = null;
        _plugin = null;
        _viewHandle = null;
        _lifecycleCancellation = null;
        _loadContext = null;
    }

    private static string ValidatePluginAssemblyPath(string pluginAssemblyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginAssemblyPath);
        if (!Path.IsPathFullyQualified(pluginAssemblyPath))
            throw new ArgumentException("legacy plugin 路径必须是绝对路径。", nameof(pluginAssemblyPath));

        var fullPath = Path.GetFullPath(pluginAssemblyPath);
        if (!string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("legacy plugin 路径必须指向 .dll 文件。", nameof(pluginAssemblyPath));
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("未找到 legacy plugin DLL。", fullPath);

        _ = AssemblyName.GetAssemblyName(fullPath);
        return fullPath;
    }

    private static IWhiteboardWpfPlugin CreatePlugin(Assembly assembly)
    {
        var pluginTypes = assembly.GetExportedTypes()
            .Where(type => !type.IsAbstract && typeof(IWhiteboardWpfPlugin).IsAssignableFrom(type))
            .Take(2)
            .ToArray();

        return pluginTypes.Length switch
        {
            1 => (IWhiteboardWpfPlugin)(Activator.CreateInstance(pluginTypes[0])
                ?? throw new InvalidOperationException($"无法创建 legacy plugin '{pluginTypes[0].FullName}'.")),
            0 => throw new InvalidOperationException(
                $"程序集 '{assembly.GetName().Name}' 未导出 IWhiteboardWpfPlugin 实现。"),
            _ => throw new InvalidOperationException(
                $"程序集 '{assembly.GetName().Name}' 导出了多个 IWhiteboardWpfPlugin 实现。"),
        };
    }

    private static void EnsureDispatcherCanHostView(Dispatcher dispatcher)
    {
        EnsureDispatcherAccess(dispatcher);
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            throw new InvalidOperationException("WPF Dispatcher 正在关闭，不能加载 legacy plugin 视图。");
    }

    private static void EnsureDispatcherAccess(Dispatcher dispatcher)
    {
        if (!dispatcher.CheckAccess())
            throw new InvalidOperationException("Legacy plugin 视图生命周期必须在其所属 WPF Dispatcher 上执行。");
    }

    private static void TryCancel(CancellationTokenSource? cancellation, ICollection<Exception> errors)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static void TryAction(Action? action, ICollection<Exception> errors)
    {
        try
        {
            action?.Invoke();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static async Task TryAsync(Func<Task> operation, ICollection<Exception> errors)
    {
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static async Task TryAsync(Func<ValueTask> operation, ICollection<Exception> errors)
    {
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private static Exception CreateLifecycleException(
        string message,
        Exception cause,
        IReadOnlyCollection<Exception> cleanupErrors)
    {
        System.Diagnostics.Debug.WriteLine($"[LegacyCompatibility] {message} {cause}");
        WriteDiagnostics(message, cleanupErrors);
        return new InvalidOperationException($"{message}请查看应用诊断。");
    }

    private static void WriteDiagnostics(string message, IEnumerable<Exception> errors)
    {
        foreach (var error in errors)
            System.Diagnostics.Debug.WriteLine($"[LegacyCompatibility] {message} {error}");
    }
}
