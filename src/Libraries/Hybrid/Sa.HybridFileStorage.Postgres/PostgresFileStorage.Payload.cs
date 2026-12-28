namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage
{
    internal static string DataName(PostgresFileStorageOptions options)
        => options.Indexed ? IndexedLayout.Name(options, "_data") : $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\".\"{options.TableName}__data\"";

    private readonly string _payload = Payload(options);
    private readonly string? _destinationData = options.Split ? DataName(options) : null;

    private static string Payload(PostgresFileStorageOptions options) => options.Split
        ? $"(SELECT d.data FROM {DataName(options)} d WHERE d.tenant_id=@tenant_id AND d.data_period=f.data_period AND d.file_key=f.file_key)"
        : "data";

    private const string Period = "coalesce(@period,'infinity'::date)";
    private const string CatalogFields = "tenant_id,path,extension,size,content_type,metadata,version,created_at,modified_at,expires_at,file_key,data_period";
    private const string ReplaceCatalog = """
        ON CONFLICT (tenant_id,path) DO UPDATE SET size=excluded.size,content_type=excluded.content_type,
            metadata=excluded.metadata,version=excluded.version,modified_at=excluded.modified_at,
            expires_at=excluded.expires_at,file_key=excluded.file_key,data_period=excluded.data_period
        """;

    // Only the winner of the catalog write creates bytes. The deferred FK and the discard
    // trigger keep both sides of replacement in the same statement, including rollback.
    private static string SavePayload(string data, string write, bool transfer)
    {
        string source = transfer ? "o.data FROM saved s CROSS JOIN original o" : "@data FROM saved s";
        return $"""
            saved AS ({write} RETURNING tenant_id,data_period,file_key,size)
            INSERT INTO {data} (tenant_id,data_period,file_key,size,data)
            SELECT s.tenant_id,s.data_period,s.file_key,s.size,{source}
            """;
    }

    private static string UploadPayload(PostgresFileStorageOptions options, bool conditional)
    {
        if (options.Indexed) return IndexedUpload(options, conditional);
        string write = conditional ? $"""
            UPDATE {Qualify(options)} SET size=@size,file_key=@version,data_period={Period},content_type=@type,metadata=@json,
              version=@version,modified_at=@now,expires_at=@expires WHERE {Key} AND version=@expected
            """ : $"""
            INSERT INTO {Qualify(options)} ({CatalogFields})
            VALUES (@tenant_id,@path,@extension,@size,@type,@json,@version,@now,@now,@expires,@version,{Period})
            {ReplaceCatalog} WHERE @overwrite
            """;
        return "WITH " + SavePayload(DataName(options), write, false);
    }

    private string TransferPayload(string original, bool overwrite)
    {
        string write = $"""
            INSERT INTO {_qualifiedTableName} ({CatalogFields})
            SELECT @dest,@name,@ext,size,content_type,metadata,@version,@now,@now,@expires,@version,{Period}
            FROM original {(overwrite ? ReplaceCatalog : "")}
            """;
        return original + ", " + SavePayload(_destinationData ?? throw new InvalidOperationException("Missing transfer destination."), write, true);
    }
}
