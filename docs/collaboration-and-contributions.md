# Phase B / C：模块协作和可撤销的插件命令

范围：受信任的 `dotnet-inprocess` 插件和宿主模块。框架只处理显式登记的工作，不接管插件自行创建的线程、静态事件、任意 WPF 视图或导航历史。原有 `IWpfUiContributionCatalog` 继续支持以 `Type` 描述的静态贡献；动态插件不要把类型、实例、视图或委托交给静态目录。

## Phase B：宿主和模块

宿主调用 `builder.AddModularHosting()`，WPF 宿主再调用 `builder.Services.AddWpfPresentation()`。协作接口位于 `Axinyp.AppFramework.Abstractions.Collaboration`。从模块的 `ModuleContext.Services` 解析，不能用全局根容器代替插件自己的服务入口。

```csharp
var commands = context.Services.GetRequiredService<ICommandRegistry>();
var interactions = context.Services.GetRequiredService<IInteractionService>();
var messages = context.Services.GetRequiredService<IMessageBus>();
var jobs = context.Services.GetRequiredService<IBackgroundTasks>();

var registration = commands.Register(
    new CommandDescriptor("reports.export", "导出", CommandPlacement.Menu | CommandPlacement.Toolbar,
        Group: "File", Order: 30, IconKey: "export", Shortcut: new("E", ShortcutModifiers.Control | ShortcutModifiers.Shift)),
    async token =>
    {
        if (!await interactions.ConfirmAsync(new("导出", "现在导出？"), token)) return;
        await jobs.RunAsync("export", ExportAsync, token);
        await interactions.NotifyAsync(new("已导出"), token);
    }, () => CanExport);
```

`ExportAsync` 和 `CanExport` 由应用提供。保留返回的 `IDisposable` 可提前撤销登记；模块不再使用订阅时也应主动退订。

| 能力 | 行为 |
| --- | --- |
| `IMessageBus` | 精确匹配消息类型，按登记顺序逐个等待。回调中退订尚未执行的订阅会生效。单个回调失败记录事件 1080，不中断其他订阅；发布方取消向外传播。跨插件消息类型须来自共享程序集。 |
| `ICommandRegistry` | ID 不区分大小写，重复命令、快捷键冲突直接拒绝。`ExecuteAsync` 对缺失、条件不满足或忙碌返回 false，执行失败和取消抛给调用方。`GetContributions` 返回只读元数据；`Observe` 回调可能来自后台线程，只宜投递刷新请求。 |
| 快捷键 | 支持 Ctrl / Alt 配合字母和数字、Shift 组合以及 F1–F24。`SetShortcut` 在锁内检查冲突，传 null 清除；重映射只影响当次登记，持久化由应用使用偏好存储。 |
| `IBackgroundTasks` | 按所有者隔离任务 ID，线程池执行，`Running` 查询、`Cancel` 请求取消。等待返回任务处理异常；任务必须响应取消。 |
| `IInteractionService` | 确认处理器由宿主独占，未安装时返回 false；通知通过 `AppNotification` 消息分发。业务接口不依赖 WPF。 |

### 回调内的退出请求

停止和卸载要先等正在执行的协作回调结束。命令、订阅或后台任务需要退出时，应把请求交给外层协调者，然后返回；不要在回调中等待自己的退出结果。

- 在当前宿主的协作调用链内，`BuildModularHost()` 返回的宿主拒绝 `StopAsync`、`Dispose` 和 `DisposeAsync`，抛出 `InvalidOperationException`，不启动停止或释放流程。其他宿主不受影响。
- 运行期插件仍被当前调用链占用时，`UnloadAsync` 返回 `Failed`，`FailureStage` 为 `self-wait`。这是拒绝本次请求，不是卸载失败后的重装禁令。外层已在卸载时，原请求继续负责清理。
- 判断依赖正常流动的 `ExecutionContext`，覆盖嵌套调用，回调结束后失效。不要通过自行取用底层 Generic Host 或抑制上下文流动绕过检查。此保护不处理任意跨线程等待环，也不保证忽略取消的任务能在期限内结束。

### 运行期插件卸载的等待预算

为 `IPluginLifecycleService.UnloadAsync` 传入带超时的取消令牌。排队取得写入许可前取消会放弃请求；准入后取消只让当前等待者收到 `OperationCanceledException`，不代表已卸载，也不取消清理。省略令牌时仍等待完整结果。

