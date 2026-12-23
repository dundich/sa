using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Interceptors;

namespace Sa.HybridFileStorage;


internal sealed class HybridFileStorage(
    HybridFileStorageContainer container,
    InterceptorContainer interceptors) : IHybridFileStorage
{

    public IEnumerable<IFileStorage> Storages => container.Storages;

    private static void EnsureWritable(IReadOnlyList<IFileStorage> chain)
    {
        // The chain, not the raw registry: a type excluded by the basket's order does not
        // participate, so a basket whose chain is empty has no available storage at all —
        // even when excluded storages are registered for it.
        if (chain.Count == 0)
        {
            throw new HybridFileStorageNoAvailableException();
        }

        foreach (var storage in chain)
        {
            if (!storage.IsReadOnly)
            {
                return;
            }
        }

        throw new HybridFileStorageWritableException();
    }

    public Task<StorageResult> UploadAsync(
        string basket,
        UploadFileInput input,
        Stream fileStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(fileStream);

        // One snapshot for the writability check and for the operation itself.
        IReadOnlyList<IFileStorage> chain = container.GetBasket(basket);
        EnsureWritable(chain);

        return UploadCoreAsync(chain, input.Prepare(), fileStream, cancellationToken);
    }

    public Task<StorageResult> UploadFromFactoryAsync(string basket, UploadFileInput input,
        Func<CancellationToken, ValueTask<Stream>> openStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(openStream);
        var chain = container.GetBasket(basket);
        EnsureWritable(chain);
        return UploadFromFactoryCoreAsync(chain, input.Prepare(), openStream, cancellationToken);
    }

    private async Task<StorageResult> UploadFromFactoryCoreAsync(IReadOnlyList<IFileStorage> chain,
        UploadFileInput input, Func<CancellationToken, ValueTask<Stream>> openStream, CancellationToken ct)
    {
        List<Exception> errors = [];
        foreach (var storage in chain)
        {
            ct.ThrowIfCancellationRequested();
            if (storage.IsReadOnly) continue;

            // Both opening and disposal belong to the source. A disposal failure after a
            // successful write must never replay that write in another provider.
            await using var source = await openStream(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The stream factory returned null.");
            StorageResult result;
            try
            {
                if (!await interceptors.ExecuteBeforeUploadAsync(storage, input, source, ct).ConfigureAwait(false))
                    continue;

                EnsureMode(storage, input);
                result = await storage.UploadAsync(input, source, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await interceptors.ExecuteOnUploadErrorAsync(storage, error, ct).ConfigureAwait(false);
                if (!input.CanFailOver(error)) throw;
                errors.Add(error);
                continue;
            }

            await interceptors.ExecuteAfterUploadAsync(storage, result, ct).ConfigureAwait(false);
            return result;
        }

        if (errors.Count != 0) throw new HybridFileStorageAggregateException(errors);
        throw new HybridFileStorageNoAvailableException();
    }

    private static void EnsureMode(IFileStorage storage, UploadFileInput input)
    {
        if (input.Mode == FileWriteMode.CreateNew && !storage.SupportsCreateNew)
            throw new NotSupportedException("The selected storage does not support atomic creation.");
    }

    private async Task<StorageResult> UploadCoreAsync(
        IReadOnlyList<IFileStorage> chain,
        UploadFileInput input,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        // Failover reuses the caller's stream. A seekable stream is rewound to the position the
        // upload started at before the next storage; a non-seekable one cannot be replayed, so a
        // storage that already started reading ends the chain instead of letting the next storage
        // store a truncated file. A candidate the interceptor vetoed never reads the stream and
        // therefore does not set `consumed`.
        long startPosition = fileStream.CanSeek ? fileStream.Position : 0;
        bool consumed = false;

        return await ExecuteStorageOperationAsync(
            chain.Where(static c => !c.IsReadOnly),
            async (storage, ct) =>
            {
                if (consumed)
                {
                    if (!fileStream.CanSeek)
                        return false;

                    fileStream.Position = startPosition;
                }

                return await interceptors.ExecuteBeforeUploadAsync(storage, input, fileStream, ct).ConfigureAwait(false);
            },
            async (storage, ct) =>
            {
                EnsureMode(storage, input);
                consumed = true;
                return await storage.UploadAsync(input, fileStream, ct).ConfigureAwait(false);
            },
            async (storage, result, ct) => await interceptors.ExecuteAfterUploadAsync(storage, result, ct).ConfigureAwait(false),
            async (storage, e, ct) => await interceptors.ExecuteOnUploadErrorAsync(storage, e, ct).ConfigureAwait(false),
            // A non-throwing upload result is definitive: the chain stops at the first storage
            // that accepted the file (upload-first-wins).
            new StorageMissPolicy<StorageResult>(
                static _ => false,
                static () => throw new HybridFileStorageNoAvailableException(),
                input.CanFailOver),
            cancellationToken
        ).ConfigureAwait(false);
    }

    public Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(loadStream);

        return DownloadCoreAsync(fileId, loadStream, cancellationToken);
    }

    private async Task<bool> DownloadCoreAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        bool started = false;

        Task ConsumeAsync(Stream stream, CancellationToken ct)
        {
            if (started)
                throw new InvalidOperationException("The download consumer has already been called.");

            started = true;
            return loadStream(stream, ct);
        }

        return await ExecuteStorageOperationAsync(
            ReadCandidates(fileId),
            async (storage, ct) => await interceptors.ExecuteBeforeDownloadAsync(storage, fileId, ConsumeAsync, ct).ConfigureAwait(false),
            async (storage, ct) => await storage.DownloadAsync(fileId, ConsumeAsync, ct).ConfigureAwait(false),
            async (storage, result, ct) => await interceptors.ExecuteAfterDownloadAsync(storage, fileId, result, ct).ConfigureAwait(false),
            async (storage, e, ct) => await interceptors.ExecuteOnDownloadErrorAsync(storage, fileId, e, ct).ConfigureAwait(false),
            // `false` means "this storage has no such file" — the probing continues.
            new StorageMissPolicy<bool>(
                static result => !result,
                static () => throw new HybridFileStorageNoAvailableException(),
                _ => !started),
            cancellationToken
        ).ConfigureAwait(false);
    }

    public Task<bool> DeleteAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);

        // Materialised once: the writability check and the operation must see the same chain.
        IReadOnlyList<IFileStorage> candidates = [.. ReadCandidates(fileId)];

        // A delete is a write. When every storage that recognizes the ID is read-only, the request
        // is the same mistake an upload against read-only storages is, and it gets the same
        // exception — "no storage available" would blame a missing registration instead.
        // (Zero candidates keeps the historical HybridFileStorageNoAvailableException below.)
        if (candidates.Count > 0 && candidates.All(static c => c.IsReadOnly))
        {
            throw new HybridFileStorageWritableException();
        }

        return DeleteCoreAsync(candidates, fileId, cancellationToken);
    }

    private async Task<bool> DeleteCoreAsync(
        IReadOnlyList<IFileStorage> candidates,
        string fileId,
        CancellationToken cancellationToken)
    {
        return await ExecuteStorageOperationAsync(
            candidates.Where(static c => !c.IsReadOnly),
            async (storage, ct) => await interceptors.ExecuteBeforeDeleteAsync(storage, fileId, ct).ConfigureAwait(false),
            async (storage, ct) => await storage.DeleteAsync(fileId, ct).ConfigureAwait(false),
            async (storage, result, ct) => await interceptors.ExecuteAfterDeleteAsync(storage, fileId, result, ct).ConfigureAwait(false),
            async (storage, e, ct) => await interceptors.ExecuteOnDeleteErrorAsync(storage, fileId, e, ct).ConfigureAwait(false),
            new StorageMissPolicy<bool>(
                static result => !result,
                static () => throw new HybridFileStorageNoAvailableException()),
            cancellationToken
        ).ConfigureAwait(false);
    }

    public Task<FileMetadata?> GetMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);

        return GetMetadataCoreAsync(fileId, cancellationToken);
    }

    private async Task<FileMetadata?> GetMetadataCoreAsync(
        string fileId,
        CancellationToken cancellationToken)
    {
        // The same probing as download: `null` means "not here" and the chain keeps going
        // inside the storage type. A lookup has no availability requirement, so zero candidates
        // is a plain `null` rather than an exception.
        return await ExecuteStorageOperationAsync(
            ReadCandidates(fileId),
            static (_, _) => Task.FromResult(true),
            (storage, ct) => storage.GetMetadataAsync(fileId, ct),
            static (_, _, _) => Task.CompletedTask,
            static (_, _, _) => Task.CompletedTask,
            new StorageMissPolicy<FileMetadata?>(
                static metadata => metadata is null,
                static () => (FileMetadata?)null),
            cancellationToken
        ).ConfigureAwait(false);
    }


    /// <summary>
    /// Candidates for a read operation: every storage that recognizes the file ID (the file ID
    /// scheme is what ties a read to a storage type), ordered by the effective type order of the
    /// file's basket — the basket parsed out of the file ID, or the global order when the file ID
    /// does not parse. An order that exists but does not list the recognizing type leaves no
    /// candidates: an excluded type is never probed.
    /// </summary>
    private IEnumerable<IFileStorage> ReadCandidates(string fileId)
    {
        // Only the basket is read here, and it is the first path segment in both layouts, so the
        // heuristic ("a numeric second segment is a timestamp") cannot mislead this call.
        string? basket = FileIdParser.TryParse(fileId, out var parsedBasket, out _, out _, out _)
            ? parsedBasket
            : null;

        return container.OrderCandidates(
            basket,
            container.Storages.Where(c => c.CanProcess(fileId)));
    }

    /// <summary>
    /// Runs an operation over the chain until it produces a definitive answer.
    /// </summary>
    /// <remarks>
    /// An interceptor veto (<paramref name="beforeOperation"/> returning <c>false</c>) skips the
    /// storage without voting. A not-found answer (<see cref="StorageMissPolicy{T}.IsNotFound"/>)
    /// does not end the operation: the probing continues with the next storage of the same
    /// <see cref="IFileStorage.StorageType"/>, and the first storage of a different type ends it —
    /// the not-found answer is then returned as is, without an exception. An exception is failover
    /// fuel: the next storage is tried whatever its type, and the error is handed to
    /// <paramref name="onError"/>; if no storage produced an answer at all, the collected errors
    /// are thrown as <see cref="HybridFileStorageAggregateException"/>. Caller cancellation is the
    /// one exception that is not fuel: it is rethrown as-is, because the remaining storages would
    /// only repeat it. No candidates and no errors reach
    /// <see cref="StorageMissPolicy{T}.OnUnavailable"/>: the operations throw
    /// <see cref="HybridFileStorageNoAvailableException"/>, the lookup returns its not-found value.
    /// </remarks>
    private static async Task<T> ExecuteStorageOperationAsync<T>(
        IEnumerable<IFileStorage> storages,
        Func<IFileStorage, CancellationToken, Task<bool>> beforeOperation,
        Func<IFileStorage, CancellationToken, Task<T>> operation,
        Func<IFileStorage, T, CancellationToken, Task> afterOperation,
        Func<IFileStorage, Exception, CancellationToken, Task> onError,
        StorageMissPolicy<T> missPolicy,
        CancellationToken cancellationToken)
    {
        var exceptions = new List<Exception>();
        string? missedType = null;
        T notFound = default!;

        foreach (var storage in storages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A "not found" from type T keeps the probing inside type T: the first storage of a
            // different type ends the chain, and the accumulated answer is then final.
            if (missedType is not null &&
                !string.Equals(storage.StorageType, missedType, StringComparison.Ordinal))
            {
                break;
            }

            T result;

            try
            {
                if (!await beforeOperation(storage, cancellationToken).ConfigureAwait(false)) continue;

                result = await operation(storage, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A cancelled caller is not a provider error. Failing over would only repeat the
                // cancellation against every remaining storage and wrap it in an aggregate
                // exception, which no `catch (OperationCanceledException)` at the call site sees.
                throw;
            }
            catch (Exception e) when (missPolicy.CanFailOver?.Invoke(e) != false)
            {
                await onError(storage, e, cancellationToken).ConfigureAwait(false);
                exceptions.Add(e);
                continue;
            }

            // The storage operation has completed successfully. An after-interceptor failure is
            // not a storage failure: retrying in another provider could repeat a committed upload
            // or invoke a download consumer more than once.
            await afterOperation(storage, result, cancellationToken).ConfigureAwait(false);

            if (!missPolicy.IsNotFound(result))
            {
                return result;
            }

            missedType ??= storage.StorageType;
            notFound = result;
        }

        // A definitive "not found" beats the errors collected on the way: at least one storage
        // answered, and its answer is "the file is not there".
        if (missedType is not null)
        {
            return notFound;
        }

        if (exceptions.Count > 0)
        {
            throw new HybridFileStorageAggregateException(exceptions);
        }

        return missPolicy.OnUnavailable();
    }

    /// <summary>
    /// How an operation reads an answer from a storage: whether that answer means "not here"
    /// (the chain keeps probing inside the same storage type), and what to return when no storage
    /// answered at all. Bundled so the failover loop stays within the parameter budget.
    /// </summary>
    /// <param name="IsNotFound">Classifies one storage answer as "this storage does not have it".</param>
    /// <param name="OnUnavailable">Produces the result when the chain is exhausted without an answer.</param>
    /// <param name="CanFailOver">Whether this failure permits another attempt.</param>
    private readonly record struct StorageMissPolicy<T>(
        Func<T, bool> IsNotFound,
        Func<T> OnUnavailable,
        Func<Exception, bool>? CanFailOver = null);
}
