using System.Diagnostics;
using System.IO;

namespace Axinyp.AppFramework.Wpf.Tests;

/// <summary>
/// 真实进程退出边界的验证：模拟测试无法复现 <see cref="System.Windows.Application.Shutdown()"/>
/// 同步阻塞 Dispatcher 的顺序，这里启动子进程探针（真实消息循环）观察停止与释放是否发生在进程结束前。
/// </summary>
public sealed class WpfLifecycleProcessProbeTests
{
    [Fact]
    public async Task ApplicationShutdown_PumpsQueuedUiTeardownAndCleansUpBeforeExit()
    {
        var result = await RunProbeAsync("application-shutdown");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("host-start", result.Events);
        // Exit 阻塞 Dispatcher 后，排队中的 UI 收尾只能靠嵌套消息泵推进：
        // 框架在同步等待里泵消息，收尾真正完成，而不是被永远搁置。
        Assert.Contains("teardown-ui", result.Events);
        Assert.Contains("teardown-done", result.Events);
        Assert.Contains("host-stop", result.Events);
        Assert.Contains("disposed", result.Events);
        Assert.Equal(1, Count(result.Events, "host-stop"));
        Assert.Equal(1, Count(result.Events, "disposed"));
        // 关键顺序：宿主释放必须发生在退出返回（app-exit 在 base.OnExit 之后记录）之前。
        Assert.True(IndexOf(result.Events, "disposed") < IndexOf(result.Events, "app-exit"),
            FormatFailure(result));
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(8), FormatFailure(result));
    }

    [Fact]
    public async Task ShutdownDuringShellStartup_CleansUpBeforeProcessExit()
    {
        var result = await RunProbeAsync("shutdown-during-startup");

        Assert.Equal(0, result.ExitCode);
        // Exit 只阻塞 Dispatcher 线程：同步等待期间的消息泵把 Shell 工厂的 UI 续体真正推进，
        // 启动因此看到退出请求并转入清理——Shell 出现后仍必须停止与释放宿主。
        Assert.Contains("shell", result.Events);
        Assert.True(IsOrdered(result.Events, "shell", "host-stop", "disposed", "app-exit"),
            FormatFailure(result));
        Assert.Equal(1, Count(result.Events, "host-stop"));
        Assert.Equal(1, Count(result.Events, "disposed"));
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(8), FormatFailure(result));
    }

    [Fact]
    public async Task ShutdownDuringShellStartup_WithStartupExecutionContext_CleansUpBeforeProcessExit()
    {
        var result = await RunProbeAsync("shutdown-during-startup-context");

        Assert.Equal(0, result.ExitCode);
        // 排队派发的退出回调携带启动期的执行上下文（StartupActive=true），
        // 但它不在启动调用栈上：Exit 必须继续泵消息等待清理，而不是立即返回。
        Assert.Contains("shell", result.Events);
        Assert.True(IsOrdered(result.Events, "shell", "host-stop", "disposed", "app-exit"),
            FormatFailure(result));
        Assert.Equal(1, Count(result.Events, "host-stop"));
        Assert.Equal(1, Count(result.Events, "disposed"));
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(8), FormatFailure(result));
    }

    [Fact]
    public async Task ExitDuringHostStartup_PumpsDispatcherBoundStartupAndCleansUpBeforeExit()
    {
        var result = await RunProbeAsync("exit-during-host-startup");

        Assert.Equal(0, result.ExitCode);
        // 宿主启动期的 Dispatcher 续体在 Exit 之后只能靠嵌套消息泵推进：
        // 启动必须真正完成（而不是被 Exit 冻住），随后才停止与释放。
        Assert.Contains("host-start-done", result.Events);
        Assert.True(IsOrdered(result.Events, "host-start-done", "host-stop", "disposed", "app-exit"),
            FormatFailure(result));
        Assert.Equal(1, Count(result.Events, "host-stop"));
        Assert.Equal(1, Count(result.Events, "disposed"));
        // 启动在 Exit 前完成，Shell 不应再被创建。
        Assert.DoesNotContain("shell", result.Events);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(8), FormatFailure(result));
    }

    [Fact]
    public async Task NormalClose_RunsDispatchedTeardownThenStopsHost()
    {
        var result = await RunProbeAsync("close");

        Assert.Equal(0, result.ExitCode);
        // 正常关窗路径 Dispatcher 仍在泵消息：消费者排回 UI 的收尾必须真正执行，
        // 且顺序固定为「收尾完成 → 停止宿主 → 释放宿主 → 退出返回」。
        Assert.True(IsOrdered(result.Events, "teardown-done", "host-stop", "disposed", "app-exit"),
            FormatFailure(result));
        Assert.Equal(1, Count(result.Events, "host-stop"));
        Assert.Equal(1, Count(result.Events, "disposed"));
    }

    [Fact]
    public async Task ExitDuringStopFailure_PumpsDispatcherAffineDisposeBeforeExit()
    {
        var result = await RunProbeAsync("exit-during-stop-failure");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("host-stop", result.Events);
        // 释放必须排回 Dispatcher：Exit 阻塞 Dispatcher 线程，只有嵌套消息泵能推进它；
        // 无泵的有界等待只能等满上限，OnExit 会带着未完成的清理返回。
        Assert.Contains("dispose-enter", result.Events);
        Assert.Contains("dispose-ui", result.Events);
        Assert.True(IsOrdered(result.Events, "dispose-ui", "disposed", "app-exit"),
            FormatFailure(result));
        Assert.Equal(1, Count(result.Events, "disposed"));
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(8), FormatFailure(result));
    }

    private static int IndexOf(IReadOnlyList<string> events, string name)
    {
        for (var index = 0; index < events.Count; index++)
        {
            if (events[index] == name)
                return index;
        }

        return -1;
    }

    private static int Count(IReadOnlyList<string> events, string name)
    {
        var count = 0;
        foreach (var item in events)
        {
            if (item == name)
                count++;
        }

        return count;
    }

    private static bool IsOrdered(IReadOnlyList<string> events, params string[] names)
    {
        var previous = -1;
        foreach (var name in names)
        {
            var index = IndexOf(events, name);
            if (index <= previous)
                return false;
            previous = index;
        }

        return true;
    }

    private static string FormatFailure(ProbeResult result)
        => $"exit={result.ExitCode}; elapsed={result.Elapsed.TotalSeconds:F1}s; " +
           $"events=[{string.Join(",", result.Events)}]; stderr=[{result.StandardError}]";

    private static async Task<ProbeResult> RunProbeAsync(string scenario)
    {
        var executable = LocateProbeExecutable();
        var eventsPath = Path.Combine(Path.GetTempPath(), $"stellardraw-lifecycle-probe-{Guid.NewGuid():N}.log");
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.Environment["PROBE_SCENARIO"] = scenario;
        startInfo.Environment["PROBE_EVENTS_PATH"] = eventsPath;

        var startedAt = Stopwatch.GetTimestamp();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动生命周期探针：{executable}");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(timeout.Token);
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            var standardError = await process.StandardError.ReadToEndAsync();
            var events = File.Exists(eventsPath) ? await File.ReadAllLinesAsync(eventsPath) : [];
            return new ProbeResult(process.ExitCode, elapsed, events, standardError);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            File.Delete(eventsPath);
        }
    }

    private static string LocateProbeExecutable()
    {
        const string projectName = "Axinyp.AppFramework.Wpf.LifecycleProbe";
        const string fileName = projectName + ".exe";

        // 测试输出：...\tests\<测试项目>\bin\<配置>\<TFM>\，探针输出在相邻项目目录的同样结构下。
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (output.Parent?.Parent?.Parent?.Parent is { } testsDirectory)
        {
            var candidate = Path.Combine(testsDirectory.FullName, projectName, "bin",
                output.Parent.Name, output.Name, fileName);
            if (File.Exists(candidate))
                return candidate;
        }

        // 兜底：构建系统把 AppHost 复制到测试输出目录时直接使用它。
        var copied = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(copied))
            return copied;

        throw new FileNotFoundException(
            $"未找到生命周期探针可执行文件（测试输出目录：{AppContext.BaseDirectory}）。", fileName);
    }

    private sealed record ProbeResult(int ExitCode, TimeSpan Elapsed, IReadOnlyList<string> Events, string StandardError);
}
