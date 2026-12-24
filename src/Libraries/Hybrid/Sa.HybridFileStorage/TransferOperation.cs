using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

internal interface INativeTransfer
{
    bool AtomicMove => false;
    bool CopyOnly => false;
    // Null means unsupported before any side effects. Never retry a failed native write.
    Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct);
}

internal partial class HybridFileStorage
{
    internal IFileStorage? UniqueSource(FileId id)
    {
        CheckKey(id);
        var candidates = ReadCandidates(id).Where(s => s is not InMemoryFileStorage || s.Basket == id.Basket).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    internal bool Direct => Access == null && runtime.Interceptors.Empty;
}

internal sealed class TransferOperation(HybridFileStorage storage, FileId id, TransferTarget target,
    TransferOptions options, TransferMeter meter, FileMetadata? resolved)
{
    private static readonly object Collision = new();

    internal static IOException AlreadyExists()
    {
        var error = new IOException("The file already exists.");
        error.Data[Collision] = true;
        return error;
    }

    internal Task<TransferResult> RunAsync(CancellationToken ct)
    {
        var permission = target.Move ? StoragePermissions.Read | StoragePermissions.Delete : StoragePermissions.Read;
        return storage.Access is { } access
            ? access.RunAsync(storage.Action(target.Move ? "move" : "copy"), id.TenantId, permission, id.Basket, id.FileName, CoreAsync, ct)
            : CoreAsync(ct);
    }

    private async Task<TransferResult> CoreAsync(CancellationToken ct)
    {
        var input = storage.Bind(target.Input, target.Basket);
        if (input.TenantId == id.TenantId && string.Equals(target.Basket, id.Basket, StringComparison.OrdinalIgnoreCase)
            && string.Equals(input.FileName, id.FileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Source and destination must be different.");
        }
        var provider = storage.UniqueSource(id);
        if (target.Move && (provider == null || provider.IsReadOnly || !provider.Capabilities.HasFlag(StorageCapabilities.Delete)))
            throw new InvalidOperationException("Moving requires one deletable source.");
        var info = resolved ?? await storage.Nested.GetInfoAsync(id, ct).ConfigureAwait(false);
        meter.Start(id, info.Length);
        input = input with { ContentType = info.ContentType };
        if (options.ConflictPolicy != ConflictPolicy.Overwrite) input = input with { Mode = FileWriteMode.CreateNew };
        try
        {
            return await WriteAsync(provider, input, info, ct).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex.Data.Contains(Collision) && options.ConflictPolicy == ConflictPolicy.Skip)
        {
            return new(id, null, 0, Skipped: true);
        }
        catch (IOException ex) when (ex.Data.Contains(Collision) && options.ConflictPolicy == ConflictPolicy.Rename)
        {
            var renamed = (input with { Mode = FileWriteMode.CreateUnique }).Prepare() with { Mode = FileWriteMode.CreateNew };
            return await WriteAsync(provider, storage.Bind(renamed, target.Basket), info, ct).ConfigureAwait(false);
        }
    }

    private async Task<TransferResult> WriteAsync(IFileStorage? source, UploadFileInput input, FileMetadata info, CancellationToken ct)
    {
        input.Validate();
        if (storage.AccessRoute(source, target.Basket, target.Move) is not { } route)
            return await WriteOtherAsync(source, input, info, ct).ConfigureAwait(false);
        if (target.Move && options.RequireUnchangedSource && !route.AtomicMove)
            throw new NotSupportedException("This route cannot move the source atomically.");
        long reported = 0;
        void Report(long bytes)
        {
            meter.Add(id, bytes - reported);
            reported = bytes;
        }
        var result = await route.ExecuteAsync(id, input, info, Report, ct).ConfigureAwait(false);
        if (result == null) return await WriteOtherAsync(source, input, info, ct).ConfigureAwait(false);
        long transferred = info.Length!.Value;
        if (reported != transferred) Report(transferred);
        return new(id, result, transferred, target.Move);
    }

    private async Task<TransferResult> WriteOtherAsync(IFileStorage? source, UploadFileInput input, FileMetadata info, CancellationToken ct)
    {
        var chain = storage.Providers(target.Basket, input.TenantId);
        if (input.Mode == FileWriteMode.CreateNew && (chain.Count != 1 || !chain[0].Capabilities.HasFlag(StorageCapabilities.CreateNew)))
            throw new NotSupportedException("The destination must support atomic creation.");
        if (storage.Direct && source is INativeTransfer native && chain is [{ IsReadOnly: false }]
            && (!target.Move || !options.RequireUnchangedSource || native.AtomicMove))
        {
            ct.ThrowIfCancellationRequested();
            var committed = await native.TryTransferAsync(id, chain[0], input, info, target.Move && !native.CopyOnly, ct).ConfigureAwait(false);
            if (committed != null)
            {
                meter.Add(id, info.Length ?? 0);
                if (target.Move && native.CopyOnly) return await DeleteAsync(committed, info.Length ?? 0, ct).ConfigureAwait(false);
                return new(id, committed, info.Length ?? 0, target.Move);
            }
        }
        if (target.Move && options.RequireUnchangedSource)
            throw new NotSupportedException("This route cannot move the source atomically.");
        return await StreamAsync(input, ct).ConfigureAwait(false);
    }

    private async Task<TransferResult> StreamAsync(UploadFileInput input, CancellationToken ct)
    {
        StorageResult? copy = null;
        long bytes = 0;
        await storage.Nested.DownloadAsync(id, async (source, token) =>
        {
            using var counted = new CountingStream(source, progress: value =>
            {
                long total = Math.Max(bytes, value);
                meter.Add(id, total - bytes);
                bytes = total;
            });
            copy = await storage.Nested.UploadAsync(target.Basket, input, counted, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (copy == null) throw new InvalidOperationException("Provider did not deliver the source.");
        if (!target.Move) return new(id, copy, bytes);
        return await DeleteAsync(copy, bytes, ct).ConfigureAwait(false);
    }

    private async Task<TransferResult> DeleteAsync(StorageResult copy, long bytes, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (copy.Id == id || !await storage.Nested.TryDeleteAsync(id, ct).ConfigureAwait(false))
                throw new IOException("Source deletion was not confirmed.");
            return new(id, copy, bytes, true);
        }
        catch (Exception ex)
        {
            ex.Data["Destination"] = copy;
            throw;
        }
    }
}
