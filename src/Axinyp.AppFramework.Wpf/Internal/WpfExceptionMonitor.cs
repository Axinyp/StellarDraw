using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Diagnostics;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>由协调器在 UI 线程挂接和撤销；不让进程级事件在停机后持有宿主服务。</summary>
internal sealed class WpfExceptionMonitor(Dispatcher dispatcher, IApplicationExceptionReporter reporter) : IDisposable
{
    private volatile bool _attached;

    internal void Attach()
    {
        dispatcher.VerifyAccess();
        if (_attached) return;
        _attached = true;
        dispatcher.UnhandledException += OnDispatcherException;
        dispatcher.ShutdownStarted += OnDispatcherShutdown;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
        TaskScheduler.UnobservedTaskException += OnTaskException;
    }

    public void Dispose()
    {
        if (!_attached) return;
        _attached = false;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainException;
        TaskScheduler.UnobservedTaskException -= OnTaskException;
        dispatcher.UnhandledException -= OnDispatcherException;
        dispatcher.ShutdownStarted -= OnDispatcherShutdown;
    }

    private void OnDispatcherShutdown(object? sender, EventArgs args) => Dispose();

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        var context = new ApplicationExceptionContext(args.Exception, ApplicationExceptionSource.Dispatcher);
        if (Report(context) && context.CanHandle)
            args.Handled = true;
    }

    private void OnDomainException(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception error)
            Report(new(error, ApplicationExceptionSource.AppDomain, args.IsTerminating));
    }

    private void OnTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
        => Report(new(args.Exception, ApplicationExceptionSource.UnobservedTask));

    private bool Report(ApplicationExceptionContext context)
    {
        if (!_attached) return false;
        try { return reporter.Report(context); }
        catch (Exception) { return false; } // 自定义报告器也不能改变运行时的默认异常行为。
    }
}
