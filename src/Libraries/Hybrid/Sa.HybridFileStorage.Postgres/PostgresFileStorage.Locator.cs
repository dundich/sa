using Npgsql;
using NpgsqlTypes;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : IFileLocatorSource
{
    // Match the catalog and payload in the same snapshot. The hint never becomes a SQL identifier.
    private readonly string? _locatedSql = options.Split ? $"""
        SELECT d.data FROM {Qualify(options)} f
        JOIN {DataName(options)} d ON d.tenant_id=f.tenant_id AND d.file_key=f.file_key AND d.data_period=f.data_period
        WHERE f.tenant_id=@tenant_id AND f.path=@path AND d.file_key=@file_key AND d.data_period={Period}
        """ : null;

    private static string LocatorFields(PostgresFileStorageOptions settings)
        => settings.Split ? ",file_key,nullif(data_period,'infinity'::date)" : "";

    private StorageResult Committed(FileId id, DateTimeOffset now, Guid version, DateOnly? period,
        DateTimeOffset? expires, bool rename = false, FileMetadata? source = null)
        => new()
        {
            Id = id,
            UploadedAt = now,
            Locator = rename ? source?.Locator : options.Split ? Location(version, period) : null,
            ExpiresAt = rename ? source?.ExpiresAt : expires,
            MetadataExpiresAt = rename ? source?.MetadataExpiresAt : expires
        };

    private static FileLocator Location(Guid key, DateOnly? period) => new()
    {
        Key = key.ToString("D"),
        DataPartition = period?.ToString("yyyyMM", CultureInfo.InvariantCulture) ?? "infinity"
    };

    private readonly record struct PayloadHint(Guid Key, DateOnly? Period);

    Task<bool> IFileLocatorSource.TryDownloadAsync(FileId id, FileLocator locator,
        Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_locatedSql == null || id.Timestamp != null || !CanProcess(id.ToString())
            || !Guid.TryParseExact(locator.Key, "D", out var key))
        {
            return Task.FromResult(false);
        }
        DateOnly? period = null;
        if (locator.DataPartition != "infinity")
        {
            if (!DateOnly.TryParseExact(locator.DataPartition, "yyyyMM", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            {
                return Task.FromResult(false);
            }
            period = date;
        }
        return DownloadCoreAsync(id, new PayloadHint(key, period), consume, ct);
    }

    private static void BindHint(NpgsqlCommand cmd, PayloadHint hint)
    {
        cmd.Parameters.AddWithValue("file_key", hint.Key);
        cmd.Parameters.Add(Optional("period", NpgsqlDbType.Date, hint.Period));
    }
}
