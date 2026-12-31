using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;

namespace Sa.HybridFileStorage;


internal partial class HybridFileStorage(HybridRuntime runtime, TenantPolicy? policy = null, AccessSession? access = null, bool nested = false) : IHybridFileStorage
{
    // Only internal steps of a charged operation may reuse its operation slot.
    private readonly HybridFileStorage? _nested = access != null && !nested ? new(runtime, policy, access, true) : null;
    internal HybridFileStorage Nested => _nested ?? this;
    internal (string Name, bool Charge) Action(string name) => (name, _nested != null);
    internal AccessSession? Access { get; } = access;
    internal PageCursors Cursors { get; } = new(access, runtime.Cursors ?? new());

    public IEnumerable<IFileStorage> Storages
    {
        get
        {
            Access?.EnsureActive();
            if (runtime.Restricted)
            {
                Access?.Record("providers", StorageAuditOutcome.Denied);
                throw new UnauthorizedAccessException("Raw providers are unavailable in protected storage.");
            }
            return runtime.Container.Storages;
        }
    }

    internal void CheckBasket(int tenantId, string basket) => runtime.Gate?.Check(tenantId, basket);

    internal void CheckTenant(int tenantId)
    {
        policy?.Check(tenantId);
        Access?.Demand(tenantId, StoragePermissions.None, "tenant");
    }

    internal FileBasket Scope(FilePath address) => new(this, runtime.Container.BasketName(address), address.TenantId);

    internal IReadOnlyList<IFileStorage> Providers(string basket, int tenantId)
    {
        CheckTenant(tenantId);
        CheckBasket(tenantId, basket);
        return runtime.Container.GetBasket(basket);
    }

    internal IEnumerable<IFileStorage> MoveCandidates(FileId id)
    {
        CheckKey(id);
        Access?.Demand(id.TenantId, StoragePermissions.Read | StoragePermissions.Delete, "move", id.Basket, id.FileName);
        return runtime.Container.Storages;
    }

    private void CheckKey(FileId id)
    {
        policy?.Check(id);
        CheckBasket(id.TenantId, id.Basket);
        if (Access is null) return;
        Access.EnsureActive();
        TenantPolicy.ValidateKey(id);
        var format = id.Timestamp.HasValue ? FileIdFormat.WithTimestamp : FileIdFormat.WithoutTimestamp;
        foreach (var provider in ReadCandidates(id))
        {
            if (provider.IdFormat == format) continue;
            Access.Record("key", StorageAuditOutcome.Denied, id.TenantId, basket: id.Basket, path: id.FileName);
            throw new UnauthorizedAccessException("File ID layout does not match the provider.");
        }
    }

    internal UploadFileInput Bind(UploadFileInput input, string basket)
    {
        if (Access is null)
        {
            var bound = policy?.Bind(input) ?? input;
            CheckBasket(bound.TenantId, basket);
            return bound;
        }
        int tenant = input.HasTenantId ? input.TenantId : Access.DefaultTenant;
        CheckBasket(tenant, basket);
        string name = FileBasket.Normalize(input.FileName);
        var grant = Access.Demand(tenant, StoragePermissions.Write, "upload", basket, name);
        var mode = grant.HasFlag(StoragePermissions.CreateOnly) ? FileWriteMode.CreateNew : input.Mode;
        if (input.Address.HasValue) return input with { Mode = mode };
        return input with { TenantId = tenant, FileName = name, Mode = mode };
    }

    private static bool Supports(IFileStorage storage, StorageCapabilities required)
        => (storage.Capabilities & required) == required;

