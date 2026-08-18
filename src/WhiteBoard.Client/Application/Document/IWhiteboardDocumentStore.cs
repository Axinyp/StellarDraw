using WhiteBoard.Client.Application.Contracts;

namespace WhiteBoard.Client.Application.Document;

internal interface IWhiteboardDocumentStore
{
    Task<ApplicationResult<byte[]>> ReadAsync(
        string path,
        CancellationToken cancellationToken = default);

    Task<ApplicationResult<bool>> WriteAtomicAsync(
        string path,
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default);
}
