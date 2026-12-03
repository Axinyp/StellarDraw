using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Axinyp.AppFramework.Abstractions.Wpf;
using Axinyp.AppFramework.Wpf.Extensions;

namespace Axinyp.AppFramework.Wpf.Tests;

public sealed class WindowManagerTests
{
    [Fact]
    public async Task ShowAsync_CreatesMappedWindowBindsViewModelAndDisposesScopeWhenClosed()
    {
        await Sta.RunAsync(async () =>
        {
            var probe = new DisposalProbe();
            var services = new ServiceCollection();
            services.AddWpfPresentation();
            services.AddScoped(_ => probe);
            services.AddScoped<ScopedWindowViewModel>();
            services.AddView<ScopedWindowViewModel, ScopedWindow>();
            using var provider = services.BuildServiceProvider();
            var windows = provider.GetRequiredService<IWindowManager>();

            var window = await windows.ShowAsync<ScopedWindowViewModel>();

            Assert.IsType<ScopedWindow>(window);
            Assert.IsType<ScopedWindowViewModel>(window.DataContext);
            Assert.True(window.IsVisible);
            Assert.False(probe.Disposed);

            window.Close();

            Assert.True(probe.Disposed);
        });
    }

    [Fact]
    public async Task ShowAsync_RejectsMappedViewThatIsNotWindowAndDisposesScope()
    {
        await Sta.RunAsync(async () =>
        {
            var probe = new DisposalProbe();
            var services = new ServiceCollection();
            services.AddWpfPresentation();
            services.AddScoped(_ => probe);
            services.AddScoped<NonWindowViewModel>();
            services.AddView<NonWindowViewModel, NonWindowView>();
            using var provider = services.BuildServiceProvider();
            var windows = provider.GetRequiredService<IWindowManager>();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => windows.ShowAsync<NonWindowViewModel>());

            Assert.Contains("不是 Window", exception.Message);
            Assert.True(probe.Disposed);
        });
    }

    [Fact]
    public async Task ShowAsync_WhenDispatcherIsUnavailable_DoesNotCreateScopeOrWindow()
    {
        await Sta.RunAsync(async () =>
        {
            RejectingWindowViewModel.Reset();
            var services = new ServiceCollection();
            services.AddSingleton<IUiDispatcher>(new RejectingUiDispatcher(Application.Current.Dispatcher));
            services.AddWpfPresentation();
            services.AddScoped<RejectingWindowViewModel>();
            services.AddView<RejectingWindowViewModel, RejectingWindow>();
            using var provider = services.BuildServiceProvider();
            var windows = provider.GetRequiredService<IWindowManager>();

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => windows.ShowAsync<RejectingWindowViewModel>());

            Assert.Equal(0, RejectingWindowViewModel.CreatedCount);
        });
    }

    [Fact]
    public async Task ShowAsync_RejectsOwnerThatIsNotVisible()
    {
        await Sta.RunAsync(async () =>
        {
            var services = new ServiceCollection();
            services.AddWpfPresentation();
            services.AddTransient<WindowViewModel>();
            services.AddView<WindowViewModel, ScopedWindow>();
            using var provider = services.BuildServiceProvider();
            var windows = provider.GetRequiredService<IWindowManager>();
            var owner = new Window();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => windows.ShowAsync<WindowViewModel>(owner));

            Assert.Contains("仍处于显示状态", exception.Message);
        });
    }

    private sealed class ScopedWindowViewModel(DisposalProbe probe) : IDisposable
    {
        public void Dispose() => probe.Disposed = true;
    }

    private sealed class NonWindowViewModel(DisposalProbe probe) : IDisposable
    {
        public void Dispose() => probe.Disposed = true;
    }

    private sealed class WindowViewModel;

    private sealed class RejectingWindowViewModel
    {
        public RejectingWindowViewModel() => CreatedCount++;

        public static int CreatedCount { get; private set; }

        public static void Reset() => CreatedCount = 0;
    }

    private sealed class ScopedWindow : Window;
    private sealed class RejectingWindow : Window;
    private sealed class NonWindowView : UserControl;

    private sealed class DisposalProbe
    {
        public bool Disposed { get; set; }
    }
}
