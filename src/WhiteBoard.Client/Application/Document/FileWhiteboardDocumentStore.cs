using System.IO;
using WhiteBoard.Client.Application.Contracts;

namespace WhiteBoard.Client.Application.Document;

internal sealed class FileWhiteboardDocumentStore : IWhiteboardDocumentStore
{
    public async Task<ApplicationResult<byte[]>> ReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizePath(path, out var fullPath))
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.StorageFailure);

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length is <= 0 or > ProductDocumentLimits.MaxPackageBytes)
                return ApplicationResult<byte[]>.Failure(ProductErrorCode.DocumentInvalid);

            await using var input = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var output = new MemoryStream((int)Math.Min(
                input.Length,
                ProductDocumentLimits.MaxPackageBytes));
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (output.Length > ProductDocumentLimits.MaxPackageBytes - read)
                    return ApplicationResult<byte[]>.Failure(ProductErrorCode.DocumentInvalid);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
            }

            return ApplicationResult<byte[]>.Success(output.ToArray());
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (InvalidDataException)
        {
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.DocumentInvalid);
        }
        catch (IOException)
        {
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.StorageFailure);
        }
        catch (UnauthorizedAccessException)
        {
            return ApplicationResult<byte[]>.Failure(ProductErrorCode.StorageFailure);
        }
    }

    public async Task<ApplicationResult<bool>> WriteAtomicAsync(
        string path,
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizePath(path, out var fullPath) ||
            package.Length is 0 or > ProductDocumentLimits.MaxPackageBytes)
            return ApplicationResult<bool>.Failure(
                package.Length is 0 or > ProductDocumentLimits.MaxPackageBytes
                    ? ProductErrorCode.DocumentInvalid
                    : ProductErrorCode.StorageFailure);

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
            return ApplicationResult<bool>.Failure(ProductErrorCode.StorageFailure);

        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(package, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
            return ApplicationResult<bool>.Success(true);
        }
        catch (OperationCanceledException)
        {
            return ApplicationResult<bool>.Failure(ProductErrorCode.OperationCancelled);
        }
        catch (IOException)
        {
            return ApplicationResult<bool>.Failure(ProductErrorCode.StorageFailure);
        }
        catch (UnauthorizedAccessException)
        {
            return ApplicationResult<bool>.Failure(ProductErrorCode.StorageFailure);
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static bool TryNormalizePath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            fullPath = Path.GetFullPath(path);
            return !Directory.Exists(fullPath);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
