using System.Windows;
using Axinyp.AppFramework.Abstractions.Localization;
using Axinyp.AppFramework.Abstractions.Startup;
using Axinyp.AppFramework.Abstractions.Wpf;

namespace Axinyp.AppFramework.Wpf.Localization;

/// <summary>把动态本地化绑定源挂到 Application.Resources，并转发文化变更。</summary>
internal sealed class WpfLocalizationStartupTask(
    WpfLocalizationBindingSource source,
    ILocalizationService localization,
    IUiDispatcher uiDispatcher) : IStartupTask
{
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dispatcher = uiDispatcher.GetApplicationDispatcher();
        await uiDispatcher.InvokeAsync(dispatcher, () =>
        {
            Application.Current.Resources[WpfLocalizationBindingSource.ResourceKey] = source;
            localization.CultureChanged += (_, _) => source.NotifyCultureChanged();
        }).ConfigureAwait(false);
        await source.NotifyCultureChangedAsync().ConfigureAwait(false);
    }
}
