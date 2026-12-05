# Axinyp.AppFramework.Wpf

WPF 宿主适配层：在不污染 `Axinyp.AppFramework`（`net10.0`、无 UI 依赖）的前提下，提供基于原生 DI 的显式 View/VM 映射与窗口、区域、导航、对话框、主题、本地化能力。

## 能力

- **显式 View 映射**：通过 `AddView<TViewModel, TView>()` 注册精确的一对一 ViewModel → View 映射；不使用命名约定、反射扫描或基类回退。
- **VM-first 窗口显示**：`IWindowManager` 从 DI 解析 ViewModel、定位并创建 View，统一设置 `DataContext`。
- **窗口级作用域**：泛型显示 API 为每个窗口创建独立 `IServiceScope`，窗口关闭或显示失败时释放。
- **UI Dispatcher 边界**：`IUiDispatcher` 是 WPF 包专属、可替换的调度边界；Dispatcher 关闭后拒绝新的 UI 调度，所有调用方均应等待并观察其返回任务。
- **关闭期资源释放**：Region 注销在 Dispatcher 可用时解除视觉树并释放 scope；关闭期不触碰视觉属性，但仍保证释放 ViewModel 与 DI scope。`CanGoBack` 可从后台线程读取。
- **原生模态支持**：保留 WPF `ShowDialog()` 语义，模态窗口必须显式提供 Owner。
- **区域导航**：`IRegionManager` 显式托管 `ContentControl`，`INavigationService` 提供 VM-first 前进/返回、参数传递和离开确认；后退栈只保存轻量导航记录，不缓存视觉树。
- **Dialog 协议**：`IDialogService`、`IDialogAware` 与 `IDialogResult` 支持窗口级参数、请求关闭和关闭拦截。
- **主题**：`IThemeService` 切换受信任的应用级 `ResourceDictionary`，并将主题 ID 作为用户偏好持久化；可切换资源必须使用 `DynamicResource`。
- **动态本地化**：核心 `ILocalizationService` 保存 culture，`{loc:Loc Key}` 将 XAML 绑定到资源并在文化切换时刷新。
- **插件 UI 贡献**：启动期插件可通过声明式 `IWpfUiContributionProvider` 贡献导航页、菜单/工具栏命令与设置页；宿主通过冻结 Catalog 统一渲染。

## 不包含的能力

本项目提供的是 **WPF 宿主基础设施**，而不是完整业务壳层。以下内容仍由上层应用自行决定：

- 具体业务页面、导航策略与权限控制；
- 消息框样式、主题资源内容与最终视觉规范；
- 菜单、工具栏、设置页等 UI Contribution 的最终渲染方式；
- 运行时热插拔插件管理界面。

## 使用

```csharp
using Axinyp.AppFramework.Extensions;
using Axinyp.AppFramework.Abstractions.Wpf;
using Axinyp.AppFramework.Wpf.Extensions;

var builder = Host.CreateApplicationBuilder(args);
builder.AddModularHosting();
builder.Services.AddWpfPresentation();

builder.Services.AddSingleton<MainWindowViewModel>();
builder.Services.AddView<MainWindowViewModel, MainWindow>();

await WpfApplicationLifecycle.RunAsync(this, new WpfApplicationLifecycleOptions
{
    HostFactory = () => builder.BuildModularHost(),
    ShellFactory = host => host.Services
        .GetRequiredService<IWindowManager>()
        .ShowAsync<MainWindowViewModel>(),
});
```

显示模态窗口时，调用方必须提供同一 Dispatcher 上已显示的 Owner：

```csharp
bool? accepted = await windows.ShowDialogAsync<SettingsViewModel>(Application.Current.MainWindow);
```

## 区域导航

XAML 仅标记区域名；实际注册在宿主完成加载后显式进行：

```xml
<ContentControl x:Name="MainContent"
                local:Region.Name="Main" />
```

```csharp
using var region = regionManager.RegisterRegion("Main", MainContent);
await navigation.NavigateAsync<HomeViewModel>("Main", parameter: lessonId);
await navigation.GoBackAsync("Main");
```

