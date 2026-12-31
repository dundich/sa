using Npgsql;
using NpgsqlTypes;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : IFileLocatorSource
{
    // Match the catalog and payload in the same snapshot. The hint never becomes a SQL identifier.
    private readonly string? _locatedSql = options.Indexed ? IndexedRead(options, true, false) : options.Split ? $"""
        SELECT d.data FROM {Qualify(options)} f
        JOIN {DataName(options)} d ON d.tenant_id=f.tenant_id AND d.file_key=f.file_key AND d.data_period=f.data_period
        WHERE f.tenant_id=@tenant_id AND f.path=@path AND d.file_key=@file_key AND d.data_period={Period}
        """ : null;

    private static string LocatorFields(PostgresFileStorageOptions settings)
        => settings.Indexed ? ",file_key,nullif(data_period,'infinity'::date),metadata_expires_at,nullif(meta_period,'infinity'::date)"
            : settings.Split ? ",file_key,nullif(data_period,'infinity'::date)" : "";

    private StorageResult Committed(FileId id, DateTimeOffset now, Guid version, DateOnly? period,
        DateTimeOffset? expires, bool rename = false, FileMetadata? source = null)
    {
        var placement = FilePlacement.For(options, now, expires);
        return new StorageResult
        {
            Id = id,
            UploadedAt = now,
            Locator = rename ? source?.Locator : options.Split ? Location(version, period, placement.Meta) : null,
            ExpiresAt = rename ? source?.ExpiresAt : expires,
            MetadataExpiresAt = rename ? source?.MetadataExpiresAt : placement.MetadataExpiresAt
        };
    }

    private FileLocator ReadLocation(System.Data.Common.DbDataReader row)
        => Location(row.GetGuid(8), row.IsDBNull(9) ? null : row.GetFieldValue<DateOnly>(9),
            !Indexed || row.IsDBNull(11) ? null : row.GetFieldValue<DateOnly>(11));

    private FileLocator Location(Guid key, DateOnly? period, DateOnly? meta) => new()
    {
        Key = key.ToString("D"),
        DataPartition = FilePlacement.Token(Indexed ? options.DataPartition : FilePartitionPeriod.Month, period),
        MetadataPartition = Indexed ? FilePlacement.Token(options.MetadataPartition, meta) : null
    };

    private readonly record struct PayloadHint(Guid Key, DateOnly? Period);

    Task<bool> IFileLocatorSource.TryDownloadAsync(FileId id, FileLocator locator,
        Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_locatedSql == null || id.Timestamp != null || !Owns(id)
            || !Guid.TryParseExact(locator.Key, "D", out var key))
        {
            return Task.FromResult(false);
        }
        var unit = Indexed ? options.DataPartition : FilePartitionPeriod.Month;
        return ParsePeriod(locator.DataPartition, unit, out var period)
            ? DownloadCoreAsync(id, new PayloadHint(key, period), consume, ct)
            : Task.FromResult(false);
    }

    private readonly string? _locatedMetadataSql = options.Indexed
        ? $"SELECT {Fields}{LocatorFields(options)} FROM {Qualify(options)} WHERE {Key}{Visible(options)} AND file_key=@file_key AND meta_period={Period}"
        : null;

    Task<FileMetadata?> IFileLocatorSource.TryGetMetadataAsync(FileId id, FileLocator locator, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Indexed || id.Timestamp != null || !Owns(id)
            || !Guid.TryParseExact(locator.Key, "D", out var key)
            || !ParsePeriod(locator.MetadataPartition, options.MetadataPartition, out var period))
        {
            return Task.FromResult<FileMetadata?>(null);
        }
        return ReadMetadataAsync(id, new PayloadHint(key, period), ct);
    }

    private bool Owns(FileId id) => id.Address.HasValue
        ? id.StorageType == StorageType && id.Basket == Basket
        : CanProcess(id.ToString());

    private static bool ParsePeriod(string? token, FilePartitionPeriod unit, out DateOnly? period)
    {
        period = null;
        if (unit == FilePartitionPeriod.None) return token == null;
        if (token == "infinity") return true;
        string format = unit == FilePartitionPeriod.Day ? "yyyyMMdd" : "yyyyMM";
        if (!DateOnly.TryParseExact(token, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return false;
        period = date;
        return true;
    }

    private static void BindHint(NpgsqlCommand cmd, PayloadHint hint)
    {
        cmd.Parameters.AddWithValue("file_key", hint.Key);
        cmd.Parameters.Add(Optional("period", NpgsqlDbType.Date, hint.Period));
    }
}
