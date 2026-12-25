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
        if (storage is HybridFileStorage hybrid) hybrid.Access?.EnsureActive();
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentNullException.ThrowIfNull(basket);

        return RunAsync((storage as HybridFileStorage)?.Access, fileIds, (id, ct) => storage.CopyToBasketAsync(id, basket, configure, ct), options, cancellationToken);
    }

    internal static Task<BatchResult<StorageResult>> RunAsync(AccessSession? access, IEnumerable<FileId> fileIds,
        Func<FileId, CancellationToken, Task<StorageResult>> transfer, BatchOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        var opts = options ?? new BatchOptions();
        opts.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var files = fileIds as IReadOnlyList<FileId> ?? [.. fileIds];
        return access is null ? RunCoreAsync(files, transfer, opts, cancellationToken)
            : access.WithCancellationAsync(token => RunCoreAsync(files, transfer, opts, token), cancellationToken);
    }

    private static async Task<BatchResult<StorageResult>> RunCoreAsync(
        IReadOnlyList<FileId> fileList, Func<FileId, CancellationToken, Task<StorageResult>> transfer,
        BatchOptions opts, CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var succeeded = new List<StorageResult>(fileList.Count);
        var failed = new List<BatchError>();
        var progress = opts.Progress;
        Lock gate = new();
        int failedCount = 0;
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = opts.MaxDegreeOfParallelism
        };

        await Parallel.ForEachAsync(fileList.Select((id, index) => (id, index))
            .TakeWhile(_ => opts.ContinueOnError || Volatile.Read(ref failedCount) == 0), parallelOptions, async (item, ct) =>
        {
            if (!opts.ContinueOnError && Volatile.Read(ref failedCount) > 0) return;

            StorageResult? result = null;
            Exception? error = null;
            try
            {
                using var timeout = opts.OperationTimeout > TimeSpan.Zero
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : null;
                timeout?.CancelAfter(opts.OperationTimeout);
                result = await transfer(item.id, timeout?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                error = ex;
                Interlocked.Increment(ref failedCount);
            }

            // Serialize publication as well as counting so parallel workers cannot report 100 before 90.
            lock (gate)
            {
                if (error is null) succeeded.Add(result ?? throw new IOException("Copy returned no result."));
                else failed.Add(new BatchError(item.id, error, item.index));
                progress?.Report(new BatchOperationProgress(fileList.Count, succeeded.Count + failed.Count,
                    succeeded.Count, failed.Count, item.id, error));
            }
        }).ConfigureAwait(false);

        return new BatchResult<StorageResult>
        {
            Succeeded = succeeded.AsReadOnly(),
            Failed = failed.AsReadOnly(),
            Summary = new(fileList.Count, succeeded.Count + failed.Count, succeeded.Count, failed.Count,
                fileList.Count - succeeded.Count - failed.Count, 0, watch.Elapsed)
        };
    }
}
