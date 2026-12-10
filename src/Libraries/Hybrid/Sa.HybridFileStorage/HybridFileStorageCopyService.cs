using Sa.HybridFileStorage.Domain;
using System.Diagnostics.CodeAnalysis;

namespace Sa.HybridFileStorage;

/// <summary>
/// Single-file copy operations behind <see cref="HybridFileStorageExtensions"/>.
/// </summary>
/// <remarks>
/// Split from the public extension facade so the copy rules (metadata lookup, same-scope guard,
/// streaming through the hybrid download callback) live apart from the batch scheduler.
/// </remarks>
internal static class HybridFileStorageCopyService
{
    public static Task<StorageResult> CopyFromFileAsync(
        IHybridFileStorage storage,
        string filePath,
        string basket,
        UploadFileInput input,
        int bufferSize,
        CancellationToken ct)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task. Opening the file
        // stays in the core: its IOException surfaces through the task exactly as before.
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(input);

        return CopyFromFileCoreAsync(storage, filePath, basket, input, bufferSize, ct);
    }

    private static async Task<StorageResult> CopyFromFileCoreAsync(
        IHybridFileStorage storage,
        string filePath,
        string basket,
        UploadFileInput input,
        int bufferSize,
        CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = bufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });

        return await storage.UploadAsync(
            basket: basket,
            input: input,
            fileStream: fs,
            cancellationToken: ct)
            .ConfigureAwait(false);
    }

    public static Task<StorageResult> CopyToBasketAsync(
        IHybridFileStorage storage,
        string fileId,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        CancellationToken ct)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(basket);

        return CopyToBasketCoreAsync(storage, fileId, basket, configure, ct);
    }

    private static async Task<StorageResult> CopyToBasketCoreAsync(
        IHybridFileStorage storage,
        string fileId,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        CancellationToken ct)
    {
        var metadata = await storage.GetMetadataAsync(fileId, ct)
            .ConfigureAwait(false);

        if (metadata is null)
        {
            ThrowSourceFileNotFound(fileId);
        }

        UploadFileInput uploadInput = configure?.Invoke(metadata) ?? new UploadFileInput
        {
            TenantId = metadata.TenantId,
            FileName = metadata.FileName
        };

        if (uploadInput.TenantId == metadata.TenantId
            && string.Equals(metadata.Basket, basket, StringComparison.Ordinal)
            && string.Equals(metadata.FileName, uploadInput.FileName, StringComparison.Ordinal))
        {
            ThrowFileAlreadyInTargetScope();
        }

        StorageResult? result = null;
        bool downloaded = await storage.DownloadAsync(
            fileId,
            async (sourceStream, downloadCt) =>
            {
                result = await storage.UploadAsync(
                    basket,
                    uploadInput,
                    sourceStream,
                    downloadCt)
                    .ConfigureAwait(false);
            },
            ct)
            .ConfigureAwait(false);

        if (!downloaded)
        {
            ThrowSourceFileNotFound(fileId);
        }

        // A provider that reports success without ever streaming is broken, but the answer is a
        // contract violation at that point — not a null result from a non-nullable method.
        if (result is null)
        {
            ThrowStorageDidNotStream(fileId);
        }

        return result;
    }

    [DoesNotReturn]
    private static void ThrowFileAlreadyInTargetScope() =>
        throw new InvalidOperationException("File already in target scope");

    [DoesNotReturn]
    private static void ThrowStorageDidNotStream(string fileId) =>
        throw new InvalidOperationException(
            $"The storage reported success for '{fileId}' without streaming the file.");

    [DoesNotReturn]
    private static void ThrowSourceFileNotFound(string fileId) =>
        throw new FileNotFoundException($"Source file not found: {fileId}");
}
