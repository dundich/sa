using Npgsql;
using NpgsqlTypes;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage
{
    private const string IndexedColumns = """
        tenant_id,path,extension,version,file_key,created_at,modified_at,expires_at,metadata_expires_at,data_period,meta_period
        """;
    private const string IndexedChanges = """
        ON CONFLICT (tenant_id,path) DO UPDATE SET version=excluded.version,file_key=excluded.file_key,
            modified_at=excluded.modified_at,expires_at=excluded.expires_at,metadata_expires_at=excluded.metadata_expires_at,
            data_period=excluded.data_period,meta_period=excluded.meta_period
        """;
    private const string MetaPeriod = "coalesce(@meta_period,'infinity'::date)";
    private readonly string _catalog = Catalog(options);
    private bool Indexed => options.Indexed;

    private static string Catalog(PostgresFileStorageOptions settings)
        => settings.Indexed ? IndexedLayout.Name(settings, "_index") : Qualify(settings);

    private static string IndexedUpload(PostgresFileStorageOptions settings, bool conditional)
    {
        string index = Catalog(settings);
        string write = conditional ? $"""
            UPDATE {index} SET version=@version,file_key=@version,modified_at=@now,expires_at=@expires,
              metadata_expires_at=@meta_expires,data_period={Period},meta_period={MetaPeriod}
            WHERE {Key} AND version=@expected AND (metadata_expires_at IS NULL OR metadata_expires_at>@now)
            """ : $"""
            INSERT INTO {index} AS current_file ({IndexedColumns})
            VALUES (@tenant_id,@path,@extension,@version,@version,@now,@now,@expires,@meta_expires,{Period},{MetaPeriod})
            {IndexedChanges} WHERE @overwrite OR current_file.metadata_expires_at<=@now
            """;
        return IndexedSave(settings, "WITH ", write, false);
    }

    private string IndexedTransfer(string original, bool overwrite)
    {
        string write = $"""
            INSERT INTO {_catalog} AS current_file ({IndexedColumns})
            SELECT @dest,@name,@ext,@version,@version,@now,@now,@expires,@meta_expires,{Period},{MetaPeriod}
            FROM original {(overwrite ? IndexedChanges : "")}
            """;
        return IndexedSave(options, original + ", ", write, true);
    }

    private static string IndexedSave(PostgresFileStorageOptions settings, string prefix, string write, bool transfer)
    {
        string source = transfer ? " FROM saved s CROSS JOIN original o" : " FROM saved s";
        string attributes = transfer ? "o.size,o.content_type,o.metadata" : "@size,@type,@json";
        string bytes = transfer ? "o.data" : "@data";
        return $"""
            {prefix}saved AS ({write} RETURNING tenant_id,file_key,meta_period,data_period),
            attributes AS (
                INSERT INTO {IndexedLayout.Name(settings, "_meta")}
                    (tenant_id,file_key,meta_period,expires_at,size,content_type,metadata)
                SELECT s.tenant_id,s.file_key,s.meta_period,@meta_expires,{attributes}{source}
            )
            INSERT INTO {DataName(settings)} (tenant_id,file_key,data_period,expires_at,data)
            SELECT s.tenant_id,s.file_key,s.data_period,@expires,{bytes}{source}
            """;
    }

    private static string DeleteSql(PostgresFileStorageOptions settings, string condition)
    {
        string table = Catalog(settings);
        if (!settings.Indexed) return $"DELETE FROM {table} WHERE {condition}";
        return $"""
            WITH victim AS (SELECT * FROM {table} WHERE {condition} FOR UPDATE),
            bytes AS (DELETE FROM {DataName(settings)} d USING victim v
                WHERE d.tenant_id=v.tenant_id AND d.file_key=v.file_key AND d.data_period=v.data_period),
            attributes AS (DELETE FROM {IndexedLayout.Name(settings, "_meta")} m USING victim v
                WHERE m.tenant_id=v.tenant_id AND m.file_key=v.file_key AND m.meta_period=v.meta_period)
            DELETE FROM {table} i USING victim v
                WHERE i.tenant_id=v.tenant_id AND i.path=v.path AND i.version=v.version
            """;
    }

    private NpgsqlParameter[] MetadataParameters(DateTimeOffset now, DateTimeOffset? expires)
    {
        if (!Indexed) return [];
        var placement = FilePlacement.For(options, now, expires);
        return [Optional("meta_period", NpgsqlDbType.Date, placement.Meta),
            Optional("meta_expires", NpgsqlDbType.TimestampTz, placement.MetadataExpiresAt)];
    }

    private static string Visible(PostgresFileStorageOptions settings)
        => settings.Indexed ? " AND (metadata_expires_at IS NULL OR metadata_expires_at>@read_at)" : "";

    private NpgsqlParameter[] ReadTime()
        => Indexed ? [new NpgsqlParameter<DateTimeOffset>("read_at", _timeProvider.GetUtcNow())] : [];

    private static string IndexedRead(PostgresFileStorageOptions settings, bool located, bool range)
    {
        string hint = located ? $" AND f.file_key=@file_key AND f.data_period={Period}" : "";
        string data = located
            ? $"(SELECT d.data FROM {DataName(settings)} d WHERE d.tenant_id=@tenant_id AND d.file_key=@file_key AND d.data_period={Period})"
            : Payload(settings);
        string from = range ? Qualify(settings) : Catalog(settings);
        if (range) data = $"substring({data} from @start for @length)";
        return $"""
            SELECT {(range ? "size," : "")} expires_at,
                CASE WHEN expires_at IS NULL OR expires_at>@read_at THEN {data} END
            FROM {from} f WHERE {Key}{Visible(settings)}{hint}
            """;
    }

    private int ContentOrdinal(NpgsqlDataReader reader, int ordinal, FileId id)
    {
        if (!Indexed) return ordinal;
        if (!reader.IsDBNull(ordinal))
        {
            DateTimeOffset expires = reader.GetDateTime(ordinal);
            if (expires <= _timeProvider.GetUtcNow()) throw new FileExpiredException(id, expires);
        }
        return ordinal + 1;
    }
}
