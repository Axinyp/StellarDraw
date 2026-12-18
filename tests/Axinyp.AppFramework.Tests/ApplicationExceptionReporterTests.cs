using Axinyp.AppFramework.Abstractions.Diagnostics;

namespace Axinyp.AppFramework.Tests;

public sealed class ApplicationExceptionReporterTests
{
    [Fact]
    public void Report_LogsOriginalAndIsolatesFailingAndRecursiveHandlers()
    {
        var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddModularHosting().AddModularHosting();
        var original = new InvalidOperationException();
        var failure = new ArgumentException();
        IApplicationExceptionReporter? reporter = null;
        var calls = new List<int>();
        var nestedResult = true;
        services.AddSingleton<IApplicationExceptionHandler>(new Handler(context =>
        {
            calls.Add(1);
            nestedResult = reporter!.Report(context);
            throw failure;
        }));
        services.AddSingleton<IApplicationExceptionHandler>(new Handler(_ => { calls.Add(2); return true; }));
        services.AddSingleton<IApplicationExceptionHandler>(new Handler(_ => { calls.Add(3); return false; }));
        using var provider = services.BuildServiceProvider();
        reporter = Assert.Single(provider.GetServices<IApplicationExceptionReporter>());

        Assert.True(reporter.Report(new(original, ApplicationExceptionSource.Dispatcher)));
        Assert.False(nestedResult);
        Assert.Equal([1, 2, 3], calls);
        Assert.Collection(logs.Entries,
            entry => { Assert.Equal(1070, entry.EventId.Id); Assert.Same(original, entry.Exception); },
            entry => { Assert.Equal(1071, entry.EventId.Id); Assert.Same(failure, entry.Exception); });
    }

    [Fact]
    public void Report_OnlyRecoverableDispatcherExceptionsCanBeHandled()
    {
        var seen = new List<ApplicationExceptionContext>();
        var services = new ServiceCollection().AddModularHosting();
        services.AddSingleton<IApplicationExceptionHandler>(new Handler(context => { seen.Add(context); return true; }));
        using var provider = services.BuildServiceProvider();
        var reporter = provider.GetRequiredService<IApplicationExceptionReporter>();
        var exception = new InvalidOperationException();
        var contexts = new ApplicationExceptionContext[]
        {
            new(exception),
            new(exception, ApplicationExceptionSource.UnobservedTask),
            new(exception, ApplicationExceptionSource.AppDomain, true),
            new(exception, ApplicationExceptionSource.Dispatcher, true),
            new(new AggregateException(exception, new OutOfMemoryException()), ApplicationExceptionSource.Dispatcher),
            new(new Exception("wrapper", new AccessViolationException()), ApplicationExceptionSource.Dispatcher),
            new(new StackOverflowException(), ApplicationExceptionSource.Dispatcher),
        };
        foreach (var context in contexts)
            Assert.False(reporter.Report(context));
        Assert.Equal(contexts, seen);
    }

    [Fact]
    public void Report_NoPolicy_DoesNotSwallowDispatcherException()
    {
        using var provider = new ServiceCollection().AddModularHosting().BuildServiceProvider();
        var reporter = provider.GetRequiredService<IApplicationExceptionReporter>();
        Assert.False(reporter.Report(new(new InvalidOperationException(), ApplicationExceptionSource.Dispatcher)));
    }

    private sealed class Handler(Func<ApplicationExceptionContext, bool> handle) : IApplicationExceptionHandler
    {
        public bool TryHandle(ApplicationExceptionContext context) => handle(context);
    }
}
