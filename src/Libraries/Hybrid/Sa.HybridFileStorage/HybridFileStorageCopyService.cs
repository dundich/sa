using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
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
        IFileWriter storage,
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

        if (storage is HybridFileStorage hybrid) input = hybrid.Bind(input, basket);
        return CopyFromFileCoreAsync(storage, filePath, basket, input, bufferSize, ct);
    }

    private static async Task<StorageResult> CopyFromFileCoreAsync(
        IFileWriter storage,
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
        FileId fileId,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        IProgress<int>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(basket);

        if (storage is HybridFileStorage { Access: { } access } scoped)
        {
            return access.RunAsync(scoped.Action("copy"), fileId.TenantId, StoragePermissions.Read, fileId.Basket, fileId.FileName,
                token => CopyToBasketCoreAsync(scoped.Nested, fileId, basket, configure, progress, token), ct);
        }
        return CopyToBasketCoreAsync(storage, fileId, basket, configure, progress, ct);
    }

    private static async Task<StorageResult> CopyToBasketCoreAsync(
        IHybridFileStorage storage,
        FileId fileId,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        IProgress<int>? progress, CancellationToken ct)
    {
        var metadata = await storage.TryGetInfoAsync(fileId, ct)
            .ConfigureAwait(false);

        if (metadata is null)
        {
            ThrowSourceFileNotFound(fileId);
        }

        UploadFileInput uploadInput = configure?.Invoke(metadata) ?? new UploadFileInput
        {
            TenantId = metadata.TenantId,
            FileName = metadata.FileName,
            ContentType = metadata.ContentType
        };

        if (storage is HybridFileStorage hybrid) uploadInput = hybrid.Bind(uploadInput, basket);

        CheckDestination(metadata, uploadInput, basket);
        progress?.Report(0);
        if (await NativeAsync(storage, fileId, basket, uploadInput, metadata, progress, ct).ConfigureAwait(false) is { } native)
            return native;
        int last = 0;
        void Report(long bytes)
        {
            if (metadata.Length is not > 0) return;
            int percent = (int)Math.Min(99, bytes * 100d / metadata.Length.Value);
            if (percent <= last) return;
            last = percent;
            progress!.Report(percent);
        }

        StorageResult? result = null;
        bool downloaded = await storage.TryDownloadAsync(
            fileId,
            async (sourceStream, downloadCt) =>
            {
                using var observed = progress is null ? null : new CountingStream(sourceStream, progress: Report);
                result = await storage.UploadAsync(
                    basket,
                    uploadInput,
                    observed ?? sourceStream,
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

    private static void CheckDestination(FileMetadata metadata, UploadFileInput uploadInput, string basket)
    {
        if (uploadInput.TenantId == metadata.TenantId
            && string.Equals(metadata.Basket, basket, StringComparison.Ordinal)
            && string.Equals(metadata.FileName, uploadInput.FileName, StringComparison.Ordinal))
        {
            ThrowFileAlreadyInTargetScope();
        }
    }

    private static async Task<StorageResult?> NativeAsync(IHybridFileStorage storage, FileId fileId, string basket,
        UploadFileInput uploadInput, FileMetadata metadata, IProgress<int>? progress, CancellationToken ct)
    {
        if (uploadInput.RequiresAttributes || uploadInput.ContentType != metadata.ContentType) return null;
        if (storage is HybridFileStorage { Access: not null } scoped && uploadInput.Mode != FileWriteMode.CreateUnique
            && scoped.AccessRoute(scoped.UniqueSource(fileId), basket, move: false) is { } route)
        {
            return await route.ExecuteAsync(fileId, uploadInput, metadata, AccessTransfer.Percent(progress, metadata.Length), ct).ConfigureAwait(false);
        }
        if (progress == null && storage is HybridFileStorage { Direct: true } direct && uploadInput.Mode == FileWriteMode.Overwrite
            && direct.UniqueSource(fileId) is INativeTransfer native
            && direct.Providers(basket, uploadInput.TenantId) is [{ IsReadOnly: false } destination])
        {
            uploadInput.Validate();
            ct.ThrowIfCancellationRequested();
            return await native.TryTransferAsync(fileId, destination, uploadInput, metadata, false, ct).ConfigureAwait(false);
        }
        return null;
    }

    [DoesNotReturn]
    private static void ThrowFileAlreadyInTargetScope() =>
        throw new InvalidOperationException("File already in target scope");

    [DoesNotReturn]
    private static void ThrowStorageDidNotStream(FileId fileId) =>
        throw new InvalidOperationException(
            $"The storage reported success for '{fileId}' without streaming the file.");

    [DoesNotReturn]
    private static void ThrowSourceFileNotFound(FileId fileId) =>
        throw new FileNotFoundException($"Source file not found: {fileId}");
}
