using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Collaboration;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Wpf.Internal;
using Microsoft.Extensions.Hosting;

namespace Axinyp.AppFramework.Wpf.Tests;

public sealed class CommandSurfaceTests
{
    private static IHost Build()
    {
        var builder = Host.CreateApplicationBuilder().AddModularHosting();
        builder.Services.AddWpfPresentation();
        return builder.BuildModularHost();
    }

    private static Window Shell() => new() { Width = 100, Height = 70, ShowInTaskbar = false, Left = -2000, Top = -2000 };

    [Fact]
    public Task Bind_ProjectsOrderedEntriesAndWithdrawsOnDisposeAndClose() => Sta.RunAsync(async () =>
    {
        using var host = Build();
        var surface = host.Services.GetRequiredService<IWpfCommandSurface>();
        var commands = host.Services.GetRequiredService<ICommandRegistry>();
        var shell = Shell();
        var menu = new MenuItem();
        var toolbar = new ToolBar();
        var settings = new StackPanel();
        var pages = new ItemsControl();
        shell.Content = settings;
        shell.Show();
        using var keys = surface.Attach(shell);
        using var menuBinding = surface.Bind(shell, menu, CommandPlacement.Menu, "File");
        using var toolbarBinding = surface.Bind(shell, toolbar, CommandPlacement.Toolbar);
        using var pageBinding = surface.Bind(shell, pages, CommandPlacement.Settings);
        Assert.Throws<InvalidOperationException>(() => surface.Bind(shell, menu, CommandPlacement.Menu));
        var calls = 0;
        var token = await Task.Run(() => commands.Register(new("file.open", "Open",
            CommandPlacement.Menu | CommandPlacement.Toolbar, "File", 20), _ => { calls++; return Task.CompletedTask; }));
        using var pref = commands.Register(new("prefs", "Preferences", CommandPlacement.Settings | CommandPlacement.Menu,
            "Other"), _ => Task.CompletedTask);
        using var save = commands.Register(new("file.save", "Save", CommandPlacement.Menu, "File", 10), _ => Task.CompletedTask);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(["Save", "Open"], menu.Items.Cast<MenuItem>().Select(item => (string)item.Header));
        var button = Assert.IsType<Button>(Assert.Single(toolbar.Items.Cast<object>()));
        Assert.Equal("Preferences", Assert.IsType<Button>(pages.Items[0]).Content);
        var command = button.Command!;
        command.Execute(null);
        Assert.Equal(1, calls);
        await Task.Run(token.Dispose);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(toolbar.Items);
        Assert.False(command.CanExecute(null));
        using var reloaded = commands.Register(new("file.open", "Open again"), _ => { calls += 2; return Task.CompletedTask; });
        command.Execute(null);
        Assert.Equal(3, calls);
        shell.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Null(menu.ItemsSource);
        Assert.Null(pages.ItemsSource);
    });

