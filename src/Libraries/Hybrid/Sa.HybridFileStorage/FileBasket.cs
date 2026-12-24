using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage;

/// <summary>Immutable basket and tenant scope. The tenant is a routing value, not an authorization check.</summary>
public sealed partial class FileBasket
{
    private readonly HybridFileStorage _storage;
    private readonly string _basket;
    private readonly int _tenantId;

    internal FileBasket(HybridFileStorage storage, string basket, int tenantId)
    {
        _storage = storage;
        _basket = basket;
        _tenantId = tenantId;
    }

    /// <summary>Returns a new destination for this tenant.</summary>
    public FileBasket ForTenant(int tenantId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        return new(_storage, _basket, tenantId);
    }

    /// <summary>Uploads from the current position. The caller owns the stream.</summary>
    public Task<StorageResult> UploadAsync(string fileName, Stream source, CancellationToken cancellationToken = default)
        => _storage.UploadAsync(_basket, new UploadFileInput { FileName = fileName, TenantId = _tenantId }, source, cancellationToken);
}
