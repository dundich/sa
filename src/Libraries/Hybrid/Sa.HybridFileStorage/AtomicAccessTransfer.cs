using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

// Only providers that condition the mutation on both version and length can implement this contract.
internal interface IAtomicAccessTransfer
{
    // Only copies may decline before mutation, allowing a checked streaming fallback.
    Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata expected, bool move, Action beforeCommit, CancellationToken ct);
}

internal partial class HybridFileStorage
{
    internal AtomicAccessTransfer? AtomicRoute(IFileStorage? source, string basket, bool move)
    {
        if (Access == null || source is not IAtomicAccessTransfer provider) return null;
        var chain = runtime.Container.GetBasket(basket);
        if (!chain.Any(static item => item is IAtomicAccessTransfer)) return null;
        if (chain is not [var destination] || !runtime.Interceptors.Empty)
        {
            if (!move) return null;
            throw new NotSupportedException("Atomic access moves require one destination and no stream interceptors.");
        }
        if (destination.IsReadOnly || !Supports(destination, StorageCapabilities.Write))
            throw new HybridFileStorageWritableException();
        return new(this, Access, provider, destination, move);
    }
}

internal sealed class AtomicAccessTransfer(HybridFileStorage storage, AccessSession session,
    IAtomicAccessTransfer provider, IFileStorage destination, bool move)
{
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
        var result = await ExecuteAsync(id, input, info, ct).ConfigureAwait(false);
        progress?.Report(100);
        return new(result!, true);
    }

    internal Task<StorageResult?> ExecuteAsync(FileId id, UploadFileInput input, FileMetadata info, CancellationToken ct)
    {
        var target = storage.Bind(input, destination.Basket);
        target.Validate();
        if (id.TenantId == target.TenantId && id.Basket == destination.Basket && id.FileName == target.FileName)
            throw new InvalidOperationException("Source and destination must be different.");
        if (target.Mode == FileWriteMode.CreateNew && !destination.Capabilities.HasFlag(StorageCapabilities.CreateNew))
            throw new NotSupportedException("The destination must support atomic creation.");
        return session.RunAsync(("upload", false), target.TenantId, StoragePermissions.Write, destination.Basket,
            target.FileName, token => CommitAsync(id, target, info, token), ct);
    }

    private async Task<StorageResult?> CommitAsync(FileId id, UploadFileInput input, FileMetadata info, CancellationToken ct)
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
        if (info.Length is not long bytes || bytes < 0 || string.IsNullOrEmpty(info.ETag))
            throw new NotSupportedException("An atomic transfer requires a known length and source version.");

        var result = await session.Budget.TryTransferAsync(id, destination.Basket, input, bytes,
            () => provider.TryTransferAsync(id, destination, input, info, move, Check, ct)).ConfigureAwait(false);
        if (move)
        {
            if (result == null) throw new NotSupportedException("The provider declined an atomic move.");
            session.Record("delete", StorageAuditOutcome.Succeeded, id.TenantId, StoragePermissions.Delete, id.Basket, id.FileName);
        }
        return result;
    }
}
