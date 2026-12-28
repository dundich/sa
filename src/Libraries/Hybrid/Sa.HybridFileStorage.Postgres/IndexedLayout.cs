using Sa.Partitional.PostgreSql;
using System.Globalization;

namespace Sa.HybridFileStorage.Postgres;

internal readonly record struct FilePlacement(DateOnly? Data, DateOnly? Meta, DateTimeOffset? MetadataExpiresAt)
{
    internal static FilePlacement For(PostgresFileStorageOptions options, DateTimeOffset now, DateTimeOffset? expires)
    {
        if (!options.Indexed) return new(null, null, expires);
        var until = options.MetadataRetention is { } retention ? retention.Deadline(now) : expires;
        if (expires == null || until < expires) until = expires;
        return new(Start(options.DataPartition, expires), Start(options.MetadataPartition, until), until);
    }

    private static DateOnly? Start(FilePartitionPeriod period, DateTimeOffset? expires)
    {
        if (expires == null || period == FilePartitionPeriod.None) return null;
        var date = DateOnly.FromDateTime(expires.Value.UtcDateTime);
        return period == FilePartitionPeriod.Month ? new DateOnly(date.Year, date.Month, 1) : date;
    }

    internal static string? Token(FilePartitionPeriod period, DateOnly? value) => period == FilePartitionPeriod.None
        ? null : value?.ToString(period == FilePartitionPeriod.Month ? "yyyyMM" : "yyyyMMdd", CultureInfo.InvariantCulture) ?? "infinity";
}

internal sealed class IndexedLayout
{
    private readonly PostgresFileStorageOptions _options;
    private readonly string _schema;
    private readonly string _index;
    private readonly string _data;
    private readonly string _meta;
    internal PartitionDdl? Data { get; }
    internal PartitionDdl? Meta { get; }
    internal static string Identity(PostgresFileStorageOptions options) => FormattableString.Invariant($"Indexed/{options.IndexPartitions}/{options.DataPartition}/{options.MetadataPartition}");

    internal IndexedLayout(PostgresFileStorageOptions options)
    {
        _options = options;
        _schema = options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema;
        _index = Name(options, "_index");
        _data = Name(options, "_data");
        _meta = Name(options, "_meta");
        Data = Range("_data", DataFields, "data_period", options.DataPartition);
        Meta = Range("_meta", MetaFields, "meta_period", options.MetadataPartition);
    }

    internal static string Name(PostgresFileStorageOptions options, string suffix)
        => $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\".\"{options.TableName}{suffix}\"";

    private static readonly string[] DataFields =
    [
        "file_key uuid NOT NULL", "tenant_id int NOT NULL", "data_period date NOT NULL",
        "expires_at timestamptz", "data bytea NOT NULL"
    ];

    private static readonly string[] MetaFields =
    [
        "file_key uuid NOT NULL", "tenant_id int NOT NULL", "meta_period date NOT NULL",
        "expires_at timestamptz", "size bigint NOT NULL", "content_type text", "metadata jsonb"
    ];

    private static readonly string[] IndexFields =
    [
        "tenant_id int NOT NULL CHECK(tenant_id>=0)", "path varchar(512) COLLATE \"C\" NOT NULL",
        "parent_path text COLLATE \"C\" GENERATED ALWAYS AS (CASE WHEN strpos(path,'/')=0 THEN '' ELSE left(path,length(path)-strpos(reverse(path),'/')) END) STORED",
        "file_name text COLLATE \"C\" GENERATED ALWAYS AS (reverse(split_part(reverse(path),'/',1))) STORED",
        "extension varchar(64) NOT NULL", "version uuid NOT NULL", "file_key uuid NOT NULL",
        "data_period date NOT NULL", "meta_period date NOT NULL",
        "created_at timestamptz NOT NULL", "modified_at timestamptz NOT NULL", "expires_at timestamptz",
        "metadata_expires_at timestamptz CHECK(metadata_expires_at IS NULL OR (expires_at IS NOT NULL AND expires_at <= metadata_expires_at))",
        "cleanup_day date GENERATED ALWAYS AS ((metadata_expires_at AT TIME ZONE 'UTC')::date) STORED"
    ];

    private PartitionDdl? Range(string suffix, string[] fields, string column, FilePartitionPeriod period)
        => period == FilePartitionPeriod.None ? null : new PartitionDdl(_schema, _options.TableName + suffix,
            table => table.AddFields(fields).PartitionByRange(column, period == FilePartitionPeriod.Day ? PgPartBy.Day : PgPartBy.Month)
                .WithRangeKey(RangeKeyType.Date));

    private string Root(string suffix, PartitionDdl? range, string[] fields)
    {
        string table = Name(_options, suffix);
        if (range == null)
        {
            return $"""
                CREATE TABLE {table} ({string.Join(",", fields)}, PRIMARY KEY(file_key));
                CREATE INDEX ON {table}(expires_at) WHERE expires_at IS NOT NULL;
                """;
        }
        return range.CreateRootSql() + $"""
            CREATE TABLE {Name(_options, suffix + "_never")} PARTITION OF {table}
                FOR VALUES FROM ('infinity') TO (MAXVALUE);
            """;
    }

    internal string CreateSql()
    {
        string catalog = _options.IndexPartitions == 0
            ? $"CREATE TABLE {_index} ({string.Join(",", IndexFields)}, PRIMARY KEY(tenant_id,path)) WITH (fillfactor=80);"
            : new PartitionDdl(_schema, _options.TableName + "_index", table => table.AddFields(IndexFields)
                .PartitionByHash(_options.IndexPartitions, "tenant_id", "path").WithFillFactor(80)).CreateRootSql();
        string discard = Name(_options, "_replace");
        return $"""
            {catalog}
            {Root("_data", Data, DataFields)}
            {Root("_meta", Meta, MetaFields)}
            CREATE INDEX ON {_index}(cleanup_day) WHERE cleanup_day IS NOT NULL;
            CREATE INDEX ON {_index}(tenant_id,created_at,path);
            {(_options.IndexFolders ? $"CREATE INDEX ON {_index}(tenant_id,parent_path,path);" : "")}
            {(_options.IndexExtension ? $"CREATE INDEX ON {_index}(tenant_id,extension,path);" : "")}
            {(_options.IndexModifiedAt ? $"CREATE INDEX ON {_index}(tenant_id,modified_at,path);" : "")}
            CREATE VIEW {PostgresFileStorage.Qualify(_options)} AS
                SELECT i.*,m.size,m.content_type,m.metadata FROM {_index} i JOIN {_meta} m
                USING (tenant_id,file_key,meta_period);
            CREATE FUNCTION {discard}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                DELETE FROM {_data} WHERE file_key=OLD.file_key AND data_period=OLD.data_period AND tenant_id=OLD.tenant_id;
                DELETE FROM {_meta} WHERE file_key=OLD.file_key AND meta_period=OLD.meta_period AND tenant_id=OLD.tenant_id;
                RETURN NULL;
            END
            $body$;
            CREATE TRIGGER sa_replace AFTER UPDATE OF file_key ON {_index}
                FOR EACH ROW WHEN (OLD.file_key IS DISTINCT FROM NEW.file_key) EXECUTE FUNCTION {discard}();
            """;
    }

    internal string EnsureSql(DateOnly? data, DateOnly? meta)
        => Create(Data, data) + Create(Meta, meta);

    private static string Create(PartitionDdl? ddl, DateOnly? date)
        => date is { } day && ddl != null ? ddl.CreateRangeSql(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))) : "";
}
