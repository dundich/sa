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
    ILogger<PartRepository> logger) : IPartRepository, Cache.IPartitionRevision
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

    /// <summary>
    /// SQLSTATE of "object in use" — what PostgreSQL raises when a
    /// <c>DETACH PARTITION CONCURRENTLY</c> left by an interrupted run is still pending.
    /// </summary>
    private const string ObjectInUseSqlState = "55006";

    public Task<int> ExecuteDDLAsync(string sql, CancellationToken cancellationToken)
        => ExecuteCoreAsync(sql, true, cancellationToken);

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
        DateTimeOffset periodStart,
        StrOrNum[] partValues,
        CancellationToken cancellationToken = default)
    {
        ISqlTableBuilder builder = sqlBuilder[tableName] ?? throw new KeyNotFoundException(tableName);

        // An adopted table is a plain table until this call converts it; creating a partition on a
        // plain table would fail, and the conversion is a no-op once it has happened.
        await adopter.EnsureAdoptedAsync(tableName, cancellationToken).ConfigureAwait(false);

        string sql = builder.CreateSql(periodStart, partValues);

        return await ExecuteCoreAsync(sql, false, cancellationToken).ConfigureAwait(false);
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

        return MigrateCoreAsync(dates, resolve, cancellationToken);
    }

    private async Task<int> MigrateCoreAsync(
        DateTimeOffset[] dates,
        Func<string, Task<StrOrNum[][]>> resolve,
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
        }).ConfigureAwait(false))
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
                await ExecuteDDLAsync(batch.Sql!, cancellationToken).ConfigureAwait(false);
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

        return MigrateCoreAsync(dates, cancellationToken);
    }

    private async Task<int> MigrateCoreAsync(DateTimeOffset[] dates, CancellationToken cancellationToken)
    {
        int i = await MigrateAsync(dates, async table =>
        {
            // The built-in settings always carry a migration support; it answers an empty series
            // when no list values were configured, which MigrateSql reports by skipping the table
            // (a list-partitioned table without values has no leaf to create). Only a hand-written
            // ITableSettings may return null here.
            ISqlTableBuilder? builder = sqlBuilder[table];

            if (builder?.Settings.Migration is not { } migration) return [];

            return await migration.GetPartsAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return i;
    }

    public async Task<List<PartByRangeInfo>> GetPartsFromDateAsync(
        string tableName,
        DateTimeOffset fromDate,
        CancellationToken cancellationToken = default)
    {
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
    EventId = 101,
    Level = LogLevel.Information,
    Message = "Starting to drop parts for table {TableName} up to date {ToDate}.")]
    partial void LogStartingToDrop(string tableName, DateTimeOffset toDate);

    [LoggerMessage(
        EventId = 202,
        Level = LogLevel.Information,
        Message = "Successfully dropped part with ID {PartId} from table {TableName}.")]
    partial void LogSuccessfullyDropped(string partId, string tableName);

    [LoggerMessage(
        EventId = 403,
        Level = LogLevel.Warning,
        Message = "Skip to drop part with ID {PartId}.")]
    partial void LogSkipToDrop(Exception exception, string partId);

    [LoggerMessage(
        EventId = 501,
        Level = LogLevel.Error,
        Message = "Failed to drop part with ID {PartId}.")]
    partial void LogFailedToDrop(Exception exception, string partId);


    [LoggerMessage(
        EventId = 203,
        Level = LogLevel.Information,
        Message = "Finished dropping parts. Total dropped: {DroppedCount}.")]
    partial void FinishedDropping(int droppedCount);


    [LoggerMessage(
        EventId = 102,
        Level = LogLevel.Debug,
        Message = "No settings found for root table {RootTableName}. Skipping part with ID {PartId}")]
    partial void LogSkipToDropIfNoSettings(string rootTableName, string partId);

    [LoggerMessage(
        EventId = 104,
        Level = LogLevel.Error,
        Message = "Migration of table {TableName} failed. The remaining tables of this run are still processed, then the run fails.")]
    partial void LogTableMigrationFailed(Exception exception, string tableName);

    [LoggerMessage(
        EventId = 204,
        Level = LogLevel.Information,
        Message = "Starting to archive parts for table {TableName} up to date {ToDate} into schema {ArchiveSchema}.")]
    partial void LogStartingToArchive(string tableName, DateTimeOffset toDate, string archiveSchema);

    [LoggerMessage(
        EventId = 205,
        Level = LogLevel.Information,
        Message = "Successfully archived part with ID {PartId} from table {TableName}.")]
    partial void LogSuccessfullyArchived(string partId, string tableName);

    [LoggerMessage(
        EventId = 206,
        Level = LogLevel.Information,
        Message = "Finished archiving parts. Total archived: {ArchivedCount}.")]
    partial void FinishedArchiving(int archivedCount);

    [LoggerMessage(
        EventId = 209,
        Level = LogLevel.Information,
        Message = "Pruned {PrunedCount} empty list-level partition(s) of table {TableName}.")]
    partial void LogPrunedListParts(string tableName, int prunedCount);

    [LoggerMessage(
        EventId = 407,
        Level = LogLevel.Warning,
        Message = "Skip to archive part with ID {PartId}.")]
    partial void LogSkipToArchive(Exception exception, string partId);

    [LoggerMessage(
        EventId = 408,
        Level = LogLevel.Warning,
        Message = "Part with ID {PartId} was not found in its source or archive schema; removing its stale cache row.")]
    partial void LogPartNotFound(string partId);

    [LoggerMessage(
        EventId = 409,
        Level = LogLevel.Information,
        Message = "A previous detach of part with ID {PartId} is pending; finalising it before archiving.")]
    partial void LogFinalizeDetach(string partId);

    [LoggerMessage(
        EventId = 410,
        Level = LogLevel.Warning,
        Message = "Archive target {ArchiveTable} already exists for part with ID {PartId}. The part is left in place (attached, or already detached by an interrupted run); rename or drop the archived copy to let the new one in.")]
    partial void LogArchiveTargetExists(string archiveTable, string partId);

    [LoggerMessage(
        EventId = 411,
        Level = LogLevel.Warning,
        Message = "Archived copy of part with ID {PartId} was renamed to {RenamedTable} to free the canonical archive name.")]
    partial void LogRenamedArchivedCopy(string partId, string renamedTable);

    [LoggerMessage(
        EventId = 502,
        Level = LogLevel.Error,
        Message = "Failed to archive part with ID {PartId}.")]
    partial void LogFailedToArchive(Exception exception, string partId);

    [LoggerMessage(
        EventId = 103,
        Level = LogLevel.Debug,
        Message = "No settings found for root table {RootTableName}. Skipping archiving.")]
    partial void LogSkipToArchiveIfNoSettings(string rootTableName);
}
