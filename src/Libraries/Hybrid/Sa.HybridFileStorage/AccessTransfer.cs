using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

internal readonly record struct TransferGuard(bool Move, Action Check, Action<long>? Progress);

internal interface IConditionalSourceDelete
{
    Task DeleteOriginalAsync(FileId source, FileMetadata expected, CancellationToken ct);
}

internal interface IAccessTransfer
{
    bool SupportsRoute(IFileStorage destination);

    // Only copies may decline before mutation, allowing a checked streaming fallback.
    Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata expected, TransferGuard guard, CancellationToken ct);
}

internal partial class HybridFileStorage
{
    internal AccessTransfer? AccessRoute(IFileStorage? source, string basket, bool move)
    {
        if (Access == null || source is not IAccessTransfer provider) return null;
        var chain = runtime.Container.GetBasket(basket);
        if (!chain.Any(provider.SupportsRoute)) return null;
        if (chain is not [var destination] || !runtime.Interceptors.Empty)
        {
            if (!move) return null;
            throw new NotSupportedException("Native access moves require one destination and no stream interceptors.");
        }
        if (destination.IsReadOnly || !Supports(destination, StorageCapabilities.Write))
            throw new HybridFileStorageWritableException();
        return new(this, Access, provider, destination, move);
    }
}

internal sealed class AccessTransfer(HybridFileStorage storage, AccessSession session,
    IAccessTransfer provider, IFileStorage destination, bool move)
{
    internal bool AtomicMove => provider is not IConditionalSourceDelete;

    internal static Action<long>? Percent(IProgress<int>? progress, long? size)
    {
        if (progress == null || size is not > 0) return null;
        return bytes => progress.Report((int)Math.Min(99, 100d * bytes / size.Value));
    }

    internal async Task<FileMoveResult> MoveByIdAsync(FileId id, Func<FileMetadata, UploadFileInput>? configure,
        IProgress<int>? progress, CancellationToken ct)
    {
        var info = await storage.Nested.GetInfoAsync(id, ct).ConfigureAwait(false);
        var input = configure?.Invoke(info) ?? new UploadFileInput
        {
            TenantId = id.TenantId,
            FileName = id.FileName,
            ContentType = info.ContentType
        };
        progress?.Report(0);
        var result = await ExecuteAsync(id, input, info, Percent(progress, info.Length), ct).ConfigureAwait(false);
        progress?.Report(100);
        return new(result!, true);
    }

    internal async Task<StorageResult?> ExecuteAsync(FileId id, UploadFileInput input, FileMetadata info, Action<long>? progress, CancellationToken ct)
    {
        var target = storage.Bind(input, destination.Basket);
        target.Validate();
        if (id.TenantId == target.TenantId && id.Basket == destination.Basket && id.FileName == target.FileName)
            throw new InvalidOperationException("Source and destination must be different.");
        if (target.Mode == FileWriteMode.CreateNew && !destination.Capabilities.HasFlag(StorageCapabilities.CreateNew))
            throw new NotSupportedException("The destination must support atomic creation.");
        var result = await session.RunAsync(("upload", false), target.TenantId, StoragePermissions.Write, destination.Basket,
            target.FileName, token => CommitAsync(id, target, info, progress, token), ct).ConfigureAwait(false);
        if (move && provider is IConditionalSourceDelete conditional && result != null)
            await DeleteAsync(conditional, id, info, result, ct).ConfigureAwait(false);
        return result;
    }

    private async Task DeleteAsync(IConditionalSourceDelete conditional, FileId id, FileMetadata info,
        StorageResult result, CancellationToken ct)
    {
        try
        {
            await session.RunAsync(("delete", false), id.TenantId, StoragePermissions.Delete, id.Basket, id.FileName,
                async token =>
                {
                    storage.CheckBasket(id.TenantId, id.Basket);
                    storage.CheckBasket(result.Id.TenantId, destination.Basket);
                    await conditional.DeleteOriginalAsync(id, info, token).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            error.Data["Destination"] = result;
            throw;
        }
    }

    private async Task<StorageResult?> CommitAsync(FileId id, UploadFileInput input, FileMetadata info, Action<long>? progress, CancellationToken ct)
    {
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            session.EnsureActive();
            storage.CheckBasket(id.TenantId, id.Basket);
            storage.CheckBasket(input.TenantId, destination.Basket);
        }

        Check();
        var required = move ? StoragePermissions.Read | StoragePermissions.Delete : StoragePermissions.Read;
        session.Demand(id.TenantId, required, move ? "move" : "copy", id.Basket, id.FileName);
        if (info.Length is not long bytes || bytes < 0)
            throw new NotSupportedException("A native transfer requires a known length.");

        var result = await session.Budget.TryTransferAsync(id, destination.Basket, input, bytes,
            () => provider.TryTransferAsync(id, destination, input, info, new(move, Check, progress), ct)).ConfigureAwait(false);
        if (move && AtomicMove)
        {
            if (result == null) throw new NotSupportedException("The provider declined an atomic move.");
            session.Record("delete", StorageAuditOutcome.Succeeded, id.TenantId, StoragePermissions.Delete, id.Basket, id.FileName);
        }
        return result;
    }
}
