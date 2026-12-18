using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Diagnostics;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>只缓存命令 ID；热卸载后旧按钮不可用，同 ID 重载后自动路由至新实现。</summary>
internal sealed class WpfCommandSurface(ICommandRegistry registry, IApplicationExceptionReporter reporter,
    IPluginResourceCatalog? resources) : IWpfCommandSurface
{
    public ICommand CreateCommand(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new RoutedEntry(this, id);
    }

    public Stream? OpenIcon(CommandContribution contribution)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        if (contribution.PluginId is not { } owner || contribution.Descriptor.IconKey is not { } key) return null;
        return resources?.GetProvider(owner)?.TryOpenRead(key, out var stream) == true ? stream : null;
    }

    public IDisposable Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.VerifyAccess();
        return new Attachment(this, window);
    }

    public IDisposable Bind(Window owner, ItemsControl target, CommandPlacement placement, string? group = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(target);
        owner.VerifyAccess();
        target.VerifyAccess();
        if (placement is not (CommandPlacement.Menu or CommandPlacement.Toolbar or CommandPlacement.Navigation
            or CommandPlacement.Settings)) throw new ArgumentOutOfRangeException(nameof(placement));
        if (target.Items.Count != 0 || target.ReadLocalValue(ItemsControl.ItemsSourceProperty) != DependencyProperty.UnsetValue)
            throw new InvalidOperationException("贡献目标必须为空且未绑定 ItemsSource。");
        return new Projection(this, registry, owner, target, placement, group);
    }

    /// <summary>刷新只读取最新目录。投递到 UI 的工作不包含插件回调或旧目录内容。</summary>
    private sealed class Projection : IDisposable
    {
        private readonly Window _owner;
        private readonly ItemsControl _target;
        private readonly Func<Control[]> _read;
        private readonly IDisposable _watch;
        private Control[]? _items;
        private int _pending;
        private bool _disposed;

        internal Projection(WpfCommandSurface surface, ICommandRegistry commands, Window owner, ItemsControl target,
            CommandPlacement placement, string? group)
        {
            _owner = owner;
            _target = target;
            _read = () => commands.GetContributions()
                .Where(item => (item.Descriptor.Placement & placement) != 0 &&
                    (group is null || string.Equals(item.Descriptor.Group, group, StringComparison.OrdinalIgnoreCase)))
                .Select(item =>
                {
                    var descriptor = item.Descriptor;
                    var command = surface.CreateCommand(descriptor.Id);
                    return placement == CommandPlacement.Menu
                        ? (Control)new MenuItem { Header = descriptor.DisplayName, Command = command, Tag = item }
                        : new Button { Content = descriptor.DisplayName, Command = command, Tag = item };
                }).ToArray();
            _watch = commands.Observe(ScheduleRefresh);
            owner.Closed += OnClosed;
            try { Refresh(); }
            catch { Dispose(); throw; }
        }

        private void ScheduleRefresh()
        {
            if (Interlocked.Exchange(ref _pending, 1) != 0 || _owner.Dispatcher.HasShutdownStarted) return;
            _ = _owner.Dispatcher.BeginInvoke(Refresh);
        }

        private void Refresh()
        {
            Interlocked.Exchange(ref _pending, 0);
            if (_disposed) return;
            if (!ReferenceEquals(_target.ItemsSource, _items)) { Dispose(); return; }
            try { _items = _read(); }
            catch (ObjectDisposedException) { Dispose(); return; }
            _target.ItemsSource = _items;
        }

        private void OnClosed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            _owner.VerifyAccess();
            if (_disposed) return;
            _disposed = true;
            _owner.Closed -= OnClosed;
            _watch.Dispose();
            if (_items is not null && ReferenceEquals(_target.ItemsSource, _items))
                _target.ClearValue(ItemsControl.ItemsSourceProperty);
            _items = null;
        }
    }

    private bool Enabled(string id) => registry.CanExecute(id);

    // WPF ICommand 和键盘事件是同步边界，失败统一进入框架报告器，不逃逸为 async void 异常。
    private async void Invoke(string id)
    {
        try { await registry.ExecuteAsync(id); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            try { reporter.Report(new(error)); }
            catch (Exception) { /* 自定义报告器不能破坏 Dispatcher。 */ }
        }
        finally { CommandManager.InvalidateRequerySuggested(); }
    }

    internal static CommandShortcut? ToShortcut(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & ModifierKeys.Windows) != 0) return null;
        var flags = ShortcutModifiers.None;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= ShortcutModifiers.Control;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= ShortcutModifiers.Shift;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= ShortcutModifiers.Alt;
        if (key is >= Key.F1 and <= Key.F24) return new(key.ToString(), flags);
        if ((flags & (ShortcutModifiers.Control | ShortcutModifiers.Alt)) == 0) return null;
        return key switch
        {
            >= Key.A and <= Key.Z => new(key.ToString(), flags),
            >= Key.D0 and <= Key.D9 => new(((char)('0' + (key - Key.D0))).ToString(), flags),
            _ => null,
        };
    }

    private sealed class RoutedEntry(WpfCommandSurface owner, string id) : ICommand
    {
        public bool CanExecute(object? parameter) => owner.Enabled(id);
        public void Execute(object? parameter) => owner.Invoke(id);
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }

    private sealed class Attachment : IDisposable
    {
        private readonly WpfCommandSurface _owner;
        private readonly Window _window;
        private readonly IDisposable _watch;

        internal Attachment(WpfCommandSurface owner, Window window)
        {
            _owner = owner;
            _window = window;
            _watch = owner.Watch(window);
            window.PreviewKeyDown += OnKey;
            window.Closed += OnClosed;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Handled) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (ToShortcut(key, e.KeyboardDevice.Modifiers) is not { } shortcut) return;
            if (_owner.Resolve(shortcut) is not { } id || !_owner.Enabled(id)) return;
            e.Handled = true;
            if (!e.IsRepeat) _owner.Invoke(id);
        }

        private void OnClosed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            _window.VerifyAccess();
            _window.PreviewKeyDown -= OnKey;
            _window.Closed -= OnClosed;
            _watch.Dispose();
        }
    }

    private string? Resolve(CommandShortcut shortcut)
    {
        try { return registry.FindCommand(shortcut); }
        catch (ObjectDisposedException) { return null; }
    }

    private IDisposable Watch(Window window) => registry.Observe(() =>
    {
        if (!window.Dispatcher.HasShutdownStarted)
            _ = window.Dispatcher.BeginInvoke(CommandManager.InvalidateRequerySuggested);
    });
}