    private IEnumerable<IFileStorage> WriteCandidates(string basket, UploadFileInput input)
    {
        var chain = runtime.Container.GetBasket(basket);
        if (chain.Count == 0) throw new HybridFileStorageNoAvailableException();
        if (!chain.Any(static s => !s.IsReadOnly && Supports(s, StorageCapabilities.Write)))
            throw new HybridFileStorageWritableException();

        if (input.RequiresAttributes && (chain.Count != 1 || chain[0] is not IVersionedStorage))
            throw new NotSupportedException("Explicit expiration, metadata and conditions require a single compatible provider.");
        if (Access != null && input.Mode == FileWriteMode.CreateNew && chain.Count != 1)
            throw new NotSupportedException("Atomic creation requires a single provider for this basket.");
        var required = input.Mode == FileWriteMode.CreateNew
            ? StorageCapabilities.Write | StorageCapabilities.CreateNew
            : StorageCapabilities.Write;
        var candidates = chain.Where(s => !s.IsReadOnly && Supports(s, required));
        if (!candidates.Any()) throw new NotSupportedException("No writable provider supports the requested write mode.");
        return candidates;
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
        input = Bind(input, basket);
        if (Access is not null)
        {
            return Access.RunAsync(Action("upload"), input.TenantId, StoragePermissions.Write, basket, input.FileName,
                token => UploadCoreAsync(WriteCandidates(basket, input), input.Prepare(), fileStream, token), cancellationToken);
        }
        return UploadCoreAsync(WriteCandidates(basket, input), input.Prepare(), fileStream, cancellationToken);
    }

    public Task<StorageResult> UploadFromFactoryAsync(string basket, UploadFileInput input,
        Func<CancellationToken, ValueTask<Stream>> openStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(basket);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(openStream);
        input = Bind(input, basket);
        if (Access is not null)
        {
            return Access.RunAsync(Action("upload"), input.TenantId, StoragePermissions.Write, basket, input.FileName,
                token => UploadFromFactoryCoreAsync(WriteCandidates(basket, input), input.Prepare(), openStream, token), cancellationToken);
        }
        return UploadFromFactoryCoreAsync(WriteCandidates(basket, input), input.Prepare(), openStream, cancellationToken);
    }

