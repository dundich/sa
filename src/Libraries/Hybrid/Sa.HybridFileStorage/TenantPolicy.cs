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
        if (FileBasket.Normalize(id.FileName) != id.FileName)
            throw new ArgumentException("Expected a canonical file ID.", nameof(id));
    }

    internal UploadFileInput Bind(UploadFileInput input)
    {
        if (input.HasTenantId) Check(input.TenantId);
        string name = FileBasket.Normalize(input.FileName);
        if (input.HasTenantId && input.FileName == name) return input;
        return input with { TenantId = TenantId, FileName = name };
    }
}

internal sealed record HybridRuntime(HybridFileStorageContainer Container, InterceptorContainer Interceptors, bool Restricted);

internal sealed class HybridFileStorageAdmin(HybridRuntime runtime, AdminSession session)
    : HybridFileStorage(runtime, admin: session), IHybridFileStorageAdmin
{
    public Guid SessionId => Admin!.Id;
    public DateTimeOffset ExpiresAt => Admin!.ExpiresAt;

    public ValueTask DisposeAsync()
    {
        Admin!.End(AdminSessionEndReason.Disposed);
        return ValueTask.CompletedTask;
    }

    public Task<StorageResult> CopyToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default)
        => CopyToBasketAsync(source, basket, Target(tenantId, basket), cancellationToken);

    public Task<FileMoveResult> MoveToTenantAsync(FileId source, int tenantId, string basket, CancellationToken cancellationToken = default)
        => FileOperations.MoveAsync(this, source, basket, Target(tenantId, basket), null, cancellationToken);

    private Func<FileMetadata, UploadFileInput> Target(int tenantId, string basket)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        Admin!.Demand(tenantId, StoragePermissions.Write, "target", basket);
        return metadata => new UploadFileInput
        {
            TenantId = tenantId,
            FileName = metadata.FileName,
            ContentType = metadata.ContentType
        };
    }
}
