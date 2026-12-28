using Npgsql;
using Sa.HybridFileStorage.Providers;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage.Postgres;

internal sealed partial class PostgresFileStorage
{
    private const string ScopeSql = """
        tenant_id = @tenant_id
        AND starts_with(path, @prefix)
        """;
    private const string FileFilter = """
        AND created_at >= @cf AND created_at < @cb AND modified_at >= @mf AND modified_at < @mb
        AND size BETWEEN @min_size AND @max_size
        AND (NOT @direct OR parent_path = @parent)
        """;

    // Match ASCII masks in SQL. Keep Unicode candidates for the exact .NET comparison.
    private readonly string _browseSql = BrowseSql(options, Fields + LocatorFields(options));
    private readonly string _keysSql = BrowseSql(options, "path");
    private readonly string _basicSql = BrowseSql(options, "path,size,created_at,modified_at,version,content_type,expires_at,NULL::jsonb" + LocatorFields(options));

    private static string BrowseSql(PostgresFileStorageOptions settings, string projection) => $"""
        SELECT {projection} FROM {Qualify(settings)}
        WHERE {ScopeSql} {FileFilter}{Visible(settings)}
          AND path COLLATE "C" > @after
          AND (@mask = '%' OR octet_length(path) <> char_length(path)
               OR file_name COLLATE "C" ILIKE @mask ESCAPE '!')
        ORDER BY path COLLATE "C" LIMIT @batch_size
        """;

    private readonly string _countSql = $"SELECT count(*) FROM {Qualify(options)} WHERE {ScopeSql} {FileFilter}{Visible(options)}";

    // One representative per folder. Each recursive step seeks beyond the previous child.
    private readonly string _childSql = $"""
        WITH RECURSIVE children AS (
            (SELECT path FROM {Qualify(options)} WHERE {ScopeSql}{Visible(options)}
             AND path COLLATE "C" >= @lower
             AND strpos(substr(path, char_length(@prefix) + 1), '/') > 0
             ORDER BY path COLLATE "C" LIMIT 1)
            UNION ALL
            SELECT next_child.* FROM children c CROSS JOIN LATERAL (
                SELECT f.path FROM {Qualify(options)} f WHERE {ScopeSql}{Visible(options)}
                AND f.path COLLATE "C" >= (@prefix || split_part(substr(c.path, char_length(@prefix) + 1), '/', 1) || '0')
                AND strpos(substr(f.path, char_length(@prefix) + 1), '/') > 0
                ORDER BY f.path COLLATE "C" LIMIT 1
            ) next_child
        ) SELECT path FROM children LIMIT @batch_size
        """;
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
        .. ReadTime(),
        new NpgsqlParameter<int>("tenant_id", scan.TenantId),
        new NpgsqlParameter<string>("prefix", scan.Prefix)
    ];

    // PostgreSQL stores microseconds. Both half-open boundaries round upward.
    private static DateTime Boundary(DateTimeOffset? value, DateTime fallback)
    {
        if (!value.HasValue) return fallback;
        long ticks = value.Value.UtcTicks;
        long rounded = (ticks + 9) / 10 * 10;
        return new DateTime(Math.Min(rounded, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
    }

    private NpgsqlParameter[] FileParameters(StorageScan scan) =>
    [
        .. ScopeParameters(scan),
        new NpgsqlParameter<string>("parent", scan.Prefix.TrimEnd('/')),
        new NpgsqlParameter<DateTime>("cf", Boundary(scan.Query.CreatedFrom, DateTime.MinValue)),
        new NpgsqlParameter<DateTime>("cb", Boundary(scan.Query.CreatedBefore, DateTime.MaxValue)),
        new NpgsqlParameter<DateTime>("mf", Boundary(scan.Query.ModifiedFrom, DateTime.MinValue)),
        new NpgsqlParameter<DateTime>("mb", Boundary(scan.Query.ModifiedBefore, DateTime.MaxValue)),
        new NpgsqlParameter<long>("min_size", scan.Query.MinBytes ?? 0),
        new NpgsqlParameter<long>("max_size", scan.Query.MaxBytes ?? long.MaxValue),
        new NpgsqlParameter<bool>("direct", scan.Query.View == FolderView.Files || scan.GroupFolders)
    ];

    async ValueTask<int?> IStorageCounter.CountAsync(StorageScan scan, CancellationToken ct)
    {
        var query = scan.Query;
        if (query.View is not (FolderView.Files or FolderView.RecursiveFiles) || query.Pattern != "*"
            || query.ContentType != null)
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
                    row => MakeId(scan.TenantId, row.GetString(0)),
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

    private string ProjectionSql(StorageScan scan)
    {
        if (scan.OmitDetails) return _keysSql;
        return scan.Query.Metadata == MetadataLevel.Extended ? _browseSql : _basicSql;
    }

    private async IAsyncEnumerable<StorageCandidate> ReadFilesAsync(StorageScan scan, [EnumeratorCancellation] CancellationToken ct)
    {
        string sql = ProjectionSql(scan);
        string mask = SqlMask(scan.Query);
        string after = "";
        while (true)
        {
            int fetch = Math.Min(256, scan.FetchSize);
            List<StorageCandidate> files;
            try
            {
                files = await dataSource.ExecuteReaderListAsync(sql, reader =>
                {
                    var id = MakeId(scan.TenantId, reader.GetString(0));
                    return new StorageCandidate(id, scan.OmitDetails ? null : ReadInfo(reader, scan.TenantId));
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
            after = files[^1].Id.FileName;
        }
    }
}
