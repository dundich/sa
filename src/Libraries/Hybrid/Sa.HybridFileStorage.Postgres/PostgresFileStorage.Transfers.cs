using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage : INativeTransfer, IAccessTransfer, IRangeSource
{
    private IPgDataSource Database => dataSource;
    private long MaxBytes => options.MaxUploadSizeBytes;
    bool INativeTransfer.AtomicMove => true;

    Task<bool> IFileStorage.DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
        => DownloadCoreAsync(FileId.FromPath(this, address), null, consume, cancellationToken);

    Task<bool> IFileStorage.DeleteAsync(FilePath address, CancellationToken cancellationToken)
    {
        EnsureWritable();
        return DeleteCoreAsync(FileId.FromPath(this, address), null, cancellationToken);
    }

    Task<FileMetadata?> IFileStorage.GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
        => GetMetadataCoreAsync(FileId.FromPath(this, address), cancellationToken);

    async ValueTask<StorageCandidate?> IFileBrowser.ResolveAsync(FilePath address, bool forDelete, CancellationToken ct)
    {
        var id = FileId.FromPath(this, address);
        var info = await GetMetadataCoreAsync(id, ct).ConfigureAwait(false);
        return info == null ? null : new StorageCandidate(id, info);
    }

    private readonly string _rangeSql = options.Indexed ? IndexedRead(options, false, true) : $"""
        SELECT size, substring({Payload(options)} from @start for @length) FROM {Qualify(options)} f
        WHERE {Key}
        """;

    async Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_rangeSql, connection);
        cmd.Parameters.AddRange(Keys(id));
        cmd.Parameters.AddRange(ReadTime());
        cmd.Parameters.AddWithValue("start", (int)Math.Min(int.MaxValue - 1, offset) + 1);
        cmd.Parameters.AddWithValue("length", (int)Math.Min(length, 1L << 30));
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new FileNotFoundException();
        long size = reader.GetInt64(0);
        await using var stream = await reader.GetStreamAsync(ContentOrdinal(reader, 1, id), ct).ConfigureAwait(false);
        await consume(stream, size, ct).ConfigureAwait(false);
    }

    async Task<StorageResult?> INativeTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct)
    {
        if (destination is not PostgresFileStorage target || !PgDataSourceResolver.SharesPool(dataSource, target.Database)) return null;
        return await TransferAsync(source, target, input, metadata, move, null, ct).ConfigureAwait(false);
    }

    bool IAccessTransfer.SupportsRoute(IFileStorage destination) => destination is PostgresFileStorage;

    Task<StorageResult?> IAccessTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata expected, TransferGuard guard, CancellationToken ct)
    {
        if (destination is not PostgresFileStorage target) throw new NotSupportedException();
        if (string.IsNullOrEmpty(expected.ETag)) throw new NotSupportedException("Missing source version.");
        if (guard.Move) EnsureWritable();
        target.EnsureWritable();
        return TransferAsync(source, target, input, expected, guard.Move, guard.Check, ct);
    }

    private async Task<StorageResult?> TransferAsync(FileId source, PostgresFileStorage target, UploadFileInput input,
        FileMetadata metadata, bool move, Action? beforeCommit, CancellationToken ct)
    {
        var (id, extension) = target.ValidatePath(input, nameof(input));
        if (move && !await _table.OwnsTableAsync(ct).ConfigureAwait(false)) throw new FileNotFoundException();
        if (target.MaxBytes > 0 && metadata.Length > target.MaxBytes) ThrowUploadTooLarge(metadata.Length.Value, target.MaxBytes);
        var now = target._timeProvider.GetUtcNow();
        if (source == id) throw new InvalidOperationException("Source and destination must be different.");
        bool shared = PgDataSourceResolver.SharesPool(dataSource, target.Database);
        // Provision before renting the shared connection, even with Maximum Pool Size=1.
        var expires = input.NeverExpire ? null : input.ExpiresAt?.ToUniversalTime() ?? target.DefaultExpiry(now);
        DateOnly? period = null;
        if (shared) period = await target._table.EnsureWriteAsync(input.TenantId, now, expires, ct).ConfigureAwait(false);
        bool rename = move && source.TenantId == input.TenantId && _qualifiedTableName == target._qualifiedTableName;
        bool overwrite = input.Mode == FileWriteMode.Overwrite;
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!shared)
        {
            if (!await SharesDatabaseAsync(connection, target.Database, ct).ConfigureAwait(false))
            {
                if (!move) return null;
                throw new NotSupportedException("Atomic access moves require the same PostgreSQL database and role.");
            }
            period = await target._table.EnsureWriteAsync(input.TenantId, now, expires, ct).ConfigureAwait(false);
        }
        await using var cmd = new NpgsqlCommand(null, connection, tx);
        cmd.Parameters.AddRange(Keys(source));
        cmd.Parameters.AddRange(ReadTime());
        cmd.Parameters.AddRange(target.MetadataParameters(now, expires));
        cmd.Parameters.AddWithValue("dest", input.TenantId);
        cmd.Parameters.Add(PathParameter(id, "name"));
        cmd.Parameters.AddWithValue("ext", extension);
        cmd.Parameters.AddWithValue("now", now);
        var version = Guid.NewGuid();
        cmd.Parameters.AddWithValue("version", version);
        cmd.Parameters.AddWithValue("maximum", target.MaxBytes);
        cmd.Parameters.AddWithValue("length", metadata.Length ?? -1);
        cmd.Parameters.Add(Optional("expected", NpgsqlTypes.NpgsqlDbType.Uuid, metadata.ETag == null ? null : Guid.Parse(metadata.ETag)));
        cmd.Parameters.Add(Optional("expires", NpgsqlTypes.NpgsqlDbType.TimestampTz, expires));
        cmd.Parameters.Add(Optional("period", NpgsqlTypes.NpgsqlDbType.Date, period));
        await ExecuteTransferAsync(cmd, target, (rename, move, overwrite), beforeCommit, ct).ConfigureAwait(false);
        return target.Committed(id, now, version, period, expires, rename, metadata);
    }

    private async Task ExecuteTransferAsync(NpgsqlCommand cmd, PostgresFileStorage target,
        (bool Rename, bool Move, bool Overwrite) mode, Action? beforeCommit, CancellationToken ct)
    {
        var (rename, move, overwrite) = mode;
        try
        {
            if (rename && overwrite || target.Indexed && !overwrite)
            {
                string filter = overwrite ? "" : " AND metadata_expires_at<=@now";
                cmd.CommandText = target.DeleteDestination(filter);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            cmd.CommandText = TransferSql(target, rename, move, overwrite);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new IOException("Missing, oversized or changed source.");
            if (Indexed && move && !rename)
            {
                cmd.CommandText = _deleteSql;
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    throw new IOException("Missing or changed source.");
            }
            beforeCommit?.Invoke();
            ct.ThrowIfCancellationRequested();
            await (cmd.Transaction ?? throw new InvalidOperationException("Missing transfer transaction.")).CommitAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && !overwrite)
        {
            throw StorageConflict.AlreadyExists();
        }
    }

    private string DeleteDestination(string filter) => DeleteSql(options, "tenant_id=@dest AND path=@name" + filter);

    private string TransferSql(PostgresFileStorage target, bool rename, bool move, bool overwrite)
    {
        const string condition = Key + " AND (@maximum <= 0 OR size <= @maximum) AND (@length < 0 OR size=@length) AND (@expected IS NULL OR version=@expected)";
        if (rename && Indexed)
        {
            return $"""
                UPDATE {_catalog} i SET path=@name,extension=@ext,version=@version,modified_at=@now
                WHERE {Key} AND version=(SELECT version FROM {_qualifiedTableName}
                    WHERE {condition} AND (expires_at IS NULL OR expires_at>@read_at))
                """;
        }
        if (rename)
            return $"UPDATE {_qualifiedTableName} SET path=@name,extension=@ext,version=@version,modified_at=@now WHERE {condition}";
        const string fields = "data,size,metadata,content_type";
        string projection = $"{_payload} AS data,size,metadata,content_type";
        string select = move ? "DELETE FROM" : $"SELECT {projection} FROM";
        string returning = move ? $"RETURNING {projection}" : "";
        string original = $"WITH original AS ({select} {_qualifiedTableName} f WHERE {condition} {returning})";
        if (Indexed)
        {
            original = $"""
                WITH original AS (SELECT {projection} FROM {_qualifiedTableName} f
                    WHERE {condition} AND (expires_at IS NULL OR expires_at>@read_at) {(move ? "FOR UPDATE" : "")})
                """;
        }
        if (target.Indexed) return target.IndexedTransfer(original, overwrite);
        if (target._destinationData != null) return target.TransferPayload(original, overwrite);
        string conflict = overwrite ? $"ON CONFLICT (tenant_id,path) DO UPDATE SET {Changes}" : "";
        return $"""
            {original}
            INSERT INTO {target._qualifiedTableName} (tenant_id,path,extension,{fields},version,created_at,modified_at,expires_at)
            SELECT @dest,@name,@ext,{fields},@version,@now,@now,@expires FROM original {conflict}
            """;
    }
}
