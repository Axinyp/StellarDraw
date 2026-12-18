namespace Axinyp.AppFramework.Abstractions.Collaboration;

/// <summary>宿主可将同一个命令投影到多个位置。页面入口由命令发起导航或交互。</summary>
[Flags]
public enum CommandPlacement
{
    /// <summary>仅按 ID 或快捷键调用。</summary>
    None = 0,
    /// <summary>菜单。</summary>
    Menu = 1,
    /// <summary>工具栏。</summary>
    Toolbar = 2,
    /// <summary>导航入口。</summary>
    Navigation = 4,
    /// <summary>设置入口。</summary>
    Settings = 8,
}

/// <summary>快捷键修饰键。</summary>
[Flags]
public enum ShortcutModifiers
{
    /// <summary>无修饰键，仅功能键可用。</summary>
    None = 0,
    /// <summary>Control。</summary>
    Control = 1,
    /// <summary>Shift。</summary>
    Shift = 2,
    /// <summary>Alt。</summary>
    Alt = 4,
}

/// <summary>逻辑快捷键。支持 A–Z、0–9、F1–F24；普通字符需要 Control 或 Alt。</summary>
public sealed record CommandShortcut(string Key, ShortcutModifiers Modifiers = ShortcutModifiers.Control);

/// <summary>可跨插件卸载保留的命令元数据。IconKey 指向所有者资源目录中的键。</summary>
public sealed record CommandDescriptor(string Id, string DisplayName, CommandPlacement Placement = CommandPlacement.None,
    string? Group = null, int Order = 0, string? IconKey = null, CommandShortcut? Shortcut = null);

/// <summary>宿主分配来源标识，宿主自己的命令没有插件 ID。</summary>
public sealed record CommandContribution(CommandDescriptor Descriptor, string? PluginId);

/// <summary>按标识路由的异步命令、快捷键与 UI 贡献目录。标识不区分大小写。</summary>
public interface ICommandRegistry
{
    /// <summary>登记命令，重复标识或快捷键冲突会被拒绝。释放返回值撤销该命令。</summary>
    IDisposable Register(CommandDescriptor descriptor, Func<CancellationToken, Task> execute, Func<bool>? canExecute = null);

    /// <summary>只读元数据，按权重、标识排序，不包含委托与插件类型。</summary>
    IReadOnlyList<CommandContribution> GetContributions();

    /// <summary>观察目录变更。回调可能来自后台线程，调用方需自行切换线程。</summary>
    IDisposable Observe(Action changed);

    /// <summary>解析当前快捷键，未绑定时返回 null。</summary>
    string? FindCommand(CommandShortcut shortcut);

    /// <summary>替换或清除绑定。宿主可改全部，插件只能改自己的命令；冲突时保留原值。</summary>
    void SetShortcut(string id, CommandShortcut? shortcut);

    /// <summary>不存在、正在执行或条件不满足时返回 false。</summary>
    bool CanExecute(string id);

    /// <summary>同一登记禁止并发执行；未执行返回 false。取消和执行异常交给调用方。</summary>
    Task<bool> ExecuteAsync(string id, CancellationToken cancellationToken = default);
}
