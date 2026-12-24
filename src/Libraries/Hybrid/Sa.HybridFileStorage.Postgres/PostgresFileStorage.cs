using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.Partitional.PostgreSql;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// pg://scope/tenant/timestamp/filename
/// </summary>
internal sealed partial class PostgresFileStorage(
    IPgDataSource dataSource,
    IPartitionManager partManager,
    PostgresFileStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, IStorageCounter
{

    private const string ScopeSql = """
        tenant_id = @tenant_id AND basket = @basket
        AND starts_with(name, @prefix) AND starts_with(id, @scheme)
        """;
    private const string FileFilter = """
        AND size BETWEEN @min_size AND @max_size
        AND (NOT @direct OR strpos(substr(name, char_length(@prefix) + 1), '/') = 0)
        """;

    // Match ASCII masks in SQL. Keep Unicode candidates for the exact .NET comparison.
    private readonly string _browseSql = $"""
        SELECT id, size FROM {Qualify(options)}
        WHERE {ScopeSql} {FileFilter}
          AND id COLLATE "C" > @after
          AND (@mask = '%' OR octet_length(name) <> char_length(name)
               OR reverse(split_part(reverse(name), '/', 1)) COLLATE "C" ILIKE @mask ESCAPE '!')
        ORDER BY id COLLATE "C" LIMIT @batch_size
        """;

    private readonly string _countSql = $"SELECT count(*) FROM {Qualify(options)} WHERE {ScopeSql} {FileFilter}";

    // One representative per folder. Each recursive step seeks beyond the previous child.
    private readonly string _childSql = $"""
        WITH RECURSIVE children AS (
            (SELECT id, name FROM {Qualify(options)} WHERE {ScopeSql}
             AND name COLLATE "C" >= @lower
             AND strpos(substr(name, char_length(@prefix) + 1), '/') > 0
             ORDER BY name COLLATE "C" LIMIT 1)
            UNION ALL
            SELECT next_child.* FROM children c CROSS JOIN LATERAL (
                SELECT f.id, f.name FROM {Qualify(options)} f WHERE {ScopeSql}
                AND f.name COLLATE "C" >= (@prefix || split_part(substr(c.name, char_length(@prefix) + 1), '/', 1) || '0')
                AND strpos(substr(f.name, char_length(@prefix) + 1), '/') > 0
                ORDER BY f.name COLLATE "C" LIMIT 1
            ) next_child
        ) SELECT id FROM children LIMIT @batch_size
        """;

    private const string InsertSql =
        """
        INSERT INTO {0} (id, name, file_ext, data, size, tenant_id, basket, created_at)
        VALUES (@id, @name, @file_ext, @data, @size, @tenant_id, @basket, @created_at)
        ON CONFLICT (id, tenant_id, basket, created_at) DO UPDATE SET
           data = EXCLUDED.data,
           size = EXCLUDED.size
        WHERE @overwrite
        """;

    // `created_at` is matched by equality: it is the value embedded in the file ID, rows only ever
    // hold the UTC-midnight stamp of their upload day, and the primary key includes it. A `>=`
    // bound could only ever match that same value, while reading as if several rows were eligible.
    private const string DeleteSql =
        """
        DELETE FROM {0}
        WHERE tenant_id = @tenant_id AND basket = @basket
          AND created_at = @timestamp AND id = @id
        """;

    private const string SelectSql =
        """
        SELECT data FROM {0}
        WHERE tenant_id = @tenant_id AND basket = @basket
          AND created_at = @timestamp AND id = @id
        """;

    private const string SelectMetadataSql =
        """
        SELECT name, tenant_id, size FROM {0}
        WHERE tenant_id = @tenant_id AND basket = @basket
          AND created_at = @timestamp AND id = @id
        """;

    // The options reach this type only via the registration extension, which calls
    // PostgresFileStorageOptions.Validate() first. That guarantees Basket, TableName and
    // StorageType are already bare words and SchemaName is a single identifier, so they are
    // used verbatim. Rewriting them here (the previous Sanitize) made the DDL registered under
    // the raw name and the queries under the rewritten one, and made StorageType disagree with
    // _schemePrefix — a file ID this storage produced could not be processed by it.
    private readonly string _partName = options.Basket;

    // The qualified name and the four statements are fixed for the lifetime of the instance, so they
    // are built once. (Field initializers cannot read another field, hence the static helper.)
    private readonly string _qualifiedTableName = Qualify(options);
    private static readonly CompositeFormat InsertSqlFormat = CompositeFormat.Parse(InsertSql);
    private static readonly CompositeFormat DeleteSqlFormat = CompositeFormat.Parse(DeleteSql);
    private static readonly CompositeFormat SelectSqlFormat = CompositeFormat.Parse(SelectSql);
    private static readonly CompositeFormat SelectMetadataSqlFormat = CompositeFormat.Parse(SelectMetadataSql);

    private readonly string _insertSql = string.Format(System.Globalization.CultureInfo.InvariantCulture, InsertSqlFormat, Qualify(options));
    private readonly string _deleteSql = string.Format(System.Globalization.CultureInfo.InvariantCulture, DeleteSqlFormat, Qualify(options));
    private readonly string _selectSql = string.Format(System.Globalization.CultureInfo.InvariantCulture, SelectSqlFormat, Qualify(options));
    private readonly string _selectMetadataSql = string.Format(System.Globalization.CultureInfo.InvariantCulture, SelectMetadataSqlFormat, Qualify(options));

    private readonly string _schemePrefix
        = $"{options.StorageType}{FileIdParser.SchemeSeparator}{options.Basket}/";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private static string Qualify(PostgresFileStorageOptions options)
        => $"\"{options.SchemaName ?? PostgresFileStorageSchema.FallbackSchema}\".\"{options.TableName}\"";

    public FileIdFormat IdFormat => FileIdFormat.WithTimestamp;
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

        // One normalised name for everything below: the column, the extension and the file ID. The
        // ID has always been built from a normalised name while the row kept the raw one, so a name
        // with a leading separator produced metadata that could not be rebuilt into its own ID — and
        // a name of separators alone produced an ID this storage could not parse back.
        string fileName = FileIdParser.NormalizeFileName(metadata.FileName);

        if (fileName.Length == 0)
        {
            throw new ArgumentException(
                "FileName must contain at least one character other than a path separator.",
                nameof(metadata));
        }

        // The column widths are part of this provider's contract, so an over-long name is rejected
        // here with a named argument error instead of surfacing as a bare PostgreSQL 22001 on the
        // insert. Length counts UTF-16 units, i.e. never fewer than the characters varchar() counts.
        if (fileName.Length > PostgresFileStorageTable.NameMaxLength)
        {
            throw new ArgumentException(
                $"FileName exceeds the maximum length of {PostgresFileStorageTable.NameMaxLength} " +
                $"characters, but was {fileName.Length}.",
                nameof(metadata));
        }

        // PostgreSQL text cannot hold a NUL byte, and the name reaches both the `name` column and the
        // file ID, so a NUL is rejected here instead of failing the insert with a bare 22021.
        if (fileName.Contains('\0'))
        {
            throw new ArgumentException(
                "FileName must not contain a NUL character.", nameof(metadata));
        }

        string fileExtension = FileIdParser.GetFileExtension(fileName);

        // Checked before any partition DDL runs: a rejected upload must not leave a table behind.
        if (fileExtension.Length > PostgresFileStorageTable.FileExtMaxLength)
        {
            throw new ArgumentException(
                $"The file extension exceeds the maximum length of " +
                $"{PostgresFileStorageTable.FileExtMaxLength} characters, but was {fileExtension.Length}.",
                nameof(metadata));
        }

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

        DateTimeOffset createdAtDay = StartOfUtcDay(_timeProvider.GetUtcNow());
        long createdAt = createdAtDay.ToUnixTimeSeconds();

        return UploadCoreAsync(
            new UploadPlan(
                metadata.TenantId,
                fileName,
                fileExtension,
                uploadSize,
                maxBytes,
                createdAt,
                createdAtDay)
            {
                Overwrite = metadata.Mode != FileWriteMode.CreateNew
            },
            fileStream,
            cancellationToken);
    }

    private async Task<StorageResult> UploadCoreAsync(
        UploadPlan plan,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        await partManager.EnsurePartsAsync(
            _qualifiedTableName,
            plan.CreatedAtDay,
            [plan.TenantId, _partName],
            cancellationToken).ConfigureAwait(false);

        string fileId = FileIdParser.FormatToFileId(
            StorageType, _partName, plan.TenantId, plan.CreatedAtDay, plan.FileName);

        var id = FileId.Parse(fileId, FileIdFormat.WithTimestamp);
        long uploadSize = plan.UploadSize;

        // A bytea parameter requires a length. Spill beyond the bounded in-memory prefix.
        Stream ms = fileStream;
        bool ownsMs = false;

        try
        {
            if (!fileStream.CanSeek)
            {
                ms = new MemoryStream();
                ownsMs = true;

                ms = await CopyToBufferAsync(fileStream, ms, plan.MaxBytes, cancellationToken).ConfigureAwait(false);
                ms.Position = 0;
                uploadSize = ms.Length;
            }

            int written = await dataSource.ExecuteNonQueryAsync(_insertSql,
            [
                  new NpgsqlParameter<string>("id", fileId)
                , new NpgsqlParameter<string>("name", plan.FileName)
                , new NpgsqlParameter<string>("file_ext", plan.FileExtension)
                , new NpgsqlParameter<Stream>("data", ms)
                // 64-bit end to end: the column is BIGINT and the parameter is long, so the recorded
                // size can never be silently truncated. (PostgreSQL caps a single bytea at 1 GB,
                // well below int.MaxValue, but the type must still match the declared column.)
                , new NpgsqlParameter<long>("size", uploadSize)
                , new NpgsqlParameter<int>("tenant_id", plan.TenantId)
                , new NpgsqlParameter<string>("basket", _partName)
                , new NpgsqlParameter<long>("created_at", plan.CreatedAt)
                , new NpgsqlParameter<bool>("overwrite", plan.Overwrite)
            ], cancellationToken).ConfigureAwait(false);
            if (written == 0) throw TransferOperation.AlreadyExists();
        }
        finally
        {
            // Only dispose the buffer we allocated — never dispose the caller's stream
            if (ownsMs)
            {
                await ms.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new StorageResult
        {
            Id = id,
            UploadedAt = _timeProvider.GetUtcNow(),
        };
    }

    /// <summary>
    /// The values <see cref="UploadAsync"/> derives and validates before the first <c>await</c>.
    /// </summary>
    /// <remarks>
    /// Argument checks belong to the non-async method so a bad argument throws synchronously
    /// instead of faulting the returned task; the async body only needs the validated values, and
    /// carrying them as one object keeps its parameter list short.
    /// </remarks>
    private readonly record struct UploadPlan(
        int TenantId,
        string FileName,
        string FileExtension,
        long UploadSize,
        long MaxBytes,
        long CreatedAt,
        DateTimeOffset CreatedAtDay)
    {
        public required bool Overwrite { get; init; }
    }

    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        EnsureWritable();

        if (!CanProcess(fileId))
            return Task.FromResult(false);

        if (!FileIdParser.TryParse(fileId, FileIdFormat.WithTimestamp, out _, out int tenantId, out long timestamp, out _))
        {
            return Task.FromResult(false);
        }

        return DeleteCoreAsync(fileId, tenantId, timestamp, cancellationToken);
    }

    private async Task<bool> DeleteCoreAsync(
        string fileId,
        int tenantId,
        long timestamp,
        CancellationToken cancellationToken)
    {
        int rowsAffected;

        try
        {
            rowsAffected = await dataSource.ExecuteNonQueryAsync(_deleteSql,
            [
                new NpgsqlParameter<int>("tenant_id", tenantId),
                new NpgsqlParameter<string>("basket", _partName),
                new NpgsqlParameter<long>("timestamp", timestamp),
                new NpgsqlParameter<string>("id", fileId)
            ], cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            // Nothing has been written here yet (no upload, no migration schedule), so there is
            // nothing to delete — the same answer as a missing row.
            return false;
        }

        return rowsAffected > 0;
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

        if (!FileIdParser.TryParse(fileId, FileIdFormat.WithTimestamp, out _, out int tenantId, out long timestamp, out _))
        {
            return Task.FromResult(false);
        }

        return DownloadCoreAsync(fileId, tenantId, timestamp, loadStream, cancellationToken);
    }

    private async Task<bool> DownloadCoreAsync(
        string fileId,
        int tenantId,
        long timestamp,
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

        await using NpgsqlCommand cmd = new(_selectSql, connection);

        cmd.Parameters.Add(new NpgsqlParameter<int>("tenant_id", tenantId));
        cmd.Parameters.Add(new NpgsqlParameter<string>("basket", _partName));
        cmd.Parameters.Add(new NpgsqlParameter<long>("timestamp", timestamp));
        cmd.Parameters.Add(new NpgsqlParameter<string>("id", fileId));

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
                .GetStreamAsync(0, cancellationToken).ConfigureAwait(false);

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

        if (!FileIdParser.TryParse(fileId, FileIdFormat.WithTimestamp, out _, out var tenantId, out var timestamp, out _))
            return Task.FromResult<FileMetadata?>(null);

        return GetMetadataCoreAsync(fileId, tenantId, timestamp, cancellationToken);
    }

    private async Task<FileMetadata?> GetMetadataCoreAsync(
        string fileId,
        int tenantId,
        long timestamp,
        CancellationToken cancellationToken)
    {
        // A well-formed file ID is not a file — the row is. Parsing alone reported metadata for a
        // deleted or never-uploaded file, and the hybrid chain reads `null` as "not here" and keeps
        // probing, so a fabricated answer would make this storage win the chain.
        List<FileMetadata> rows;

        try
        {
            rows = await dataSource.ExecuteReaderListAsync(_selectMetadataSql,
                reader => new FileMetadata
                {
                    Basket = _partName,
                    StorageType = StorageType,
                    FileName = reader.GetString(0),
                    TenantId = reader.GetInt32(1),
                    Length = reader.GetInt64(2)
                },
                [
                    new NpgsqlParameter<int>("tenant_id", tenantId),
                    new NpgsqlParameter<string>("basket", _partName),
                    new NpgsqlParameter<long>("timestamp", timestamp),
                    new NpgsqlParameter<string>("id", fileId)
                ], cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            // Nothing has been written here yet (no upload, no migration schedule): for a read, a
            // table that does not exist is the same as a missing row.
            return null;
        }

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Whether the server rejected a statement because the table (or its schema) does not exist.
    /// </summary>
    /// <remarks>
    /// The table is created by the first upload (<c>EnsureParts</c>) or by the migration schedule,
    /// so a read that runs before either is a plain "not found" — not an error. This mirrors how the
    /// partitional cache treats the same codes, and keeps the hybrid chain from seeing an exception
    /// where the honest answer is "no such file".
    /// </remarks>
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
                    spill = AccessBudget.OpenTemporary();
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

    /// <summary>
    /// The UTC midnight of <paramref name="instant"/>'s day — the stamp every row carries in
    /// <c>created_at</c> and every File ID embeds.
    /// </summary>
    /// <remarks>
    /// Built from the UTC calendar parts with an explicit zero offset. Reading
    /// <see cref="DateTimeOffset.Date"/> instead looks equivalent but returns a
    /// <see cref="DateTime"/> with <see cref="DateTimeKind.Unspecified"/>: converting that back to
    /// a <see cref="DateTimeOffset"/> re-applies the <i>machine's</i> offset, so east of UTC the
    /// stamp became 21:00 of the previous day (UTC+3) and the partitional layer — which normalises
    /// with <c>ToUniversalTime().StartOfDay()</c> — put the row in the previous day's partition.
    /// </remarks>
    internal static DateTimeOffset StartOfUtcDay(DateTimeOffset instant)
    {
        DateTime utc = instant.UtcDateTime;

        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
    }

    async IAsyncEnumerable<StorageCandidate> IFileBrowser.EnumerateAsync(StorageScan scan,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (scan.Query.View != FolderView.Folders || !scan.GroupFolders)
        {
            await foreach (var file in ReadFilesAsync(scan, ct).ConfigureAwait(false))
                yield return file;
        }
        if (scan.GroupFolders && !scan.Query.NeedsMetadata)
        {
            await foreach (var child in ReadChildrenAsync(scan, ct).ConfigureAwait(false))
                yield return child;
        }
    }

    private NpgsqlParameter[] ScopeParameters(StorageScan scan) =>
    [
        new NpgsqlParameter<int>("tenant_id", scan.TenantId),
        new NpgsqlParameter<string>("basket", _partName),
        new NpgsqlParameter<string>("prefix", scan.Prefix),
        new NpgsqlParameter<string>("scheme", _schemePrefix)
    ];

    private NpgsqlParameter[] FileParameters(StorageScan scan) =>
    [
        .. ScopeParameters(scan),
        new NpgsqlParameter<long>("min_size", scan.Query.MinBytes ?? 0),
        new NpgsqlParameter<long>("max_size", scan.Query.MaxBytes ?? long.MaxValue),
        new NpgsqlParameter<bool>("direct", scan.Query.View == FolderView.Files || scan.GroupFolders)
    ];

    async ValueTask<int?> IStorageCounter.CountAsync(StorageScan scan, CancellationToken ct)
    {
        var query = scan.Query;
        if (query.View is not (FolderView.Files or FolderView.RecursiveFiles) || query.Pattern != "*"
            || query.ContentType != null || query.ModifiedBefore != null || query.ModifiedFrom != null)
        {
            return null;
        }
        try
        {
            var rows = await dataSource.ExecuteReaderListAsync(_countSql, static row => row.GetInt64(0),
                FileParameters(scan), ct).ConfigureAwait(false);
            return checked((int)rows.Single());
        }
        catch (PostgresException ex) when (IsMissingTable(ex))
        {
            return 0;
        }
    }

    private async IAsyncEnumerable<StorageCandidate> ReadChildrenAsync(StorageScan scan, [EnumeratorCancellation] CancellationToken ct)
    {
        string lower = scan.Prefix;
        while (true)
        {
            int batch = Math.Min(256, scan.FetchSize);
            List<FileId> rows;
            try
            {
                rows = await dataSource.ExecuteReaderListAsync(_childSql,
                    static row => FileId.Parse(row.GetString(0), FileIdFormat.WithTimestamp),
                    [.. ScopeParameters(scan), new NpgsqlParameter<string>("lower", lower), new NpgsqlParameter<int>("batch_size", batch)], ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (IsMissingTable(ex))
            {
                yield break;
            }
            foreach (var id in rows)
            {
                ct.ThrowIfCancellationRequested();
                int separator = id.FileName.IndexOf('/', scan.Prefix.Length);
                lower = id.FileName[..separator] + "0";
                if (scan.MatchesPath(id.FileName)) yield return new StorageCandidate(id);
            }
            if (rows.Count < batch) yield break;
        }
    }

    private static string SqlMask(FolderQuery query)
    {
        if (query.View is FolderView.Folders or FolderView.Entries || !System.Text.Ascii.IsValid(query.Pattern)) return "%";
        return query.Pattern.Replace("!", "!!", StringComparison.Ordinal).Replace("%", "!%", StringComparison.Ordinal)
            .Replace("_", "!_", StringComparison.Ordinal).Replace('*', '%').Replace('?', '_');
    }

    private async IAsyncEnumerable<StorageCandidate> ReadFilesAsync(StorageScan scan, [EnumeratorCancellation] CancellationToken ct)
    {
        string mask = SqlMask(scan.Query);
        string after = "";
        while (true)
        {
            int fetch = Math.Min(256, scan.FetchSize);
            List<StorageCandidate> files;
            try
            {
                files = await dataSource.ExecuteReaderListAsync(_browseSql, reader =>
                {
                    var id = FileId.Parse(reader.GetString(0), FileIdFormat.WithTimestamp);
                    return new StorageCandidate(id, scan.OmitDetails ? null : new FileMetadata
                    {
                        StorageType = StorageType,
                        Basket = Basket,
                        TenantId = scan.TenantId,
                        FileName = id.FileName,
                        Length = reader.GetInt64(1)
                    });
                },
                [
                    .. FileParameters(scan),
                    new NpgsqlParameter<string>("mask", mask),
                    new NpgsqlParameter<int>("batch_size", fetch),
                    new NpgsqlParameter<string>("after", after)
                ], ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (IsMissingTable(ex))
            {
                yield break;
            }
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (scan.MatchesPath(file.Id.FileName)) yield return file;
            }
            if (files.Count < fetch) yield break;
            after = files[^1].Id.ToString();
        }
    }
}