- 当插件操作入口仍开放时，针对正在卸载的同一 ID 再调用 `UnloadAsync`，可用独立的令牌等待同一结果。事务结束后不重放历史结果；宿主关门后仍返回 `host-state`。
- 卸载先撤销命令等入口，等取消回调和在途工作都结束后再停止模块、释放容器。其他写请求按原有规则排队，包括直接装载和重装。若不希望它们在排空后执行，也要为它们传入取消令牌。
- 事件 1049 记录实际卸载的最终结论、失败阶段和总耗时，即使没有调用方仍在等待。只有 `Released` 允许重装。1046 只说明已调用加载上下文的卸载方法，不能当作回收证明。
- 如果插件永不返回，写操作和宿主清理仍可能一直等待。不要在等待超时后立即同步释放宿主，也不要删除、替换正在使用的插件目录。

### WPF Shell 接线

```csharp
var surface = services.GetRequiredService<IWpfCommandSurface>();
var shortcuts = surface.Attach(window);
var menu = surface.Bind(window, fileMenu, CommandPlacement.Menu, "File");
var tools = surface.Bind(window, toolbar, CommandPlacement.Toolbar);
var presentation = services.GetRequiredService<IWpfInteractionPresenter>()
    .Attach(window, ShowConfirmationAsync, ShowNotification);
```

在窗口 UI 线程调用。`fileMenu` 和 `toolbar` 是 Shell 预留的空 `ItemsControl`。每次绑定一个位置，可用 `Navigation`、`Settings` 生成页面入口按钮，实际导航由对应命令发起。菜单生成 `MenuItem`，其他位置生成 `Button`；`Tag` 为 `CommandContribution`。`OpenIcon` 通过来源插件及资源 key 读取清单资源，流由调用方释放。自定义布局可使用 `CreateCommand(id)`。绑定在窗口 `Closed` 时自动解除，也可在 UI 线程提前释放。确认、通知样式由宿主提供，框架调度到窗口线程。

### 设置升级

```csharp
builder.Services.AddJsonSettings(options => options.SchemaVersion = 2);
builder.Services.AddSingleton<ISettingsMigration, RenameTheme>();

sealed class RenameTheme : ISettingsMigration
{
    public int FromVersion => 1;
    public void Migrate(IDictionary<string, System.Text.Json.JsonElement> values)
    {
        if (values.Remove("theme", out var value)) values.TryAdd("ui.theme", value);
    }
}
```

无版本的旧文件视为版本 1；新文件直接使用目标版本。首次访问在文件存储锁内按版本顺序执行单步迁移。缺步、重复版本、敏感键、迁移抛错、取消或写入失败不提交升级。未来版本拒绝降级写入。迁移只修改传入的临时键值，不重入存储，不做外部副作用。

## Phase C：动态贡献生命周期

**装载时机**：WPF 宿主应先显示 Shell，等首次渲染和主题资源初始化完成，再装载需要重装的运行期插件。测试中，提前装载会使 WPF 的程序集名称缓存持有插件程序集，即使菜单已撤销也可能得到 `Unconfirmed`。不要清理 WPF 私有缓存或跳过回收校验。只有 `Released` 才允许重装；出现 `Unconfirmed` 时查看事件 1048 并重启宿主。启动期插件始终随宿主退出。

1. 每个插件容器获得自己的消息、命令、任务和交互入口。宿主负责分配插件 ID，插件不能冒用其他所有者，不能覆盖宿主确认处理器。
2. 初始化期间预留命令 ID 和快捷键，成功激活后才向目录、订阅者和 WPF 发布；失败回滚会撤销预留。插件在启动期主动产生的外部副作用不属于事务。
3. 停止、卸载或回滚时先禁止新调用并清除注册，再取消并等待在途协作操作，然后停止模块并释放插件容器。宿主关停也会排空登记的后台任务。不要在受跟踪回调中等待自身卸载或宿主停止，应将退出请求交给回调外的宿主逻辑。
4. WPF 在 Dispatcher 上异步刷新目标，旧按钮即使暂时还在视觉树中也只按 ID 路由，不保存插件委托。重新装载同 ID 命令后可复用旧命令适配器。获取资源时重新查询当前目录，不缓存插件对象。

可复现验收见 `CollaborationTests`、`JsonSettingsStoreTests`、`PluginLifecycleServiceTests` 和 `CommandSurfaceTests`。测试含实际独立 ALC 装载、取消、回滚、菜单投影、资源访问与回收验证；不等价于任意 XAML/BAML、进程 IPC、WebView 或外部 SDK 的支持承诺。
