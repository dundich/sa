using Npgsql;
using NpgsqlTypes;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// pg://scope/tenant/filename
/// </summary>
internal sealed partial class PostgresFileStorage(
    IPgDataSource dataSource,
    PostgresFileStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, IStorageCounter, IVersionedStorage
{

    private const string Fields = "path,size,created_at,modified_at,version,content_type,expires_at,metadata";
    private const string Key = "tenant_id=@tenant_id AND path=@path";
    private const string Changes = """
        size=excluded.size, data=excluded.data, content_type=excluded.content_type,
        version=excluded.version, metadata=excluded.metadata, modified_at=excluded.modified_at, expires_at=excluded.expires_at
        """;
    private readonly PostgresFileStorageTable _table = new(dataSource, options);
    private readonly string _qualifiedTableName = Qualify(options);
    private readonly string _insertSql = options.Split ? UploadPayload(options, false) : $"""
        INSERT INTO {Qualify(options)} (tenant_id,path,extension,size,data,content_type,metadata,version,created_at,modified_at,expires_at)
        VALUES (@tenant_id,@path,@extension,@size,@data,@type,@json,@version,@now,@now,@expires)
        ON CONFLICT (tenant_id,path) DO UPDATE SET {Changes} WHERE @overwrite
        """;
    private readonly string _updateSql = options.Split ? UploadPayload(options, true) : $"""
        UPDATE {Qualify(options)} SET size=@size,data=@data,content_type=@type,metadata=@json,
          version=@version,modified_at=@now,expires_at=@expires WHERE {Key} AND version=@expected
        """;
    private readonly string _deleteSql = DeleteSql(options, Key + " AND (@expected IS NULL OR version=@expected)");
    private readonly string _selectSql = options.Indexed ? IndexedRead(options, false, false) : $"SELECT {Payload(options)} FROM {Qualify(options)} f WHERE {Key}";
    private readonly string _selectMetadataSql = $"SELECT {Fields}{LocatorFields(options)} FROM {Qualify(options)} WHERE {Key}{Visible(options)}";

    private readonly string _schemePrefix
        = $"{options.StorageType}{FileIdParser.SchemeSeparator}{options.Basket}/";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    internal static string Qualify(PostgresFileStorageOptions options)
        => $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\".\"{options.TableName}\"";

    public FileIdFormat IdFormat => FileIdFormat.WithoutTimestamp;
    public StorageCapabilities Capabilities => StorageCapabilities.NativeCopy | StorageCapabilities.RangeRead | StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete | StorageCapabilities.CreateNew);
    public string StorageType => options.StorageType;

    public bool IsReadOnly => options.IsReadOnly;

    public string Basket => options.Basket;


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureWritable()
    {
        if (IsReadOnly)
        {
            HybridFileStorageThrowHelper.ThrowWritableException();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanProcess(string? fileId)
    {
        // The prefix already carries the basket (`pg://share/`), so a storage only claims file IDs
        // of its own scheme *and* basket — two registrations over one scheme never fight over an ID.
        // Anything else (another scheme, a sibling basket such as `share2`, an empty string) is not
        // this storage's, and the hybrid chain keeps probing.
        return !string.IsNullOrEmpty(fileId)
            && fileId.AsSpan().StartsWith(_schemePrefix.AsSpan(), StringComparison.Ordinal);
    }

    public Task<StorageResult> UploadAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        // The argument checks run before the read-only guard: a caller that passed no stream should
        // learn about the bad argument, not about the storage's mode. They also stay on the
        // non-async path, so a bad argument reaches the caller as a synchronous throw instead of
        // being captured in the returned task.
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(fileStream);
        EnsureWritable();

        metadata.Validate();
        metadata = metadata.Prepare();

        var (id, fileExtension) = ValidatePath(metadata, nameof(metadata));

        // A seekable stream knows its size up front, so an oversized upload is rejected before any
        // partition DDL runs. A non-seekable one is measured while it is buffered (see below). The
        // remainder is what gets stored: the caller's current position is respected, exactly like the
        // filesystem provider does it.
        long maxBytes = options.MaxUploadSizeBytes;
        long uploadSize = fileStream.CanSeek
            ? Math.Max(0, fileStream.Length - fileStream.Position)
            : 0;

        if (maxBytes > 0 && fileStream.CanSeek && uploadSize > maxBytes)
        {
            ThrowUploadTooLarge(uploadSize, maxBytes);
        }

        return UploadCoreAsync(metadata, fileStream, id, fileExtension, uploadSize, cancellationToken);
    }

    private (FileId Id, string Extension) ValidatePath(UploadFileInput input, string parameter)
    {
        // Use the same key for the path column, the extension and the returned FileId.
        string? normalized = input.Address.HasValue ? null : FileIdParser.NormalizeFileName(input.FileName);
        var fileName = input.Address is { } key ? key.PathSpan : normalized.AsSpan();
        if (fileName.Length == 0)
        {
            throw new ArgumentException(
                "FileName must contain at least one character other than a path separator.", parameter);
        }

        // The column widths are part of this provider's contract, so an over-long name is rejected
        // here with a named argument error instead of surfacing as a bare PostgreSQL 22001 on the
        // insert. Length counts UTF-16 units, i.e. never fewer than the characters varchar() counts.
        if (fileName.Length > PostgresFileStorageTable.NameMaxLength)
        {
            throw new ArgumentException(
                $"FileName exceeds the maximum length of {PostgresFileStorageTable.NameMaxLength} " +
                $"characters, but was {fileName.Length}.",
                parameter);
        }

        // PostgreSQL text cannot hold a NUL byte, and the name reaches both the `path` column and the
        // file ID, so a NUL is rejected here instead of failing the insert with a bare 22021.
        if (fileName.Contains('\0'))
        {
            throw new ArgumentException(
                "FileName must not contain a NUL character.", parameter);
        }

        string fileExtension = Path.GetExtension(fileName).TrimStart('.').ToString().ToLowerInvariant();

        // Checked before any partition DDL runs: a rejected upload must not leave a table behind.
        if (fileExtension.Length > PostgresFileStorageTable.FileExtMaxLength)
        {
            throw new ArgumentException(
                $"The file extension exceeds the maximum length of " +
                $"{PostgresFileStorageTable.FileExtMaxLength} characters, but was {fileExtension.Length}.",
                parameter);
        }

        var id = input.Address is { } address ? FileId.FromPath(this, address) : MakeId(input.TenantId, normalized!);
        return (id, fileExtension);
    }

    private FileId MakeId(int tenant, string path)
        => FileId.Parse(FileIdParser.FormatToFileId(StorageType, Basket, tenant, path));

    private DateTimeOffset? DefaultExpiry(DateTimeOffset now) => options.DataRetention is { } retention
        ? retention.Deadline(now) : options.ExpireDays == 0 ? null : now.AddDays(options.ExpireDays);

    private static NpgsqlParameter Optional(string key, NpgsqlDbType type, object? value)
        => new(key, type) { Value = value ?? DBNull.Value };

    private async Task<StorageResult> UploadCoreAsync(UploadFileInput plan, Stream fileStream, FileId id,
        string extension, long uploadSize, CancellationToken cancellationToken)
    {
        Guid? expected = plan.IfMatch == null ? null : Guid.Parse(plan.IfMatch);
        var now = _timeProvider.GetUtcNow();
        var expires = plan.NeverExpire ? null : plan.ExpiresAt?.ToUniversalTime() ?? DefaultExpiry(now);
        var version = Guid.NewGuid();
        var period = await _table.EnsureWriteAsync(plan.TenantId, now, expires, cancellationToken).ConfigureAwait(false);
        Stream ms = fileStream;
        bool ownsMs = false;

        try
        {
            if (!fileStream.CanSeek)
            {
                ms = new MemoryStream();
                ownsMs = true;

                ms = await CopyToBufferAsync(fileStream, ms, options.MaxUploadSizeBytes, cancellationToken).ConfigureAwait(false);
                ms.Position = 0;
                uploadSize = ms.Length;
            }

            int written = await dataSource.ExecuteNonQueryAsync(expected == null ? _insertSql : _updateSql,
            [
                PathParameter(id),
                new NpgsqlParameter<string>("extension", extension),
                new NpgsqlParameter<Stream>("data", ms),
                new NpgsqlParameter<long>("size", uploadSize),
                new NpgsqlParameter<int>("tenant_id", plan.TenantId),
                new NpgsqlParameter<DateTimeOffset>("now", now),
                new NpgsqlParameter<Guid>("version", version),
                .. MetadataParameters(now, expires),
                Optional("type", NpgsqlDbType.Text, plan.ContentType),
                Optional("json", NpgsqlDbType.Jsonb, plan.MetadataJson),
                Optional("expected", NpgsqlDbType.Uuid, expected),
                Optional("period", NpgsqlDbType.Date, period),
                Optional("expires", NpgsqlDbType.TimestampTz, expires),
                new NpgsqlParameter<bool>("overwrite", plan.Mode != FileWriteMode.CreateNew)
            ], cancellationToken).ConfigureAwait(false);
            if (written == 0 && expected != null) throw new IOException("Missing file or changed version.");
            if (written == 0) throw StorageConflict.AlreadyExists();
        }
        finally
        {
            // Only dispose the buffer we allocated — never dispose the caller's stream
            if (ownsMs)
            {
                await ms.DisposeAsync().ConfigureAwait(false);
            }
        }

        return Committed(id, Indexed ? now : _timeProvider.GetUtcNow(), version, period, expires);
    }

    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        EnsureWritable();
        return CanProcess(fileId) && FileId.TryParse(fileId, out var id)
            ? DeleteCoreAsync(id, null, cancellationToken) : Task.FromResult(false);
    }

    Task<bool> IVersionedStorage.DeleteVersionAsync(FileId id, string tag, CancellationToken ct)
    {
        EnsureWritable();
        return DeleteCoreAsync(id, Guid.Parse(tag), ct);
    }

    internal static NpgsqlParameter<ReadOnlyMemory<char>> PathParameter(FileId id, string name = "path")
        => new(name, NpgsqlDbType.Text) { TypedValue = id.Address?.PathMemory ?? id.FileName.AsMemory() };

    private static NpgsqlParameter[] Keys(FileId id) =>
        [new NpgsqlParameter<int>("tenant_id", id.TenantId), PathParameter(id)];

    private async Task<bool> DeleteCoreAsync(FileId id, Guid? expected, CancellationToken ct)
    {
        try
        {
            if (!await _table.OwnsTableAsync(ct).ConfigureAwait(false)) return false;
            return await dataSource.ExecuteNonQueryAsync(_deleteSql,
                [.. Keys(id), Optional("expected", NpgsqlDbType.Uuid, expected)], ct).ConfigureAwait(false) > 0;
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            return false;
        }
    }

    public Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(loadStream);

        if (!CanProcess(fileId))
            return Task.FromResult(false);

        return FileId.TryParse(fileId, out var id)
            ? DownloadCoreAsync(id, null, loadStream, cancellationToken) : Task.FromResult(false);
    }

    private async Task<bool> DownloadCoreAsync(FileId id, PayloadHint? hint,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        // The connection is opened directly instead of going through
        // IPgDataSource.ExecuteReader: that takes a synchronous Action, so an `async` callback
        // there compiles to `async void` — DownloadAsync would return before the consumer finished
        // and a failure inside its callback would be unobservable. A row's bytea can only be
        // streamed while its reader is open, so the whole read has to be awaited in one place.
        await using NpgsqlConnection connection = await dataSource
            .OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using NpgsqlCommand cmd = new(hint.HasValue ? _locatedSql : _selectSql, connection);

        cmd.Parameters.AddRange(Keys(id));
        cmd.Parameters.AddRange(ReadTime());
        if (hint is { } location) BindHint(cmd, location);

        NpgsqlDataReader reader;

        try
        {
            reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            // Nothing has been written here yet (no upload, no migration schedule): for a read, a
            // table that does not exist is the same as a missing row.
            return false;
        }

        await using (reader)
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            await using Stream stream = await reader
                .GetStreamAsync(ContentOrdinal(reader, 0, id), cancellationToken).ConfigureAwait(false);

            await loadStream(stream, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public Task<FileMetadata?> GetMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);

        if (!CanProcess(fileId))
            return Task.FromResult<FileMetadata?>(null);

        return FileId.TryParse(fileId, out var id)
            ? GetMetadataCoreAsync(id, cancellationToken) : Task.FromResult<FileMetadata?>(null);
    }

    private static DateTimeOffset? OptionalTime(System.Data.Common.DbDataReader row, int ordinal)
        => row.IsDBNull(ordinal) ? null : row.GetDateTime(ordinal);

    private FileMetadata ReadInfo(System.Data.Common.DbDataReader row, FileId id) => new(id)
    {
        Length = row.GetInt64(1),
        CreatedAt = row.GetDateTime(2),
        LastModifiedAt = row.GetDateTime(3),
        ETag = row.GetGuid(4).ToString("D"),
        ContentType = row.IsDBNull(5) ? null : row.GetString(5),
        ExpiresAt = OptionalTime(row, 6),
        MetadataExpiresAt = OptionalTime(row, Indexed ? 10 : 6),
        IsExpired = Indexed && OptionalTime(row, 6) <= _timeProvider.GetUtcNow(),
        MetadataJson = row.IsDBNull(7) ? null : row.GetString(7),
        Locator = options.Split ? ReadLocation(row) : null
    };

    private Task<FileMetadata?> GetMetadataCoreAsync(FileId id, CancellationToken ct)
        => ReadMetadataAsync(id, null, ct);

    private async Task<FileMetadata?> ReadMetadataAsync(FileId id, PayloadHint? hint, CancellationToken ct)
    {
        try
        {
            NpgsqlParameter[] parameters = hint is { } location
                ? [.. Keys(id), .. ReadTime(), new NpgsqlParameter<Guid>("file_key", location.Key), Optional("period", NpgsqlDbType.Date, location.Period)]
                : Indexed ? [.. Keys(id), .. ReadTime()] : Keys(id);
            var rows = await dataSource.ExecuteReaderListAsync(hint.HasValue ? _locatedMetadataSql! : _selectMetadataSql,
                reader => ReadInfo(reader, id), parameters, ct).ConfigureAwait(false);
            return rows.SingleOrDefault();
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            return null;
        }
    }

    private static bool IsMissingTable(PostgresException ex)
        => ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName;

    /// <summary>
    /// Copies a non-seekable source into the buffer, enforcing <paramref name="maxBytes"/> while it
    /// reads: the size of such a stream is unknown up front, and buffering it unbounded is an
    /// unbounded allocation.
    /// </summary>
    private static async Task<Stream> CopyToBufferAsync(
        Stream source,
        Stream target,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        Stream? spill = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);

        try
        {
            long total = 0;
            int read;

            while ((read = await source
                       .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                       .ConfigureAwait(false)) > 0)
            {
                total += read;

                if (maxBytes > 0 && total > maxBytes)
                {
                    ThrowUploadTooLarge(total, maxBytes);
                }

                if (spill == null && total > 1024 * 1024)
                {
                    spill = ProviderStreams.OpenTemporary();
                    target.Position = 0;
                    await target.CopyToAsync(spill, cancellationToken).ConfigureAwait(false);
                    await target.DisposeAsync().ConfigureAwait(false);
                    target = spill;
                }
                await target
                    .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
            }
            return target;
        }
        catch
        {
            if (spill != null) await spill.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [DoesNotReturn]
    private static void ThrowUploadTooLarge(long size, long maxBytes)
        => throw new InvalidOperationException(
            $"The upload is at least {size} bytes, which exceeds the configured " +
            $"{nameof(PostgresFileStorageOptions.MaxUploadSizeBytes)} ({maxBytes}).");
}
