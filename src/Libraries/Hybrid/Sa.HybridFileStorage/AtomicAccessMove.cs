using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

// Only providers that condition the mutation on both version and length can implement this contract.
internal interface IAtomicAccessMove
{
    Task<StorageResult> MoveAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata expected, Action beforeCommit, CancellationToken ct);
}

internal partial class HybridFileStorage
{
    internal AtomicAccessMove? AtomicRoute(IFileStorage? source, string basket)
    {
        if (Access == null || source is not IAtomicAccessMove mover) return null;
        var chain = runtime.Container.GetBasket(basket);
        if (!chain.Any(static item => item is IAtomicAccessMove)) return null;
        if (chain is not [var destination] || !runtime.Interceptors.Empty)
            throw new NotSupportedException("Atomic access moves require one destination and no stream interceptors.");
        if (destination.IsReadOnly || !Supports(destination, StorageCapabilities.Write))
            throw new HybridFileStorageWritableException();
        return new(this, Access, mover, destination);
    }
}

internal sealed class AtomicAccessMove(HybridFileStorage storage, AccessSession session,
    IAtomicAccessMove mover, IFileStorage destination)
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
        return new(result, true);
    }

    internal Task<StorageResult> ExecuteAsync(FileId id, UploadFileInput input, FileMetadata info, CancellationToken ct)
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

    private async Task<StorageResult> CommitAsync(FileId id, UploadFileInput input, FileMetadata info, CancellationToken ct)
    {
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            session.EnsureActive();
            storage.CheckBasket(id.TenantId, id.Basket);
            storage.CheckBasket(input.TenantId, destination.Basket);
        }

        Check();
        session.Demand(id.TenantId, StoragePermissions.Read | StoragePermissions.Delete, "move", id.Basket, id.FileName);
        if (info.Length is not long bytes || bytes < 0 || string.IsNullOrEmpty(info.ETag))
            throw new NotSupportedException("An atomic move requires a known length and source version.");

        var result = await session.Budget.MoveAsync(id, destination.Basket, input, bytes,
            () => mover.MoveAsync(id, destination, input, info, Check, ct)).ConfigureAwait(false);
        session.Record("delete", StorageAuditOutcome.Succeeded, id.TenantId, StoragePermissions.Delete, id.Basket, id.FileName);
        return result;
    }
}
