using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

internal partial class HybridFileStorage
{
    internal async Task DownloadToAsync(FileId fileId, FileLocator? locator, Stream destination, CancellationToken ct)
    {
        if (!await DispatchDownloadAsync(fileId, locator, null, destination, false, ct).ConfigureAwait(false))
            throw Missing(fileId);
    }

    internal Task<bool> TryDownloadToAsync(FileId fileId, FileLocator? locator, Stream destination, CancellationToken ct)
        => DispatchDownloadAsync(fileId, locator, null, destination, true, ct);

    private Task<bool> DispatchDownloadAsync(FileId id, FileLocator? locator, Func<Stream, CancellationToken, Task>? consume,
        Stream? destination, bool returnFalseOnExpiry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id, "fileId");
        CheckKey(id);
        if (locator == null && Direct && !HybridStorageTelemetry.Enabled && !ct.IsCancellationRequested
            && SingleReader(id) is { } provider)
        {
            if (provider is InMemoryFileStorage memory && (id.Address.HasValue || memory.CanProcess(id.ToString())))
            {
                // InMemory delivers at most once and has no provider-side expiry or retry.
                // Consumer exceptions (including FileExpiredException) must flow unchanged.
                if (consume != null) return memory.ReadAsync(id, consume, ct);
                if (MemoryReadStream.CanCopyDirectly(destination!)) return memory.CopyToAsync(id, destination!, ct);
            }
            return DownloadSingleAsync(provider, id, new Delivery(consume, destination), returnFalseOnExpiry, ct);
        }

        return DownloadWithPolicyAsync(id, locator, consume ?? FileDownloads.CopyTo(destination!), returnFalseOnExpiry, ct);
    }

    private IFileStorage? SingleReader(FileId id)
    {
        if (!id.Address.HasValue)
        {
            // Custom CanProcess implementations may match other schemes or baskets.
            return runtime.Container.SingleUnorderedStorage(id.Basket);
        }

        var chain = runtime.Container.GetBasket(id.Basket);
        IFileStorage? reader = null;
        for (int i = 0; i < chain.Count; i++)
        {
            var candidate = chain[i];
            if (candidate.StorageType != id.StorageType) continue;
            if (reader != null) return null;
            reader = candidate;
        }
        return reader;
    }

    // Mirror failover semantics for one provider. After delivery starts an error belongs
    // to the consumer and must never be treated as a provider miss or retried.
    private static async Task<bool> DownloadSingleAsync(IFileStorage provider, FileId id, Delivery delivery,
        bool returnFalseOnExpiry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((!id.Address.HasValue && !provider.CanProcess(id.ToString())) || !Supports(provider, StorageCapabilities.Read))
            throw new HybridFileStorageNoAvailableException();
        ct.ThrowIfCancellationRequested();
        try
        {
            return await DownloadProviderAsync(provider, id, delivery.ConsumeAsync, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (FileExpiredException) when (returnFalseOnExpiry && !delivery.Started)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        catch (Exception error) when (!delivery.Started && error is not FileExpiredException)
        {
            throw new HybridFileStorageAggregateException([error]);
        }
    }

    private sealed class Delivery(Func<Stream, CancellationToken, Task>? consume, Stream? destination)
    {
        internal bool Started { get; private set; }

        internal Task ConsumeAsync(Stream source, CancellationToken ct)
        {
            if (Started) throw new InvalidOperationException("The download consumer has already been called.");
            ct.ThrowIfCancellationRequested();
            Started = true;
            return consume != null ? consume(source, ct) : source.CopyToAsync(destination!, ct);
        }
    }
}
