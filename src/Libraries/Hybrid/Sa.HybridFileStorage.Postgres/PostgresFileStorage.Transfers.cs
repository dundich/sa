using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : INativeTransfer, IRangeSource, IResolveCandidate
{
    private IPgDataSource Database => dataSource;
    private long MaxBytes => options.MaxUploadSizeBytes;
    bool INativeTransfer.AtomicMove => true;

    private readonly string _resolveSql = $"SELECT id, size FROM {Qualify(options)} WHERE {ScopeSql} AND name = @prefix LIMIT 2";

    async Task<StorageCandidate?> IResolveCandidate.ResolveAsync(int tenant, string path, CancellationToken ct)
    {
        try
        {
            var rows = await dataSource.ExecuteReaderListAsync(_resolveSql, row =>
                new StorageCandidate(FileId.Parse(row.GetString(0), FileIdFormat.WithTimestamp),
                    new FileMetadata { Basket = Basket, TenantId = tenant, StorageType = StorageType, FileName = path, Length = row.GetInt64(1) }),
                ScopeParameters(new StorageScan(tenant, path, new FolderQuery())), ct).ConfigureAwait(false);
            if (rows.Count > 1) throw new InvalidOperationException("Multiple versions match the path.");
            return rows.Count == 0 ? null : rows[0];
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            return null;
        }
    }

    private readonly string _rangeSql = $"""
        SELECT size, substring(data from @start for @length) FROM {Qualify(options)}
        WHERE tenant_id = @tenant AND basket = @basket AND created_at = @stamp AND id = @id
        """;

    async Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_rangeSql, connection);
        cmd.Parameters.AddWithValue("tenant", id.TenantId);
        cmd.Parameters.AddWithValue("basket", Basket);
        cmd.Parameters.AddWithValue("stamp", id.Timestamp!.Value);
        cmd.Parameters.AddWithValue("id", id.ToString());
        cmd.Parameters.AddWithValue("start", (int)Math.Min(int.MaxValue - 1, offset) + 1);
        cmd.Parameters.AddWithValue("length", (int)Math.Min(length, 1L << 30));
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new FileNotFoundException();
        long size = reader.GetInt64(0);
        await using var stream = await reader.GetStreamAsync(1, ct).ConfigureAwait(false);
        await consume(stream, size, ct).ConfigureAwait(false);
    }

    async Task<StorageResult?> INativeTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct)
    {
        if (destination is not PostgresFileStorage target || !ReferenceEquals(dataSource, target.Database)) return null;
        if (target.MaxBytes > 0 && metadata.Length > target.MaxBytes) ThrowUploadTooLarge(metadata.Length.Value, target.MaxBytes);
        var day = StartOfUtcDay(target._timeProvider.GetUtcNow());
        await target.EnsureDestinationAsync(input, day, ct).ConfigureAwait(false);
        var key = FileIdParser.FormatToFileId(target.StorageType, target.Basket, input.TenantId, day, input.FileName);
        var id = FileId.Parse(key, FileIdFormat.WithTimestamp);
        string select = move ? "DELETE FROM" : "SELECT data, size FROM";
        string returning = move ? "RETURNING data, size" : "";
        string conflict = input.Mode == FileWriteMode.CreateNew ? "" :
            "ON CONFLICT (id, tenant_id, basket, created_at) DO UPDATE SET data = EXCLUDED.data, size = EXCLUDED.size";
        string sql = $"""
            WITH original AS (
                {select} {_qualifiedTableName}
                WHERE id = @source AND basket = @scope AND tenant_id = @tenant AND created_at = @stamp
                AND (@maximum <= 0 OR size <= @maximum) {returning}
            )
            INSERT INTO {target._qualifiedTableName} (id, name, file_ext, data, size, tenant_id, basket, created_at)
            SELECT @id, @name, @ext, data, size, @dest, @basket, @created FROM original {conflict}
            """;
        try
        {
            int rows = await dataSource.ExecuteNonQueryAsync(sql,
            [
                new NpgsqlParameter<string>("source", source.ToString()), new NpgsqlParameter<string>("scope", Basket),
                new NpgsqlParameter<int>("tenant", source.TenantId), new NpgsqlParameter<long>("stamp", source.Timestamp!.Value),
                new NpgsqlParameter<long>("maximum", target.MaxBytes), new NpgsqlParameter<string>("id", key),
                new NpgsqlParameter<string>("name", input.FileName), new NpgsqlParameter<string>("ext", FileIdParser.GetFileExtension(input.FileName)),
                new NpgsqlParameter<int>("dest", input.TenantId), new NpgsqlParameter<string>("basket", target.Basket),
                new NpgsqlParameter<long>("created", day.ToUnixTimeSeconds())
            ], ct).ConfigureAwait(false);
            if (rows != 1) throw new IOException("Source missing or exceeds the destination size limit.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && input.Mode == FileWriteMode.CreateNew)
        {
            throw TransferOperation.AlreadyExists();
        }
        return new StorageResult { Id = id, UploadedAt = target._timeProvider.GetUtcNow() };
    }

    private async Task EnsureDestinationAsync(UploadFileInput input, DateTimeOffset day, CancellationToken ct)
        => await partManager.EnsurePartsAsync(_qualifiedTableName, day, [input.TenantId, Basket], ct).ConfigureAwait(false);
}
