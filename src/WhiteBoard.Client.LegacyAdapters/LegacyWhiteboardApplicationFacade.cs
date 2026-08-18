using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Core.Domain;

namespace WhiteBoard.Client.LegacyAdapters;

/// <summary>
/// 将 legacy Session 的公开 UI 快照映射为产品工作区 DTO。
/// 该 facade 不读取 plugin、View、DataContext 或 Session 私有状态。
/// </summary>
internal sealed class LegacyWhiteboardApplicationFacade : IWhiteboardApplicationFacade
{
    private readonly LegacyBoardRuntime _runtime;
    private readonly ILogger<LegacyWhiteboardApplicationFacade>? _logger;

    internal LegacyWhiteboardApplicationFacade(
        LegacyBoardRuntime runtime,
        ILogger<LegacyWhiteboardApplicationFacade>? logger = null)
    {
        _runtime = runtime;
        _logger = logger;
    }

    public async Task<ApplicationResult<WorkspaceSnapshotDto>> CaptureWorkspaceAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await _runtime.CaptureUiSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
            return ApplicationResult<WorkspaceSnapshotDto>.Success(MapWorkspace(snapshot));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard workspace snapshot capture failed.");
            return ApplicationResult<WorkspaceSnapshotDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    public async Task<ApplicationResult<byte[]>> CapturePackageAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return ApplicationResult<byte[]>.Success(
                await _runtime.CapturePackageAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document capture produced invalid data.");
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard document package capture failed.");
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.InternalFailure);
        }
    }

    public async Task<ApplicationResult<bool>> ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _runtime.ReplacePackageAsync(package, cancellationToken)
                .ConfigureAwait(false);
            return ApplicationResult<bool>.Success(true);
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<bool>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document package was invalid.");
            return ApplicationResult<bool>.Failure(ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<bool>.Failure(ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard document package replacement failed.");
            return ApplicationResult<bool>.Failure(ProductErrorCode.InternalFailure);
        }
    }

    private static WorkspaceSnapshotDto MapWorkspace(SessionUiSnapshot snapshot)
    {
        var pages = snapshot.Pages.Pages
            .Select(page => new WorkspacePageDto(
                page.Id,
                page.Title,
                page.Background,
                page.Index,
                page.Version))
            .ToArray();

        return new WorkspaceSnapshotDto(
            snapshot.Revision,
            new CanvasSizeDto(snapshot.CanvasSize.Width, snapshot.CanvasSize.Height),
            new ReadOnlyCollection<WorkspacePageDto>(pages),
            snapshot.Pages.CurrentPageId,
            snapshot.Pages.CurrentIndex,
            new HistoryAvailabilityDto(
                snapshot.History.CanUndo,
                snapshot.History.CanRedo));
    }
}

/// <summary>
/// 将产品 facade 和其私有 legacy runtime 注册到 Client 应用容器。
/// </summary>
public static class WhiteboardApplicationServiceCollectionExtensions
{
    /// <param name="services">要添加产品服务的应用容器。</param>
    /// <returns>同一个应用容器实例。</returns>
    public static IServiceCollection AddWhiteboardApplication(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<LegacyBoardRuntime>(_ => new LegacyBoardRuntime());
        services.AddSingleton<IWhiteboardApplicationFacade>(serviceProvider =>
            new LegacyWhiteboardApplicationFacade(
                serviceProvider.GetRequiredService<LegacyBoardRuntime>(),
                serviceProvider.GetService<ILogger<LegacyWhiteboardApplicationFacade>>()));
        return services;
    }
}
