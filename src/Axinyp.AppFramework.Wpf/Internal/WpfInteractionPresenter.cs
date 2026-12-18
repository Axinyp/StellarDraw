using System.Windows;
using System.Windows.Threading;
using Axinyp.AppFramework.Abstractions.Collaboration;

namespace Axinyp.AppFramework.Wpf.Internal;

/// <summary>应用提供对话框及通知样式。框架只负责线程切换、窗口生命周期与取消。</summary>
internal sealed class WpfInteractionPresenter(IInteractionService interactions, IMessageBus messages) : IWpfInteractionPresenter
{
    public IDisposable Attach(Window owner, Func<ConfirmationRequest, CancellationToken, Task<bool>> confirm,
        Action<AppNotification> notify)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(notify);
        owner.VerifyAccess();
        return new Presentation(owner, interactions, messages, confirm, notify);
    }

    private sealed class Presentation : IDisposable
    {
        private readonly Window _owner;
        private readonly IDisposable _confirmation;
        private readonly IDisposable _notifications;
        private readonly CancellationTokenSource _closed = new();
        private bool _disposed;

        internal Presentation(Window owner, IInteractionService interactions, IMessageBus messages,
            Func<ConfirmationRequest, CancellationToken, Task<bool>> confirm, Action<AppNotification> notify)
        {
            _owner = owner;
            var closed = _closed.Token;
            _confirmation = interactions.RegisterConfirmation(async (request, token) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(closed, token);
                var result = await owner.Dispatcher.InvokeAsync(() => confirm(request, linked.Token),
                    DispatcherPriority.Normal, linked.Token).Task.Unwrap().ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return result;
            });
            try
            {
                _notifications = messages.Subscribe<AppNotification>(async (notification, token) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(closed, token);
                    await owner.Dispatcher.InvokeAsync(() => notify(notification),
                        DispatcherPriority.Normal, linked.Token).Task.ConfigureAwait(false);
                });
            }
            catch { _confirmation.Dispose(); throw; }
            owner.Closed += OnClosed;
        }

        private void OnClosed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            _owner.VerifyAccess();
            if (_disposed) return;
            _disposed = true;
            _owner.Closed -= OnClosed;
            _confirmation.Dispose();
            _notifications.Dispose();
            try { _closed.Cancel(); }
            catch (AggregateException) { /* 取消回调不得阻断窗口关闭。 */ }
            finally { _closed.Dispose(); }
        }
    }
}