    [Fact]
    public Task DynamicPlugin_MenuShortcutResourceAndCallbacksAreRemovedTogether() => Sta.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("axinyp-ui-");
        try
        {
            var builder = Host.CreateApplicationBuilder().AddModularHosting().AddStartupPluginsFromDirectory(root.FullName);
            builder.Services.AddWpfPresentation();
            var directory = root.CreateSubdirectory("probe").FullName;
            File.Copy(Path.Combine(AppContext.BaseDirectory, "CommandPlugin.dll"), Path.Combine(directory, "CommandPlugin.dll"));
            File.WriteAllText(Path.Combine(directory, "plugin.json"), """
            {"Id":"sample.ui","Version":"1.0.0","EntryAssembly":"CommandPlugin.dll","Resources":{"icon":"icon.bin"}}
            """);
            File.WriteAllBytes(Path.Combine(directory, "icon.bin"), [42]);
            using var host = builder.BuildModularHost();
            await host.StartAsync();
            var lifecycle = host.Services.GetRequiredService<IPluginLifecycleService>();
            var surface = host.Services.GetRequiredService<IWpfCommandSurface>();
            var commands = host.Services.GetRequiredService<ICommandRegistry>();
            var shell = Shell();
            var menu = new MenuItem();
            // WPF 首次解析主题时可能将已装载程序集放入全局缓存。运行期插件在 Shell 首次渲染后装载。
            shell.Content = menu;
            shell.Show();
            using var projection = surface.Bind(shell, menu, CommandPlacement.Menu);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var messages = new List<string>();
            using var subscription = host.Services.GetRequiredService<IMessageBus>().Subscribe<string>((value, _) =>
            { messages.Add(value); return Task.CompletedTask; });
            var loaded = await Task.Run(() => lifecycle.LoadAsync(directory));
            Assert.True(loaded.Succeeded, loaded.ToString());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var item = Assert.IsType<MenuItem>(Assert.Single(menu.Items.Cast<object>()));
            var metadata = Assert.IsType<CommandContribution>(item.Tag);
            Assert.Equal("sample.ui", metadata.PluginId);
            Assert.Equal("probe.open", commands.FindCommand(new("P")));
            using (var icon = surface.OpenIcon(metadata)) Assert.Equal(42, icon!.ReadByte());
            item.Command!.Execute(null);
            Assert.Equal(["opened"], messages);
            var result = await Task.Run(() => lifecycle.UnloadAsync("sample.ui"));
            Assert.Equal(PluginUnloadConclusion.Released, result.Conclusion);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Empty(menu.Items);
            Assert.False(item.Command.CanExecute(null));
            Assert.Null(commands.FindCommand(new("P")));
            Assert.Null(surface.OpenIcon(metadata));

            Assert.True((await Task.Run(() => lifecycle.ReloadAsync("sample.ui"))).Succeeded);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotSame(item, Assert.Single(menu.Items.Cast<object>()));
            item.Command.Execute(null);
            Assert.Equal(["opened", "opened"], messages);
            Assert.Equal(PluginUnloadConclusion.Released,
                (await Task.Run(() => lifecycle.UnloadAsync("sample.ui"))).Conclusion);
            shell.Close();
            await host.StopAsync();
        }
        finally
        {
            // 断言早于卸载失败时不可让 Windows 的文件占用掩盖原始失败。
            try { root.Delete(recursive: true); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                try { root.Delete(recursive: true); }
                catch (Exception retry) when (retry is IOException or UnauthorizedAccessException) { }
            }
        }
    });

    [Fact]
    public void ShortcutMapping_LeavesTextInputAndSystemCombinationsAlone()
    {
        Assert.Null(WpfCommandSurface.ToShortcut(Key.A, ModifierKeys.Shift));
        Assert.Null(WpfCommandSurface.ToShortcut(Key.A, ModifierKeys.Windows | ModifierKeys.Control));
        Assert.Equal(new CommandShortcut("A"), WpfCommandSurface.ToShortcut(Key.A, ModifierKeys.Control));
        Assert.Equal(new CommandShortcut("5", ShortcutModifiers.Alt), WpfCommandSurface.ToShortcut(Key.D5, ModifierKeys.Alt));
        Assert.Equal(new CommandShortcut("F12", ShortcutModifiers.None), WpfCommandSurface.ToShortcut(Key.F12, ModifierKeys.None));
    }

    [Fact]
    public Task Interaction_FromWorkerIsDispatchedAndDetachedOnClose() => Sta.RunAsync(async () =>
    {
        using var host = Build();
        var shell = Shell();
        shell.Show();
        var interactions = host.Services.GetRequiredService<IInteractionService>();
        var presenter = host.Services.GetRequiredService<IWpfInteractionPresenter>();
        var notifications = new List<string>();
        using var registration = presenter.Attach(shell, (request, _) =>
            Task.FromResult(shell.Dispatcher.CheckAccess() && request.Message == "ok"), notification =>
            {
                shell.VerifyAccess();
                notifications.Add(notification.Message);
            });
        Assert.True(await Task.Run(() => interactions.ConfirmAsync(new("test", "ok"))));
        await Task.Run(() => interactions.NotifyAsync(new("active")));
        shell.Close();
        Assert.False(await interactions.ConfirmAsync(new("test", "ok")));
        await interactions.NotifyAsync(new("late"));
        Assert.Equal(["active"], notifications);
    });
}
