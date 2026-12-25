using Microsoft.Extensions.Logging;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Sa.Partitional.PostgreSql.Repositories;

/// <summary>
/// Executes the partition DDL of one module and reads back what the database actually has.
/// </summary>
/// <remarks>
/// Deliberately not <see cref="IDisposable"/>: the migration gate below must survive the container's
/// disposal, see <c>_migrationSemaphore</c>. CA1001 is suppressed for that single field - the
/// semaphore owns no unmanaged resource, so there is nothing to release.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The SemaphoreSlim gate must outlive the container: disposing it breaks a run that " +
                    "is still queued on it (see the field's remarks). It owns no unmanaged resource.")]
internal sealed partial class PartRepository(
    IPgDataSource dataSource,
    ISqlBuilder sqlBuilder,
    IPartTableAdopter adopter,
    // Required, not optional: the [LoggerMessage] methods dereference it, so a null logger
    // turned the first drop/migrate into a NullReferenceException.
    ILogger<PartRepository> logger, TimeProvider? clock = null, IEnumerable<IPartitionCleanupGuard>? guards = null, PartitionCleanupSettings? limits = null) : IPartRepository, Cache.IPartitionRevision, Cache.ICatalogLookup
{

    /// <summary>
    /// Serializes the DDL of this module, so two partitions are never created concurrently by it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately not <see cref="IDisposable"/> and never disposed. <see cref="SemaphoreSlim"/> owns
    /// no unmanaged resource unless <c>AvailableWaitHandle</c> is used (it is not), while disposing it
    /// does break a run that is still queued on it: the host disposes singletons on its way out, and
    /// that run would then get an <see cref="ObjectDisposedException"/> instead of finishing or
    /// waiting for its token. For the same reason the <c>finally</c> in <see cref="ExecuteDDLAsync"/>
    /// has no defensive <c>catch</c>: nothing can dispose the semaphore behind it.
    /// </para>
    /// <para>
    /// The gate is per repository, i.e. per module, not per data source: two keyed modules that share
    /// one <see cref="IPgDataSource"/> are not serialized against each other (their partition names
    /// never overlap, and the shared schema/cache DDL is idempotent).
    /// </para>
    /// </remarks>
    private readonly SemaphoreSlim _migrationSemaphore = new(1, 1);

    public Task<int> ExecuteDDLAsync(string sql, CancellationToken cancellationToken)
        => ExecuteCoreAsync(sql, true, cancellationToken);

    private DateTimeOffset RetirementLimit(ITableSettings table, DateTimeOffset requested)
    {
        if (table.Retention is not { } policy) return DateTimeOffset.MinValue;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (policy.After > now - DateTimeOffset.MinValue) return DateTimeOffset.MinValue;
        var allowed = now.Subtract(policy.After);
        return requested < allowed ? requested : allowed;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _versions = new(StringComparer.Ordinal);

    long Cache.IPartitionRevision.Version(string table) => _versions.GetValueOrDefault(table);

    private void Invalidate(string table) => _versions.AddOrUpdate(table, 1, static (_, previous) => previous + 1);

    private async Task ExecuteTableAsync(string table, string sql, CancellationToken ct)
    {
        try
        {
            await ExecuteCoreAsync(sql, false, ct).ConfigureAwait(false);
        }
        finally
        {
            Invalidate(table);
        }
    }

    private long _revision;
    long Cache.IPartitionRevision.Revision => Volatile.Read(ref _revision);

    private async Task<int> ExecuteCoreAsync(string sql, bool invalidate, CancellationToken cancellationToken)
    {
        await _migrationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PgRetryStrategy.ExecuteWithRetry(
                async t => await dataSource.ExecuteNonQueryAsync(sql, t).ConfigureAwait(false),
                cancellationToken: cancellationToken);
        }
        finally
        {
            if (invalidate) Interlocked.Increment(ref _revision);
            _migrationSemaphore.Release();
        }
    }

    public async Task<int> CreatePartAsync(
        string tableName,
        DateTimeOffset? periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default)
    {
        ISqlTableBuilder builder = sqlBuilder[tableName] ?? throw new KeyNotFoundException(tableName);

        string sql = builder.CreateSql(periodStart, partValues);

        // An adopted table is a plain table until this call converts it; creating a partition on a
        // plain table would fail, and the conversion is a no-op once it has happened.
        await adopter.EnsureAdoptedAsync(tableName, cancellationToken).ConfigureAwait(false);

        if (await ExistsAsync(builder.Settings, partValues, periodStart, cancellationToken).ConfigureAwait(false)) return 0;
        return await ExecuteCoreAsync(sql, false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(ITableSettings table, StrOrNum[] values, DateTimeOffset? date, CancellationToken ct)
    {
        if (values.Length != table.Layout.ListColumns.Count || date.HasValue != (table.Layout.Range != null)) return false;
        await using var connection = await dataSource.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT " + PartitionCatalog.Lookup(table, values, date), connection);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    public Task<int> MigrateAsync(
        DateTimeOffset[] dates,
        Func<string, Task<StrOrNum[][]>> resolve,
        CancellationToken cancellationToken = default)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(dates);
        ArgumentNullException.ThrowIfNull(resolve);

        return MigrateCoreAsync(dates, resolve, default, cancellationToken);
    }

    private async Task MeasureCreationAsync(MigrateBatch batch, CancellationToken ct)
    {
        // Only a subscriber pays for the catalog lookup. All commands are sent in one implicit transaction.
        await _migrationSemaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool created = await PgRetryStrategy.ExecuteWithRetry(async token =>
            {
                await using var connection = await dataSource.OpenDbConnectionAsync(token).ConfigureAwait(false);
                string name = SqlTemplate.QuoteLiteral(batch.Leaf);
                await using var cmd = new NpgsqlCommand($"""
                    SELECT to_regclass({name}) IS NULL AS absent;
                    {batch.Sql}
                    SELECT EXISTS(SELECT FROM pg_class WHERE oid=to_regclass({name}) AND relispartition
                        AND xmin=pg_current_xact_id_if_assigned()::xid) AS created;
                    """, connection);
                await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                bool absent = await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetBoolean(0);
                bool result = false;
                while (await reader.NextResultAsync(token).ConfigureAwait(false))
                    result = reader.GetName(0) == "created" && await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetBoolean(0);
                return absent && result;
            }, cancellationToken: ct).ConfigureAwait(false);
            if (created) PartitionTelemetry.RecordCreation(limits?.Module ?? "");
        }
        finally
        {
            Invalidate(batch.TableName);
            _migrationSemaphore.Release();
        }
    }

    private async Task<int> MigrateCoreAsync(
        DateTimeOffset[] dates,
        Func<string, Task<StrOrNum[][]>> resolve,
        MigrationWindow window,
        CancellationToken cancellationToken)
    {
        int statements = 0;
        string? failedTable = null;
        Exception? firstError = null;

        await foreach (MigrateBatch batch in sqlBuilder.MigrateSql(dates, async table =>
        {
            // Convert adopted tables before any partition DDL is generated for them: the generated
            // SQL assumes a partitioned root and never emits its CREATE TABLE in Adopt mode.
            await adopter.EnsureAdoptedAsync(table, cancellationToken).ConfigureAwait(false);

            return await resolve(table).ConfigureAwait(false);
        }, window).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (batch.Error is { } resolutionError)
            {
                // Resolving the values of this table (including the adoption step) failed. The other
                // tables still get their turn; the run as a whole fails at the end.
                LogTableMigrationFailed(resolutionError, batch.TableName);
                failedTable = batch.TableName;
                firstError ??= resolutionError;
                continue;
            }

            // The table already failed earlier in this run. The DDL is idempotent, so the next run
            // finishes the remainder; the rest of this table's statements are not attempted.
            if (string.Equals(failedTable, batch.TableName, StringComparison.Ordinal)) continue;

            try
            {
                if (PartitionTelemetry.TrackCreation && batch.Leaf != null)
                    await MeasureCreationAsync(batch, cancellationToken).ConfigureAwait(false);
                else
                    await ExecuteTableAsync(batch.TableName, batch.Sql ?? throw new InvalidOperationException("Migration batch has no SQL."), cancellationToken).ConfigureAwait(false);
                statements++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The run's own deadline (or a manual caller's token) elapsed: that is the expected
                // stop, not a broken table.
                throw;
            }
            catch (Exception ex)
            {
                LogTableMigrationFailed(ex, batch.TableName);
                failedTable = batch.TableName;
                firstError ??= ex;
            }
        }

        if (firstError is not null)
        {
            // Every table had its turn. The run as a whole is still a failure, so the scheduler's
            // error handling sees it (a real failure aborts that job), with the original stack.
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        return statements;
    }

    public Task<int> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dates);

        return MigrateCoreAsync(dates, default, cancellationToken);
    }

    internal async Task<int> MigrateCoreAsync(DateTimeOffset[] dates, MigrationWindow window, CancellationToken cancellationToken)
    {
        int i = await MigrateCoreAsync(dates, async table =>
        {
            // The built-in settings always carry a migration support; it answers an empty series
            // when no list values were configured, which MigrateSql reports by skipping the table
            // (a list-partitioned table without values has no leaf to create). Only a hand-written
            // ITableSettings may return null here.
            ISqlTableBuilder? builder = sqlBuilder[table];

            if (builder?.Settings.Migration is not { } migration) return [];

            return await migration.GetPartsAsync(cancellationToken).ConfigureAwait(false);
        }, window, cancellationToken).ConfigureAwait(false);

        return i;
    }

    public async Task<List<PartByRangeInfo>> GetPartsFromDateAsync(
        string tableName,
        DateTimeOffset fromDate,
        CancellationToken cancellationToken = default)
    {
        if (sqlBuilder[tableName] is { PartBy: null }) return [];
        string sql = sqlBuilder.SelectPartsFromDateSql(tableName);
        long unixTime = fromDate.ToUniversalTime().StartOfDay().ToUnixTimeSeconds();

        return await GetPartsWithRetry(
            sql,
            "from_date",
            unixTime,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<PartByRangeInfo>> GetPartsToDateAsync(
        string tableName,
        DateTimeOffset toDate,
        CancellationToken cancellationToken = default)
    {
        if (sqlBuilder[tableName] is { PartBy: null }) return [];
        string sql = sqlBuilder.SelectPartsToDateSql(tableName);

        // Deliberately NOT truncated to the start of the day, unlike GetPartsFromDateAsync. `to_date` in
        // the cache is the exclusive end of a partition range, and the predicate is `to_date <=
        // @to_date`: truncating the cutoff would let a retention run drop the partition that contains
        // the cutoff instant itself.
        //
        // Same retry policy as GetPartsFromDateAsync: both are the same read of the same cache table, and
        // a cleanup that gives up on one transient connection failure would silently skip a batch of
        // partitions to drop.
        return await GetPartsWithRetry(
            sql,
            "to_date",
            toDate.ToUnixTimeSeconds(),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the partition cache table, retrying only transport-level failures and treating a missing
    /// cache table as "nothing cached yet" instead of an error.
    /// </summary>
    private async Task<List<PartByRangeInfo>> GetPartsWithRetry(
        string sql,
        string parameterName,
        long unixTime,
        CancellationToken cancellationToken)
    {
        return await PgRetryStrategy.ExecuteWithRetry(
            async t =>
            {
                try
                {
                    return await dataSource.ExecuteReaderListAsync(
                        sql,
                        ReadPartInfo,
                        [new NpgsqlParameter<long>(parameterName, unixTime)], t).ConfigureAwait(false);
                }
                catch (PostgresException ex) when (UndefinedTable(ex))
                {
                    return [];
                }
            }
            , next: CanRetryByError
            , cancellationToken: cancellationToken);
    }

    private static PartByRangeInfo ReadPartInfo(NpgsqlDataReader reader)
    {
        return new PartByRangeInfo
        {
            Id = reader.GetString(0),
            LeafOid = reader.FieldCount > 5 && !reader.IsDBNull(5) ? reader.GetFieldValue<uint>(5) : null,
            RootTableName = reader.GetString(1),
            // Wrapped: the metadata is read into an array, and the snapshot it lands in must not be
            // mutable through the public `StrOrNum[]`-looking property.
            PartValues = Array.AsReadOnly(SqlTemplate.ParseStrOrNums(reader.GetString(2))),
            PartBy = PgPartBy.FromPartName(reader.GetString(3)),
            FromDate = reader.GetInt64(4).ToDateTimeOffsetFromUnixTimestamp(),
        };
    }

    private static bool CanRetryByError(Exception ex, int _ = 0)
        => PgErrorCodes.CanRetryByError(ex);

    private static bool UndefinedTable(PostgresException ex) => PgErrorCodes.IsUndefinedTable(ex);

    [LoggerMessage(
        EventId = 104,
        Level = LogLevel.Error,
        Message = "Migration of table {TableName} failed. The remaining tables of this run are still processed, then the run fails.")]
    partial void LogTableMigrationFailed(Exception exception, string tableName);

    [LoggerMessage(
        EventId = 209,
        Level = LogLevel.Information,
        Message = "Pruned {PrunedCount} empty list-level partition(s) of table {TableName}.")]
    partial void LogPrunedListParts(string tableName, int prunedCount);

    [LoggerMessage(
        EventId = 103,
        Level = LogLevel.Debug,
        Message = "No settings found for root table {RootTableName}. Skipping archiving.")]
    partial void LogSkipToArchiveIfNoSettings(string rootTableName);
}