区域替换会清除旧 `DataContext` 并释放旧 DI scope，历史视觉树不会被缓存。注销 Region 时，Dispatcher 仍可用则先解除视觉树；若 Dispatcher 已关闭，则跳过视觉树访问但仍释放 scope。关闭期释放可能在调用方或任务线程执行，因此 scope 内服务必须在 Dispatcher 可用时完成 UI 解绑，关闭期 `Dispose` 不得访问 WPF 对象。

## Dialog 协议

```csharp
var result = await dialogs.ShowDialogAsync<SettingsDialogViewModel>(
    owner: Application.Current.MainWindow,
    parameters: new DialogParameters { ["Section"] = "AI" });
```

Dialog ViewModel 可实现 `IDialogAware`，在 `OnDialogOpened` 接收参数，并通过 `RequestClose` 返回 `DialogResult.Ok(payload)` 或 `DialogResult.Cancel()`。用户点击窗口关闭按钮同样会经过 `CanCloseDialog()`。

## 主题与本地化

```csharp
await themes.ApplyAsync("dark");
await localization.SetCultureAsync(CultureInfo.GetCultureInfo("en-US"));
```

主题只接受应用内受信任的 `pack://application` 资源字典；主题与文化都会写入 `ISettingsStore` 的用户偏好 JSON。`ThemeChanged` 总在应用 UI Dispatcher 上触发。该存储显式拒绝包含 `token`、`password`、`secret` 等敏感键，不能替代凭据管理器。

XAML 中用 `DynamicResource` 取得可切换颜色，使用 `LocExtension` 取得动态本地化文本：

```xml
<Grid Background="{DynamicResource App.BackgroundBrush}">
    <TextBlock Text="{loc:Loc MainWindow.Title}" />
</Grid>
```