    private async Task<StorageResult> UploadFromFactoryCoreAsync(IEnumerable<IFileStorage> chain,
        UploadFileInput input, Func<CancellationToken, ValueTask<Stream>> openStream, CancellationToken ct)
    {
        List<Exception> errors = [];
        foreach (var storage in chain)
        {
            ct.ThrowIfCancellationRequested();

            // Both opening and disposal belong to the source. A disposal failure after a
            // successful write must never replay that write in another provider.
            await using var source = await openStream(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The stream factory returned null.");
            StorageResult result;
            try
            {
                if (!await runtime.Interceptors.ExecuteBeforeUploadAsync(storage, input, source, ct).ConfigureAwait(false))
                    continue;

                ct.ThrowIfCancellationRequested();
                using var attempt = HybridStorageTelemetry.Begin("upload", storage.StorageType, errors.Count != 0, ct);
                using var observed = HybridStorageTelemetry.CountBytes(source, "upload", storage.StorageType);
                result = await StoreAsync(storage, input, observed ?? source, ct).ConfigureAwait(false);
                attempt?.Complete(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await runtime.Interceptors.ExecuteOnUploadErrorAsync(storage, error, ct).ConfigureAwait(false);
                if (!CanRetry(input, error)) throw;
                errors.Add(error);
                continue;
            }

            await runtime.Interceptors.ExecuteAfterUploadAsync(storage, result, ct).ConfigureAwait(false);
            return result;
        }

        if (errors.Count != 0) throw new HybridFileStorageAggregateException(errors);
        throw new HybridFileStorageNoAvailableException();
    }

    private bool CanRetry(UploadFileInput input, Exception error)
        => !(error is UnauthorizedAccessException && Access != null) && input.CanFailOver(error);

    private Task<StorageResult> StoreAsync(IFileStorage storage, UploadFileInput input, Stream source, CancellationToken ct)
        => Access == null ? storage.UploadAsync(input, source, ct) : Access.Budget.StoreAsync(storage, input, source, ct);

    private async Task<StorageResult> UploadCoreAsync(
        IEnumerable<IFileStorage> chain,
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
            chain,
            async (storage, ct) =>
            {
                if (consumed)
                {
                    if (!fileStream.CanSeek)
                        return false;

                    fileStream.Position = startPosition;
                }

                return await runtime.Interceptors.ExecuteBeforeUploadAsync(storage, input, fileStream, ct).ConfigureAwait(false);
            },
            async (storage, ct) =>
            {
                consumed = true;
                using var observed = HybridStorageTelemetry.CountBytes(fileStream, "upload", storage.StorageType);
                return await StoreAsync(storage, input, observed ?? fileStream, ct).ConfigureAwait(false);
            },
            async (storage, result, ct) => await runtime.Interceptors.ExecuteAfterUploadAsync(storage, result, ct).ConfigureAwait(false),
            async (storage, e, ct) => await runtime.Interceptors.ExecuteOnUploadErrorAsync(storage, e, ct).ConfigureAwait(false),
            // A non-throwing upload result is definitive: the chain stops at the first storage
            // that accepted the file (upload-first-wins).
            new StorageMissPolicy<StorageResult>(
                "upload",
                static _ => false,
                static () => throw new HybridFileStorageNoAvailableException(),
                error => CanRetry(input, error)),
            cancellationToken
        ).ConfigureAwait(false);
    }

    public FileBasket GetBasket(string basket)
    {
        ArgumentNullException.ThrowIfNull(basket);
        if (basket.Length != 0) StorageNaming.ValidateBasket(basket, nameof(basket));
        return new(this, basket, policy?.TenantId ?? Access?.DefaultTenant ?? 0);
    }

    public Task<StorageResult> CopyAsync(FileId fileId, string basket, CancellationToken cancellationToken = default)
        => CopyToBasketAsync(fileId, basket, ct: cancellationToken);

    public Task<StorageResult> CopyToBasketAsync(FileId fileId, string basket, Func<FileMetadata, UploadFileInput>? configure = null, CancellationToken ct = default)
        => HybridFileStorageCopyService.CopyToBasketAsync(this, fileId, basket, configure, null, ct);

    public Task<FileMoveResult> MoveAsync(FileId fileId, string basket, CancellationToken cancellationToken = default)
        => FileOperations.MoveAsync(this, fileId, basket, null, null, cancellationToken);

    public Task DownloadAsync(FileId fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken = default)
        => DownloadRequiredAsync(fileId, null, loadStream, cancellationToken);

    internal async Task DownloadRequiredAsync(FileId fileId, FileLocator? locator,
        Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
    {
        if (!await DownloadWithLocatorAsync(fileId, locator, loadStream, false, cancellationToken).ConfigureAwait(false))
            throw Missing(fileId);
    }

    public async Task DeleteAsync(FileId fileId, CancellationToken cancellationToken = default)
    {
        if (!await TryDeleteAsync(fileId, cancellationToken).ConfigureAwait(false))
            throw Missing(fileId);
    }

    public Task<FileMetadata> GetInfoAsync(FileId fileId, CancellationToken cancellationToken = default)
        => GetRequiredInfoAsync(fileId, null, cancellationToken);

    internal async Task<FileMetadata> GetRequiredInfoAsync(FileId fileId, FileLocator? locator, CancellationToken ct)
        => await GetInfoWithLocatorAsync(fileId, locator, ct).ConfigureAwait(false) ?? throw Missing(fileId);

    public async Task<bool> ExistsAsync(FileId fileId, CancellationToken cancellationToken = default)
        => await TryGetInfoAsync(fileId, cancellationToken).ConfigureAwait(false) is { IsExpired: false };

    private static FileNotFoundException Missing(FileId id) => new("File not found.", id.ToString());

    public Task<bool> TryDownloadAsync(
        FileId fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken = default)
        => DownloadWithLocatorAsync(fileId, null, loadStream, true, cancellationToken);

    internal Task<bool> DownloadWithLocatorAsync(FileId fileId, FileLocator? locator,
        Func<Stream, CancellationToken, Task> loadStream, bool returnFalseOnExpiry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(loadStream);
        return DispatchDownloadAsync(fileId, locator, loadStream, null, returnFalseOnExpiry, cancellationToken);
    }

    private Task<bool> DownloadWithPolicyAsync(FileId fileId, FileLocator? locator,
        Func<Stream, CancellationToken, Task> loadStream, bool returnFalseOnExpiry, CancellationToken cancellationToken)
    {
        return Access is null ? DownloadCoreAsync(fileId, locator, loadStream, returnFalseOnExpiry, cancellationToken)
            : Access.RunAsync(Action("download"), fileId.TenantId, StoragePermissions.Read, fileId.Basket, fileId.FileName,
                token => DownloadCoreAsync(fileId, locator, loadStream, returnFalseOnExpiry, token), cancellationToken);
    }

    private async Task<bool> DownloadCoreAsync(
        FileId fileId, FileLocator? locator,
        Func<Stream, CancellationToken, Task> loadStream, bool returnFalseOnExpiry,
        CancellationToken cancellationToken)
    {
        var interceptors = runtime.Interceptors;
        bool started = false;

        string provider = fileId.StorageType;

        async Task ConsumeAsync(Stream stream, CancellationToken ct)
        {
            if (started)
                throw new InvalidOperationException("The download consumer has already been called.");

            ct.ThrowIfCancellationRequested();
            started = true;
            using var observed = HybridStorageTelemetry.CountBytes(stream, "download", provider);
            if (Access is null) await loadStream(observed ?? stream, ct).ConfigureAwait(false);
            else await Access.Budget.ConsumeAsync(fileId, observed ?? stream, loadStream, ct).ConfigureAwait(false);
        }

        FileExpiredException? confirmedExpiry = null;
        async Task<bool> ProbeAsync(IFileStorage storage, CancellationToken ct)
        {
            try
            {
                return locator is not null && storage is IFileLocatorSource source
                    ? await ProbeLocatedAsync(storage, source, locator, ct).ConfigureAwait(false)
                    : await DownloadProviderAsync(storage, fileId, ConsumeAsync, ct).ConfigureAwait(false);
            }
            catch (FileExpiredException error) when (!started)
            {
                // Only a provider can confirm expiration. Interceptor and consumer failures propagate.
                confirmedExpiry = error;
                throw;
            }
        }

        async Task<bool> ProbeLocatedAsync(IFileStorage storage, IFileLocatorSource source, FileLocator hint, CancellationToken ct)
        {
            bool found = await source.TryDownloadAsync(fileId, hint, ConsumeAsync, ct).ConfigureAwait(false);
            ValidateDelivery(found, started);
            if (found) return true;
            ct.ThrowIfCancellationRequested();
            return await DownloadProviderAsync(storage, fileId, ConsumeAsync, ct).ConfigureAwait(false);
        }

        try
        {
            return await ExecuteStorageOperationAsync(
                ReadCandidates(fileId).Where(static s => Supports(s, StorageCapabilities.Read)),
                async (storage, ct) =>
                {
                    provider = storage.StorageType;
                    return await interceptors.ExecuteBeforeDownloadAsync(storage, fileId, ConsumeAsync, ct).ConfigureAwait(false);
                },
                ProbeAsync,
                (storage, result, ct) => interceptors.ExecuteAfterDownloadAsync(storage, fileId, result, ct),
                (storage, e, ct) => interceptors.ExecuteOnDownloadErrorAsync(storage, fileId, e, ct),
                // `false` means "this storage has no such file" — the probing continues.
                new StorageMissPolicy<bool>(
                    "download",
                    static result => !result,
                    static () => throw new HybridFileStorageNoAvailableException(),
                    error => !started && error is not FileExpiredException),
                cancellationToken
            ).ConfigureAwait(false);
        }
        catch (FileExpiredException error) when (returnFalseOnExpiry && error == confirmedExpiry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static void ValidateDelivery(bool found, bool started)
    {
        if (found != started) throw new InvalidOperationException("Locator result does not match stream delivery.");
    }

    public Task<bool> TryDeleteAsync(
        FileId fileId,
        CancellationToken cancellationToken = default)
    {
        return DeleteVersionAsync(fileId, null, cancellationToken);
    }

    internal Task<bool> DeleteVersionAsync(FileId fileId, string? tag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        CheckKey(fileId);

        if (Access is not null)
        {
            return Access.RunAsync(Action("delete"), fileId.TenantId, StoragePermissions.Delete, fileId.Basket, fileId.FileName,
                token => DeleteCheckedAsync(fileId, tag, token), cancellationToken);
        }
        return DeleteCheckedAsync(fileId, tag, cancellationToken);
    }

    private Task<bool> DeleteCheckedAsync(FileId fileId, string? tag, CancellationToken cancellationToken)
    {
        // Materialised once: the writability check and the operation must see the same chain.
        IReadOnlyList<IFileStorage> candidates = [.. ReadCandidates(fileId)];

        // A delete is a write. When every storage that recognizes the ID is read-only, the request
        // is the same mistake an upload against read-only storages is, and it gets the same
        // exception — "no storage available" would blame a missing registration instead.
        // (Zero candidates keeps the historical HybridFileStorageNoAvailableException below.)
        if (candidates.Count > 0 && candidates.All(static c => c.IsReadOnly || !Supports(c, StorageCapabilities.Delete)))
        {
            throw new HybridFileStorageWritableException();
        }

        if (tag != null && candidates is not [IVersionedStorage])
            throw new NotSupportedException("Conditional deletion requires a single compatible provider.");
        return DeleteCoreAsync(candidates, fileId, tag, cancellationToken);
    }

    private async Task<bool> DeleteCoreAsync(
        IReadOnlyList<IFileStorage> candidates,
        FileId fileId,
        string? tag,
        CancellationToken cancellationToken)
    {
        return await ExecuteStorageOperationAsync(
            candidates.Where(static c => !c.IsReadOnly && Supports(c, StorageCapabilities.Delete)),
            async (storage, ct) => await runtime.Interceptors.ExecuteBeforeDeleteAsync(storage, fileId, ct).ConfigureAwait(false),
            (storage, ct) => tag == null ? DeleteProviderAsync(storage, fileId, ct)
                : ((IVersionedStorage)storage).DeleteVersionAsync(fileId, tag, ct),
            (storage, result, ct) => runtime.Interceptors.ExecuteAfterDeleteAsync(storage, fileId, result, ct),
            (storage, e, ct) => runtime.Interceptors.ExecuteOnDeleteErrorAsync(storage, fileId, e, ct),
            new StorageMissPolicy<bool>(
                "delete",
                static result => !result,
                static () => throw new HybridFileStorageNoAvailableException()),
            cancellationToken
        ).ConfigureAwait(false);
    }

    public Task<FileMetadata?> TryGetInfoAsync(
        FileId fileId,
        CancellationToken cancellationToken = default)
        => GetInfoWithLocatorAsync(fileId, null, cancellationToken);

    internal Task<FileMetadata?> GetInfoWithLocatorAsync(FileId fileId, FileLocator? locator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        CheckKey(fileId);

        return Access is null ? GetMetadataCoreAsync(fileId, locator, cancellationToken)
            : Access.RunAsync(Action("metadata"), fileId.TenantId, StoragePermissions.Read, fileId.Basket, fileId.FileName,
                token => GetMetadataCoreAsync(fileId, locator, token), cancellationToken);
    }

    private async Task<FileMetadata?> GetMetadataCoreAsync(
        FileId fileId, FileLocator? locator,
        CancellationToken cancellationToken)
    {
        async Task<FileMetadata?> ProbeAsync(IFileStorage storage, CancellationToken ct)
        {
            if (locator is not null && storage is IFileLocatorSource source)
            {
                var info = await source.TryGetMetadataAsync(fileId, locator, ct).ConfigureAwait(false);
                if (info != null) return info;
                ct.ThrowIfCancellationRequested();
            }
            return await MetadataAsync(storage, fileId, ct).ConfigureAwait(false);
        }

        // The same probing as download: `null` means "not here" and the chain keeps going
        // inside the storage type. No provider is a routing error, not a confirmed miss.
        var result = await ExecuteStorageOperationAsync(
            ReadCandidates(fileId).Where(static s => Supports(s, StorageCapabilities.Metadata)),
            static (_, _) => Task.FromResult(true),
            ProbeAsync,
            static (_, _, _) => Task.CompletedTask,
            static (_, _, _) => Task.CompletedTask,
            new StorageMissPolicy<FileMetadata?>(
                "metadata",
                static metadata => metadata is null,
                static () => throw new HybridFileStorageNoAvailableException()),
            cancellationToken
        ).ConfigureAwait(false);
        return result?.Length > Access?.FileLimit(fileId) ? null : result;
    }

    private IEnumerable<IFileStorage> ReadCandidates(FileId id)
        => id.Address.HasValue
            ? runtime.Container.GetBasket(id.Basket).Where(c => c.StorageType == id.StorageType)
            : runtime.Container.OrderCandidates(id.Basket, runtime.Container.Storages.Where(c => c.CanProcess(id.ToString())));

    private static Task<bool> DownloadProviderAsync(IFileStorage storage, FileId id,
        Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        => id.Address is { } path ? storage.DownloadAsync(path, consume, ct) : storage.DownloadAsync(id.ToString(), consume, ct);

    private static Task<bool> DeleteProviderAsync(IFileStorage storage, FileId id, CancellationToken ct)
        => id.Address is { } path ? storage.DeleteAsync(path, ct) : storage.DeleteAsync(id.ToString(), ct);

    internal static Task<FileMetadata?> MetadataAsync(IFileStorage storage, FileId id, CancellationToken ct)
        => id.Address is { } path ? storage.GetPathMetadataAsync(path, ct) : storage.GetMetadataAsync(id.ToString(), ct);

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
    /// <see cref="StorageMissPolicy{T}.OnUnavailable"/>: all operations throw
    /// <see cref="HybridFileStorageNoAvailableException"/>.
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
        cancellationToken.ThrowIfCancellationRequested();
        List<Exception>? exceptions = null;
        string? missedType = null;
        ValueTuple<T>? notFound = null;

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

                cancellationToken.ThrowIfCancellationRequested();
                using var attempt = HybridStorageTelemetry.Begin(missPolicy.Name, storage.StorageType,
                    exceptions != null || missedType is not null, cancellationToken);
                result = await operation(storage, cancellationToken).ConfigureAwait(false);
                attempt?.Complete(missPolicy.IsNotFound(result));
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
                (exceptions ??= []).Add(e);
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
            notFound = ValueTuple.Create(result);
        }

        // A definitive "not found" beats the errors collected on the way: at least one storage
        // answered, and its answer is "the file is not there".
        if (notFound is { } miss)
        {
            return miss.Item1;
        }

        if (exceptions != null)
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
    /// <param name="Name">Low-cardinality provider operation name.</param>
    /// <param name="IsNotFound">Classifies one storage answer as "this storage does not have it".</param>
    /// <param name="OnUnavailable">Produces the result when the chain is exhausted without an answer.</param>
    /// <param name="CanFailOver">Whether this failure permits another attempt.</param>
    private readonly record struct StorageMissPolicy<T>(
        string Name,
        Func<T, bool> IsNotFound,
        Func<T> OnUnavailable,
        Func<Exception, bool>? CanFailOver = null);
}
