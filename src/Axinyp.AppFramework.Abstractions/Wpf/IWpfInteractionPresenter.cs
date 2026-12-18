using System.Windows;
using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Abstractions.Wpf;

/// <summary>将宿主确认与通知回调调度到指定窗口的 Dispatcher。</summary>
public interface IWpfInteractionPresenter
{
    /// <summary>只允许一个确认入口。窗口关闭自动脱离，在 UI 线程释放也可提前解除绑定。</summary>
    IDisposable Attach(Window owner, Func<ConfirmationRequest, CancellationToken, Task<bool>> confirm,
        Action<AppNotification> notify);
}
