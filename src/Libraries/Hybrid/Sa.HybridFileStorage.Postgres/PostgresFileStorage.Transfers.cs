using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : INativeTransfer, IRangeSource, IResolveCandidate
{
    private IPgDataSource Database => dataSource;
    private long MaxBytes => options.MaxUploadSizeBytes;
    bool INativeTransfer.AtomicMove => true;

    async Task<StorageCandidate?> IResolveCandidate.ResolveAsync(int tenant, string path, CancellationToken ct)
    {
        var id = MakeId(tenant, path);
        var info = await GetMetadataCoreAsync(id, ct).ConfigureAwait(false);
        return info == null ? null : new StorageCandidate(id, info);
    }

    private readonly string _rangeSql = $"""
        SELECT size, substring(data from @start for @length) FROM {Qualify(options)}
        WHERE {Key}
        """;

    async Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_rangeSql, connection);
        cmd.Parameters.AddRange(Keys(id));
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
        if (move && !await _table.OwnsTableAsync(ct).ConfigureAwait(false)) throw new FileNotFoundException();
        if (target.MaxBytes > 0 && metadata.Length > target.MaxBytes) ThrowUploadTooLarge(metadata.Length.Value, target.MaxBytes);
        var now = target._timeProvider.GetUtcNow();
        var id = target.MakeId(input.TenantId, input.FileName);
        await target._table.EnsureAsync(input.TenantId, ct).ConfigureAwait(false);
        bool rename = move && source.TenantId == input.TenantId && _qualifiedTableName == target._qualifiedTableName;
        bool overwrite = input.Mode == FileWriteMode.Overwrite;
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(null, connection, tx);
        cmd.Parameters.AddRange(Keys(source));
        cmd.Parameters.AddWithValue("dest", input.TenantId);
        cmd.Parameters.AddWithValue("name", input.FileName);
        cmd.Parameters.AddWithValue("ext", FileIdParser.GetFileExtension(input.FileName));
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("version", Guid.NewGuid());
        cmd.Parameters.AddWithValue("maximum", target.MaxBytes);
        cmd.Parameters.Add(Optional("expected", NpgsqlTypes.NpgsqlDbType.Uuid, metadata.ETag == null ? null : Guid.Parse(metadata.ETag)));
        cmd.Parameters.Add(Optional("expires", NpgsqlTypes.NpgsqlDbType.TimestampTz, target.DefaultExpiry(now)));
        try
        {
            if (rename && overwrite)
            {
                cmd.CommandText = $"DELETE FROM {_qualifiedTableName} WHERE tenant_id=@dest AND path=@name";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            cmd.CommandText = TransferSql(target, rename, move, overwrite);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new IOException("Missing, oversized or changed source.");
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && !overwrite)
        {
            throw TransferOperation.AlreadyExists();
        }
        return new StorageResult { Id = id, UploadedAt = now };
    }

    private string TransferSql(PostgresFileStorage target, bool rename, bool move, bool overwrite)
    {
        const string condition = Key + " AND (@maximum <= 0 OR size <= @maximum) AND (@expected IS NULL OR version=@expected)";
        if (rename)
            return $"UPDATE {_qualifiedTableName} SET path=@name,extension=@ext,version=@version,modified_at=@now WHERE {condition}";
        const string fields = "data,size,metadata,content_type";
        string select = move ? "DELETE FROM" : $"SELECT {fields} FROM";
        string returning = move ? $"RETURNING {fields}" : "";
        string conflict = overwrite ? $"ON CONFLICT (tenant_id,path) DO UPDATE SET {Changes}" : "";
        return $"""
            WITH original AS ({select} {_qualifiedTableName} WHERE {condition} {returning})
            INSERT INTO {target._qualifiedTableName} (tenant_id,path,extension,{fields},version,created_at,modified_at,expires_at)
            SELECT @dest,@name,@ext,{fields},@version,@now,@now,@expires FROM original {conflict}
            """;
    }
}