`WpfApplicationLifecycle.RunAsync` 统一处理启动失败、协调关闭和 `Application.Exit` 兜底释放；消费者无需在 `OnExit` 中手工调用 `StopModularHostAsync()` 再释放 host。优雅停机、停机失败后的二次关闭与启动失败清理都端到端等待 `host.DisposeAsync()`，避免 UI 线程阻塞等待异步释放；`Application.Exit` 是同步事件，只能有界等待（超时后记录告警继续退出）；等待期间在存活 Dispatcher 线程上泵消息，依赖 Dispatcher 的释放实现也能在额度内完成（线程池调用方与已拆除的 Dispatcher 仍按阻塞方式等待）。释放进行期间重复关闭会被取消，直到异步释放返回才真正关闭窗口；若优雅停机仍处于在途未返回，二次关闭同样受 `ForceExitTimeout` 约束放行关窗且不重复调用释放，计时未到的再次关闭仍保持窗口打开。停机失败后的强制退出在 UI 线程之外执行释放，并受 `ForceExitTimeout`（默认 10 秒，启动时校验为 `(0, uint.MaxValue - 1 ms]`）约束，释放挂死时窗口仍会在上限后关闭；若这次强制释放由二次关闭的在途停机失败触发，它与关窗共用同一个截止时间，并在放行关窗前把超时发布给等待 `ShutdownAsync` 的调用方，不会重开完整窗口。所有宿主（含 `IAsyncDisposable`）的释放都在线程池执行，线程契约为「释放不得依赖 UI 线程亲和」：需要 WPF 对象的资源必须自行经 `Dispatcher.InvokeAsync` 调度，或改在 `BeforeHostStopAsync` 中完成。宿主停止（含模块 `StopAsync`）与业务收尾 `BeforeHostStopAsync` 都在线程池执行——同步阻塞的停止/收尾不得留在 UI 线程，否则第二次关闭无法进入、强制退出计时无从启动；收尾中的 UI 亲和工作须自行经 `Dispatcher.InvokeAsync` 调度，并在 Dispatcher 已开始关闭（真实退出）时跳过：`Application.Exit` 会同步阻塞 Dispatcher，排回 UI 的续体在进程退出前不会再执行，收尾必须可被放弃，不能把关键持久化只放在这里。宿主启动（`StartAsync` 与模块启动）同样在线程池执行（容器仍在调用线程构建）：启动逻辑不得依赖 UI 线程亲和，需要 UI 的初始化须自行调度到 Dispatcher。真实 `Application.Exit` 发生时框架继续等待业务收尾与启动工作（同步等待泵消息推进其 UI 续体），只有 Dispatcher 开始/完成拆除时才按孤儿放弃并直接停止与释放：等待超时只发布可重放的结论，不会把仍在访问宿主的任务当成交出清理。Exit 已经认领释放后，随后重入的关窗/停机请求不会再启动一次停机，只重放同一结论。`ShutdownAsync` 只有清理真正完成才成功返回：强制释放超时/失败会抛异常，且之后的重复调用会重放同一结论；强制关窗期限先到时等待方收到 `TimeoutException`，不会永久挂起；优雅阶段失败后统一以强制释放结论为准（原始异常只进日志与超时异常 `Data`），先来后到的等待方观察到同一结果；在停机/释放回调内重入调用会抛出 `InvalidOperationException`。启动尚未完成时调用（宿主已启动、协调器未注册）会等待启动结果再停机：启动失败则启动路径完成停止与释放后返回，其宿主释放失败会把该异常抛给等待方；从启动回调内部等待会抛出 `InvalidOperationException`（否则会与 `RunAsync` 互锁）。`Application.Exit` 兜底等待的在途停机以失败结束后，若宿主仍未释放则按有界预算接管一次释放；兜底直接释放的异常只记录日志，不向退出回调上抛。优雅停机、强制释放与 Exit 兜底共享同一个宿主释放任务，任一入口在途时其他入口只等待、不会并发释放同一宿主（只有上一次尝试失败结束后强制路径才重试）；`ILoggerFactory` 解析失败时回退到空日志器，清理不依赖日志路径。程序化退出（菜单“退出”等）可先 `await WpfApplicationLifecycle.ShutdownAsync(Application.Current)`：它与关窗共享同一次停机，后台线程调用会先调度到 UI Dispatcher，释放完成后再调用 `Application.Shutdown()`；UI Dispatcher 已经结束时，后台调用改为在调用线程推进停机，已发布的结论（完成、释放失败或强制关窗超时）会原样到达，而不是调度取消。协调器与启动门闩按 `Application` 弱关联存放：`Application.Exit` 之后 WPF 清空 `Properties` 也不影响停机结论的重放，退出后的公开调用仍得到同一失败/超时。已派发到 UI 的停机在 Dispatcher 结束后仍会完成并把结论交还后台调用方（等待共享完成信号不捕获 UI 上下文）。`Application.Exit` 的等待额度与在途强制关窗/强制释放共用同一截止时间，强制释放超时后不再追加完整窗口。协调器注册即清理所有权边界：后置初始化异常（含其日志抛错）只记录，不再回落到启动失败分支停止/释放宿主。停机结论的发布顺序为「先落定状态与结论、再唤醒等待方」，等待方不会把已发布的超时误判成优雅失败而在 `StopAsync` 在途时另起释放；关窗期限与强制释放的等待不捕获 UI 上下文，UI 线程启动的强制释放在 Dispatcher 结束后仍能向后台调用方发布成功或超时；`Application.Exit` 直接释放结束后发布可重放终态，退出后的公开调用只重放结论，不会在后台重跑 `BeforeHostStopAsync`/`StopAsync`。Exit 兜底在任何异步等待之前订阅：宿主启动或 Shell 创建期间收到退出请求时，启动门闩立即得到「清理未确认」结论（等待方不会挂起），启动续体若仍被推进则负责停止与释放宿主，不与启动中的宿主并发释放；`Application.Exit` 在额度内等不到在途停机会发布可重放的 `TimeoutException`，而不是静默返回；Exit 的在途等待与兜底接管共用同一绝对截止时间（不超过 `ExitDisposeTimeout` 与 `ForceExitTimeout` 的较小者）。各等待分支以已发布的最终结论优先于在途任务自身异常，先来后到的调用方拿到同一份结论。优雅停机的「对外结论」与「实际工作」是两个任务：期限超时或 Exit 兜底只结束结论，停止与释放在途时任何路径都不会接管释放（否则会在 `StopAsync` 仍在运行时释放宿主）。启动期真实退出不再依赖 UI 续体：宿主已创建时 Exit 兜底在后台接续清理并在 Exit 事件内做有界等待，Dispatcher 已结束也会完成停止与释放，启动路径与兜底通过共享清理任务只执行一次；启动回调内部触发的退出仍交给启动路径。协调器所有权以启动门闩注册成功为条件：`ShellFactory` 返回 `null` 按启动失败清理，挂接中途失败先撤销已挂接处理器。启动期退出的后台清理等启动工作真正结束（`StartupSettled`）后才停止与释放：Exit 事件的有界等待只约束阻塞时长，不取消启动任务、不与仍在启动的宿主并发清理；清理任务由启动路径与兜底共享并自行发布门闩结论，任何一条续体被丢弃，等待方也能在额度内拿到结论（额度耗尽为可重放的 `TimeoutException`）。二次关闭时不再以「停机任务已失败」判断清理结束（实际工作在 `finally` 中总是成功完成），宿主未释放则在强制退出剩余额度内等待接管后的释放，释放未完成不会提前关窗。启动期退出的后台清理先等登记的实际启动任务（宿主启动与 Shell 创建）在线程池上结束，再等启动续体发布 `StartupSettled` 或 Dispatcher 结束二者之一：续体被丢弃时清理不再无限等待 UI 信号，宿主仍会被停止与释放。停机终态首次发布即提交：首次释放失败之后的重试成功不会把 Exit 终态改写为成功，退出前后调用 `ShutdownAsync` 得到同一份结论。启动期 Exit 的同步等待预算截断到 `Task.Wait(TimeSpan)` 可表示的 `int.MaxValue` 毫秒，配置允许的更大 `ForceExitTimeout` 不会让退出回调抛出越界异常。真实 `Application.Exit` 期间框架的同步等待会在存活的 Dispatcher 线程上泵消息（嵌套帧 + 短周期轮询）：排队的 UI 续体——包括宿主启动期依赖 Dispatcher 的初始化与消费者的 UI 收尾——在退出返回前真正执行，等待上限不变；线程池上的调用方与已关闭的 Dispatcher 仍按阻塞方式等待，超时仍发布可重放的结论。Exit 直接释放的等待方挂在独立的对外结论上（`_exitConclusion`）：释放超时后仍在阻塞的释放任务不会再让退出期间重入的 `ShutdownAsync` 永久等待，早到与晚到调用方得到同一份超时；直接释放路径同样禁止在释放回调内重入 `ShutdownAsync`（立即抛出，不会等待自身）。Exit 路径上的诊断日志投递到线程池，提供程序同步阻塞时进程仍能立即退出（日志可能随进程终止而丢失）。业务收尾的等待在期间持续观察 Dispatcher：一旦开始/完成拆除就放弃等待并继续停止与释放，而不是只在调用收尾前检查一次。启动期收到的 Exit 回调不按 `StartupActive` 判断「是否在启动调用栈上」：WPF 排队的 `Shutdown` 会恢复入队时的执行上下文，标记可能只是残留，框架一律在有界预算内泵消息等待共享清理；真正在启动回调内同步触发的退出由 `AppDomain.ProcessExit` 兜底再等一次预算（Dispatcher 已拆除时按 1 秒宽限完成停止与释放）。同步等待对取消与失败给出相同语义（抛 `AggregateException`），调用方不会把取消当清理完成。退出关键路径上的诊断（停机开始、强制重试的迟到失败）不在同步阶段写日志。同步等待的期限计时不依赖 Dispatcher 优先级调度：Normal 及更高优先级队列持续有工作时，等待仍按 `ForceExitTimeout`/`ExitDisposeTimeout` 返回。宿主工厂（`HostFactory`）内部若运行嵌套消息循环并在此期间收到退出请求，框架在工厂返回后不再启动宿主，直接按启动失败路径停止并释放。Exit 期间优雅停机失败时，`Application.Exit` 已认领退出但没有其他接管者：框架会在写失败日志之前认领一次尽力释放，失败日志阻塞不再导致宿主永不释放。同步等待是协作式上限，正在执行的 UI 回调不会被抢占，期限到达后等待在该回调返回时结束。legacy 宿主卸载不要求调用线程在 UI Dispatcher 上：UI 亲和清理逐个派发，非 UI 清理在原线程完成；上一次加载被 Dispatcher 拆除中断时不会永久占用门闩，卸载/释放静默返回，新的加载则明确报错。被中断的加载已创建的插件、视图句柄、取消源与加载上下文由卸载/释放路径接管：取消加载令牌与卸载 ALC 可跨线程执行，插件停止与视图清理无法确认时抛出「未确认清理」，首次失败结论会重放。门闩等待后的加载主体会显式回投控件所属 Dispatcher，不因续体离开 UI 线程而被判为跨线程调用；Dispatcher 已拆除时的插件停止/释放在线程池内联执行并受 5 秒上限约束，超时记为清理失败并跳过后续释放。后台完成释放的同时收到二次关闭会直接放行窗口（状态与在途任务在同一临界区读取），不会留下「强制退出已请求但无人放行」的死局。legacy 宿主的清理失败不会因为「活动状态已清空」被后续调用静默改写为成功：卸载/释放未确认完成的结论会被重放，直到新插件完整提交状态；生命周期门闩按持有者判断是否放弃等待，卸载正在清理期间排队的释放会等它结束，而不是绕过清理；Dispatcher 已拆除时插件停止/释放的五秒上限也覆盖插件在返回 `Task` 前的同步阻塞阶段。同步等待在期限点先确认任务是否完成、再观察失败或取消，不会把终态误报成成功。legacy 中断加载的接管只执行一次清理：并发卸载/释放等待同一次清理并拿到同一结论，不会在清理尚未结束时提前返回成功；加载失败后的回滚与接管共享同一批资源，回滚在途时接管只等结果、不重复取消或卸载；回滚信号只属于发起它的那次加载，上一次回滚成功不会再让重试加载被中断时误报成功。退出触发的启动清理不再固定等满 1 秒孤儿宽限：宽限始终占退出预算的一半（并受默认 1 秒封顶），`StopAsync`/`DisposeAsync` 在退出额度内仍能开始。Dispatcher 拆除且宽限到期后，启动清理不再只放弃 UI 亲和分区：未完成的启动任务（含宿主启动）一并放弃并取消启动令牌，永不返回的 `Host.StartAsync` 不再吃光退出预算；已完成的启动任务照常整体等待。清理所有权由启动门闩单次认领：协调器注册与退出兜底互斥，自定义日志工厂在解析/构造期间重入退出请求也不会让两条清理路径并存，注册落败的启动路径按启动失败清理。legacy 宿主的中断接管绑定加载轮次，新一轮已登记但未提交的资源不会被上一轮接管误清理。启动服务在启动令牌上登记的取消回调不会阻塞清理：孤儿放弃使用 `CancelAsync()`，回调在线程池执行、异常只记诊断；legacy 插件在返回 `Task` 前同步抛错视为操作已结束，回滚仍会释放插件，只有随 Dispatcher 拆除无法确认完成才跳过。若业务还需要在停止 Host 前收尾（例如卸载产品私有插件），应通过 `BeforeHostStopAsync` 显式注册，而不是复制宿主停止逻辑。

## 本地包消费说明

当前仓库已经验证过：

- `dotnet pack` 生成本地 `.nupkg`；
- 外部消费者通过本地目录源恢复 `Axinyp.AppFramework` / `Axinyp.AppFramework.Wpf`；
- 最小 WPF 宿主可完成编译与装配。

当前不做的事情：

- 不推送到任何线上公共包源；
- 不把本项目描述为已经对外正式发布；
- 不保证公网版本号策略或线上兼容承诺。

如果只是本地验证，可直接参考仓库中的：

```text
consumer-smoke/
```

它演示了如何不依赖源码 `ProjectReference`，仅使用本地包源完成恢复与编译。

详见 [DESIGN.md](DESIGN.md)。
