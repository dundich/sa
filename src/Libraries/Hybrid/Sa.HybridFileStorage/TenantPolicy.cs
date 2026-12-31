using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Interceptors;

namespace Sa.HybridFileStorage;

internal sealed class TenantPolicy
{
    private readonly int _tenantId;
    private readonly ITenantContext? _context;

    internal TenantPolicy(int tenantId, ITenantContext? context = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        _tenantId = tenantId;
        _context = context;
    }

    internal int TenantId
    {
        get
        {
            if (_context is not null && _context.TenantId != _tenantId)
                throw new UnauthorizedAccessException("Tenant changed within the storage scope.");
            return _tenantId;
        }
    }

    internal void Check(int tenantId)
    {
        if (tenantId != TenantId)
            throw new UnauthorizedAccessException("The selected tenant is outside this storage scope.");
    }

    internal void Check(FileId id)
    {
        Check(id.TenantId);
        ValidateKey(id);
    }

    internal static void ValidateKey(FileId id)
    {
        // Providers operate on the original key, so do not silently rewrite an unsafe path.
        if (!id.Address.HasValue && FileBasket.Normalize(id.FileName) != id.FileName)
            throw new ArgumentException("Expected a canonical file ID.", nameof(id));
    }

    internal UploadFileInput Bind(UploadFileInput input)
    {
        if (input.HasTenantId) Check(input.TenantId);
        if (input.Address.HasValue) return input;
        string name = FileBasket.Normalize(input.FileName);
        if (input.HasTenantId && input.FileName == name) return input;
        return input with { TenantId = TenantId, FileName = name };
    }
}

internal sealed record HybridRuntime(HybridFileStorageContainer Container, InterceptorContainer Interceptors, bool Restricted, CursorOptions? Cursors = null)
{
    internal TenantGate? Gate { get; init; }
}

internal sealed class ScopedStorageAccess(HybridRuntime runtime, AccessSession session)
    : HybridFileStorage(runtime, access: session), IStorageAccess
{
    private AccessSession Session => Access ?? throw new InvalidOperationException("Missing access session.");

    public StorageAccessUsage Usage => Session.Usage;
    public Guid SessionId => Session.Id;
    public DateTimeOffset? ExpiresAt => Session.ExpiresAt;

    public ValueTask DisposeAsync()
    {
        Session.End(AccessSessionEndReason.Disposed);
        return ValueTask.CompletedTask;
    }

    public Task<StorageResult> CopyToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default)
        => CopyToBasketAsync(source, basket, Target(tenantId, basket, source), cancellationToken);

    public Task<FileMoveResult> MoveToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default)
        => FileOperations.MoveAsync(this, source, basket, Target(tenantId, basket, source), null, cancellationToken);

    private Func<FileMetadata, UploadFileInput> Target(int tenantId, string basket, FileId source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        Session.Demand(tenantId, StoragePermissions.Write, "target", basket, source.FileName);
        return metadata => new UploadFileInput
        {
            TenantId = tenantId,
            FileName = metadata.FileName,
            ContentType = metadata.ContentType
        };
    }
}
