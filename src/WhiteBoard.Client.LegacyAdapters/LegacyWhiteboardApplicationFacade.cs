using System.Collections.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WhiteBoard.Client.Application.Contracts;
using WhiteBoard.Core.Domain;

namespace WhiteBoard.Client.LegacyAdapters;

/// <summary>
/// 将 legacy Session 的公开快照映射为产品工作区 DTO。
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

    public async Task<ApplicationResult<DocumentPackageSnapshotDto>> CapturePackageSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await _runtime.CapturePackageSnapshotAsync(cancellationToken)
                .ConfigureAwait(false);
            return ApplicationResult<DocumentPackageSnapshotDto>.Success(
                new DocumentPackageSnapshotDto(snapshot.Package, snapshot.ContentStamp));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document capture produced invalid data.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard document package capture failed.");
            return ApplicationResult<DocumentPackageSnapshotDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    public async Task<ApplicationResult<string>> CaptureContentStampAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return ApplicationResult<string>.Success(
                await _runtime.CaptureContentStampAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<string>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<string>.Failure(ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Whiteboard content stamp capture failed.");
            return ApplicationResult<string>.Failure(ProductErrorCode.InternalFailure);
        }
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> ReplacePackageAsync(
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            token => _runtime.ReplacePackageAsync(package, token),
            "Whiteboard document package replacement failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> CreateNewDocumentAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.CreateNewDocumentAsync,
            "Whiteboard new document creation failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> AddPageAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.AddPageAsync,
            "Whiteboard page creation failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> SelectPageAsync(
        string pageId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pageId))
            return Task.FromResult(ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.PageNotFound));

        return ExecuteWorkspaceOperationAsync(
            token => _runtime.SelectPageAsync(pageId, token),
            "Whiteboard page selection failed.",
            cancellationToken);
    }

    public Task<ApplicationResult<WorkspaceOperationResultDto>> UndoAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.UndoAsync,
            "Whiteboard undo failed.",
            cancellationToken);

    public Task<ApplicationResult<WorkspaceOperationResultDto>> RedoAsync(
        CancellationToken cancellationToken = default) =>
        ExecuteWorkspaceOperationAsync(
            _runtime.RedoAsync,
            "Whiteboard redo failed.",
            cancellationToken);

    private async Task<ApplicationResult<WorkspaceOperationResultDto>> ExecuteWorkspaceOperationAsync(
        Func<CancellationToken, Task<RuntimeWorkspaceOperationResult>> operation,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await operation(cancellationToken).ConfigureAwait(false);
            return ApplicationResult<WorkspaceOperationResultDto>.Success(MapOperation(result));
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException ex)
        {
            _logger?.LogWarning(ex, "Whiteboard document data was invalid.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.DocumentInvalid);
        }
        catch (LegacyBoardPageNotFoundException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard page was not found.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.PageNotFound);
        }
        catch (LegacyBoardRuntimeUnavailableException ex)
        {
            _logger?.LogDebug(ex, "Whiteboard product runtime is unavailable.");
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.RuntimeUnavailable);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, errorMessage);
            return ApplicationResult<WorkspaceOperationResultDto>.Failure(
                ProductErrorCode.InternalFailure);
        }
    }

    private static WorkspaceOperationResultDto MapOperation(
        RuntimeWorkspaceOperationResult result) =>
        new(result.ContentChanged, MapWorkspace(result.Workspace), result.ContentStamp);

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

/// <summary>将产品 facade 和其私有 legacy runtime 注册到 Client 应用容器。</summary>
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
