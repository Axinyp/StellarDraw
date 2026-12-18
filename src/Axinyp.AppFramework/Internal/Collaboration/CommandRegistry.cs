using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Internal.Collaboration;

internal sealed partial class CollaborationScope
{
    private static CommandShortcut? Normalize(CommandShortcut? shortcut)
    {
        if (shortcut is null) return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(shortcut.Key);
        var key = shortcut.Key.ToUpperInvariant();
        var functionKey = key.Length is 2 or 3 && key[0] == 'F' && key[1] != '0'
            && key.Skip(1).All(char.IsAsciiDigit) && int.Parse(key.AsSpan(1)) <= 24;
        if ((shortcut.Modifiers & ~(ShortcutModifiers.Alt | ShortcutModifiers.Control | ShortcutModifiers.Shift)) != 0
            || !functionKey && (key.Length != 1 || !char.IsAsciiLetterOrDigit(key[0])
                || (shortcut.Modifiers & (ShortcutModifiers.Control | ShortcutModifiers.Alt)) == 0))
            throw new ArgumentException("快捷键须为 F1–F24，或带 Control/Alt 的字母数字键。", nameof(shortcut));
        return shortcut with { Key = key };
    }

    public IDisposable Register(CommandDescriptor descriptor, Func<CancellationToken, Task> execute,
        Func<bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.DisplayName);
        const CommandPlacement supported = CommandPlacement.Menu | CommandPlacement.Toolbar
            | CommandPlacement.Navigation | CommandPlacement.Settings;
        if ((descriptor.Placement & ~supported) != 0) throw new ArgumentOutOfRangeException(nameof(descriptor));
        descriptor = descriptor with { Shortcut = Normalize(descriptor.Shortcut) };
        var binding = new Binding(this, BindingKind.Command, execute) { Command = descriptor, Enabled = canExecute };
        bool published;
        lock (hub.Gate)
        {
            CheckOpen();
            if (Lookup(descriptor.Id) is not null)
                throw new InvalidOperationException($"命令 {descriptor.Id} 已登记。");
            CheckShortcut(descriptor.Shortcut, null);
            hub.Bindings.Add(binding);
            published = Active;
        }
        if (published) NotifyChanged();
        return binding;
    }

    private Binding? Lookup(string id) => hub.Bindings.FirstOrDefault(b => b.Command is { } command
        && string.Equals(command.Id, id, StringComparison.OrdinalIgnoreCase));

    private void CheckShortcut(CommandShortcut? shortcut, Binding? except)
    {
        if (shortcut is not null && hub.Bindings.Any(b => b != except && b.Command?.Shortcut == shortcut))
            throw new InvalidOperationException($"快捷键 {shortcut.Modifiers}+{shortcut.Key} 已被占用。");
    }

    public IReadOnlyList<CommandContribution> GetContributions()
    {
        lock (hub.Gate)
        {
            CheckOpen();
            return Array.AsReadOnly(hub.Bindings.Where(b => b.Published && b.Command is not null)
                .Select(b => new CommandContribution(b.Command!, b.Owner.PluginId))
                .OrderBy(c => c.Descriptor.Order).ThenBy(c => c.Descriptor.Id, StringComparer.OrdinalIgnoreCase).ToArray());
        }
    }

    public IDisposable Observe(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        lock (hub.Gate)
        {
            CheckOpen();
            var entry = new Binding(this, BindingKind.Observer, changed);
            hub.Bindings.Add(entry);
            return entry;
        }
    }

    private void NotifyChanged()
    {
        Binding[] observers;
        lock (hub.Gate) observers = hub.Bindings.Where(b => b.Kind == BindingKind.Observer && b.Published).ToArray();
        foreach (var observer in observers)
        {
            Action changed;
            Lease receiver;
            lock (hub.Gate)
            {
                if (!observer.Published) continue;
                receiver = observer.Owner.Enter();
                changed = (Action)observer.Callback!;
            }
            using (receiver)
            {
                try { changed(); }
                catch (Exception ex) { hub.Report("command-catalog", ex); }
            }
        }
    }

    public string? FindCommand(CommandShortcut shortcut)
    {
        ArgumentNullException.ThrowIfNull(shortcut);
        var key = Normalize(shortcut);
        lock (hub.Gate)
        {
            CheckOpen();
            return hub.Bindings.FirstOrDefault(b => b.Published && b.Command?.Shortcut == key)?.Command?.Id;
        }
    }

    public void SetShortcut(string id, CommandShortcut? shortcut)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var key = Normalize(shortcut);
        bool published;
        lock (hub.Gate)
        {
            CheckOpen();
            var entry = Lookup(id) ?? throw new KeyNotFoundException(id);
            if (entry.Owner != this && (pluginId is not null || !entry.Published))
                throw new InvalidOperationException("不能修改该命令的快捷键。");
            if (entry.Command!.Shortcut == key) return;
            CheckShortcut(key, entry);
            entry.Command = entry.Command with { Shortcut = key };
            published = entry.Published;
        }
        if (published) NotifyChanged();
    }

    public bool CanExecute(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Binding binding;
        Func<bool> enabled;
        Lease receiver;
        lock (hub.Gate)
        {
            if (_closing || Lookup(id) is not { Published: true, Busy: false } found) return false;
            if (found.Enabled is null) return true;
            enabled = found.Enabled;
            binding = found;
            binding.Busy = true;
            receiver = found.Owner.Enter();
        }
        using (receiver)
        {
            try { return enabled(); }
            catch (Exception ex) { hub.Report("can-execute", ex); return false; }
            finally { lock (hub.Gate) binding.Busy = false; }
        }
    }

    public async Task<bool> ExecuteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        cancellationToken.ThrowIfCancellationRequested();
        using var sender = Enter();
        Binding binding;
        Lease receiver;
        Func<bool>? enabled;
        Func<CancellationToken, Task> execute;
        lock (hub.Gate)
        {
            if (Lookup(id) is not { Published: true, Busy: false } found) return false;
            binding = found;
            binding.Busy = true;
            receiver = found.Owner.Enter();
            enabled = binding.Enabled;
            execute = (Func<CancellationToken, Task>)binding.Callback!;
        }
        using (receiver)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(sender.Token, receiver.Token, cancellationToken))
        {
            try
            {
                if (enabled is not null && !enabled()) return false;
                linked.Token.ThrowIfCancellationRequested();
                await execute(linked.Token).ConfigureAwait(false);
                return true;
            }
            finally { lock (hub.Gate) binding.Busy = false; }
        }
    }
}
