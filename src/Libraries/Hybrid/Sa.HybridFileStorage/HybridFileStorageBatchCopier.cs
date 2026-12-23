using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>
/// Parallel copy scheduler behind <see cref="HybridFileStorageExtensions.CopyToScopeBatchAsync"/>.
/// </summary>
/// <remarks>
/// Split from the public extension facade so batching (parallelism, per-item timeout, progress,
/// error isolation) stays independent of the single-copy methods.
/// </remarks>
internal static class HybridFileStorageBatchCopier
{
    public static Task<BatchResult<StorageResult>> CopyToScopeBatchAsync(
        IFileCopier storage,
        IEnumerable<FileId> fileIds,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        BatchOptions? options,
        CancellationToken cancellationToken)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentNullException.ThrowIfNull(basket);

        var opts = options ?? new BatchOptions();
        opts.Validate();

        var fileList = fileIds as IList<FileId> ?? [.. fileIds];

        if (fileList.Count == 0)
        {
            return Task.FromResult(new BatchResult<StorageResult>
            {
                Succeeded = [],
                Failed = []
            });
        }

        return CopyToScopeBatchCoreAsync(storage, fileList, basket, configure, opts, cancellationToken);
    }

    private static async Task<BatchResult<StorageResult>> CopyToScopeBatchCoreAsync(
        IFileCopier storage,
        IList<FileId> fileList,
        string basket,
        Func<FileMetadata, UploadFileInput>? configure,
        BatchOptions opts,
        CancellationToken cancellationToken)
    {
        var succeeded = new List<StorageResult>(fileList.Count);
        var failed = new List<BatchError>();
        var progress = opts.Progress;
        int completed = 0;

        // Объект для синхронизации доступа к общим коллекциям и счетчикам
        Lock lockObj = new();

        async Task<StorageResult?> ProcessFileAsync(FileId fileId, int index, CancellationToken ct)
        {
            try
            {
                // Используем ct от делегата, а не внешний cancellationToken
                using var cts = opts.OperationTimeout > TimeSpan.Zero
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : null;

                cts?.CancelAfter(opts.OperationTimeout);

                var operationCt = cts?.Token ?? ct;

                return await storage.CopyToBasketAsync(
                    fileId,
                    basket,
                    configure,
                    ct: operationCt)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                // Capture every value used for the report inside the lock: reading the shared
                // lists (or indexing them) outside it races with the concurrent appends of the
                // other items, and a List<T> resize makes that read formally unsafe.
                BatchOperationProgress snapshot;
                lock (lockObj)
                {
                    var error = new BatchError(fileId, ex, index);
                    failed.Add(error);
                    completed++;
                    snapshot = new BatchOperationProgress(
                        fileList.Count,
                        completed,
                        succeeded.Count,
                        failed.Count,
                        error.FileId,
                        error.Exception);
                }

                // Progress.Report outside lock to avoid blocking other threads during user callback
                progress?.Report(snapshot);

                return null;
            }
        }

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = opts.MaxDegreeOfParallelism
        };

        await Parallel.ForEachAsync(
            fileList.Select((id, idx) => (id, idx)),
            parallelOptions,
            async (item, ct) =>
            {
                var (fileId, index) = item;

                bool hasFailed;
                lock (lockObj)
                {
                    hasFailed = failed.Count > 0;
                }

                if (!opts.ContinueOnError && hasFailed)
                {
                    return;
                }

                var result = await ProcessFileAsync(fileId, index, ct)
                    .ConfigureAwait(false);

                if (result is not null)
                {
                    BatchOperationProgress progressSnapshot;
                    lock (lockObj)
                    {
                        succeeded.Add(result);
                        completed++;
                        progressSnapshot = new BatchOperationProgress(
                            fileList.Count,
                            completed,
                            succeeded.Count,
                            failed.Count,
                            fileId);
                    }

                    // Report outside lock to avoid blocking other threads during user callback
                    progress?.Report(progressSnapshot);
                }
            }).ConfigureAwait(false);

        return new BatchResult<StorageResult>
        {
            Succeeded = succeeded.AsReadOnly(),
            Failed = failed.AsReadOnly()
        };
    }
}
