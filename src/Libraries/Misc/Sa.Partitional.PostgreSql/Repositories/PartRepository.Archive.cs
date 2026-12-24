using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
    /// <summary>
    /// Archives the partitions of one table that are older than <paramref name="toDate"/>: detaches
    /// each from its parent and moves it — under the same name — into <paramref name="archiveSchemaName"/>,
    /// marking its metadata row as archived. Resumable: a run interrupted between any two steps is
    /// finished by the next one, and an already archived row is not returned by the placement query.
    /// </summary>
    public Task<int> ArchivePartsToDateAsync(
        string tableName,
        DateTimeOffset toDate,
        string archiveSchemaName,
        CancellationToken cancellationToken = default)
        => ArchivePartsToDateAsync(tableName, toDate, archiveSchemaName, ArchiveCollisionMode.Fail, cancellationToken);

    public async Task<int> ArchivePartsToDateAsync(
        string tableName,
        DateTimeOffset toDate,
        string archiveSchemaName,
        ArchiveCollisionMode collisionMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveSchemaName);

        ITableSettings? tableSettings = sqlBuilder[tableName]?.Settings;

        if (tableSettings is null)
        {
            LogSkipToArchiveIfNoSettings(tableName);
            return 0;
        }

        EnsureArchiveSchemaIsSeparate(tableSettings, archiveSchemaName);

        List<PartByRangeInfo> list = await GetPartsToDateAsync(tableName, toDate, cancellationToken).ConfigureAwait(false);

        LogStartingToArchive(tableName, toDate, archiveSchemaName);

        // Schema + cache column, once per table: idempotent, and it upgrades a cache table that was
        // created before archiving existed. Runs even with nothing to archive, so the schema is there
        // before the first move.
        await ExecuteDDLAsync(tableSettings.EnsureArchiveSql(archiveSchemaName), cancellationToken).ConfigureAwait(false);

        int archivedCount = 0;
        Exception? firstError = null;

        foreach (PartByRangeInfo part in list)
        {
            ITableSettings? settings = sqlBuilder[part.RootTableName]?.Settings;

            if (settings is null)
            {
                LogSkipToArchiveIfNoSettings(part.RootTableName);
                continue;
            }

            EnsureArchiveSchemaIsSeparate(settings, archiveSchemaName);

            try
            {
                if (await ArchivePartAsync(settings, part, archiveSchemaName, collisionMode, cancellationToken).ConfigureAwait(false))
                {
                    archivedCount++;
                    LogSuccessfullyArchived(part.Id, part.RootTableName);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Same rationale as DropPartsToDate: archiving is resumable, so a cancelled cleanup
                // stops here and lets the next run continue instead of failing every remaining part.
                throw;
            }
            catch (PostgresException pgErr) when (UndefinedTable(pgErr))
            {
                LogSkipToArchive(pgErr, part.Id);
            }
            catch (Exception ex)
            {
                // Same rule as DropPartsToDateAsync: keep going through the remaining partitions,
                // then report the first failure so the cleanup run is not silently successful.
                LogFailedToArchive(ex, part.Id);
                firstError ??= ex;
            }
        }

        FinishedArchiving(archivedCount);

        if (firstError is not null)
        {
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        return archivedCount;
    }

    /// <summary>
    /// Rejects an archive schema that is the table's own schema.
    /// </summary>
    /// <remarks>
    /// With both schemas equal, the partition never changes schema: every placement query sees the
    /// same live table as both the source and the archived copy. <see cref="ArchiveCollisionMode.Fail"/>
    /// then treats the source as a collision and skips every partition, while
    /// <see cref="ArchiveCollisionMode.RenameExisting"/> would rename the live partition out from
    /// under its parent and then look for it under the old name. There is no useful archive in the
    /// source schema, so the call is rejected before any DDL runs.
    /// </remarks>
    private static void EnsureArchiveSchemaIsSeparate(ITableSettings settings, string archiveSchemaName)
    {
        if (!string.Equals(archiveSchemaName, settings.DatabaseSchemaName, StringComparison.Ordinal)) return;

        throw new ArgumentException(
            $"Archive schema '{archiveSchemaName}' is the schema of table '{settings.FullName}'. "
            + "The archive schema must differ from the source schema: the partition keeps its name, "
            + "so in the same schema it would be mistaken for an already archived copy.",
            nameof(archiveSchemaName));
    }

    /// <summary>
    /// Archives a single partition, tolerating the states an interrupted run can leave behind.
    /// </summary>
    /// <returns><see langword="true"/> when the partition ends up archived; otherwise <see langword="false"/>.</returns>
    private async Task<bool> ArchivePartAsync(
        ITableSettings settings,
        PartByRangeInfo part,
        string archiveSchemaName,
        ArchiveCollisionMode collisionMode,
        CancellationToken cancellationToken)
    {
        string archiveQualified = SqlTemplate.QualifiedName(archiveSchemaName, BarePartName(part.Id));

        PartLocation location = await GetPartLocationAsync(settings, part, archiveQualified, cancellationToken).ConfigureAwait(false);

        if (location.InSource && location.InArchive)
        {
            // The archive schema already holds a table with this name (the window was archived
            // earlier, re-created by a backdated write and is due again). SET SCHEMA would fail with
            // duplicate_table *after* the detach, leaving the partition detached from its tree, so
            // the clash is handled before anything is touched.
            if (collisionMode == ArchiveCollisionMode.RenameExisting)
            {
                await RenameArchivedCopyAsync(settings, part, archiveQualified, archiveSchemaName, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                LogArchiveTargetExists(archiveQualified, part.Id);
                return false;
            }
        }

        if (!location.InSource)
        {
            if (location.InArchive)
            {
                // Moved by an earlier run that did not reach the bookkeeping: just finish that.
                await ExecuteDDLAsync(settings.MarkArchivedSql(part.Id), cancellationToken).ConfigureAwait(false);
                return true;
            }

            // The placement query proved the table exists in neither schema (dropped by hand, or a
            // conversion that never completed). Keeping the row makes every later pass warn about
            // the same ghost partition, so the stale metadata is removed instead.
            LogPartNotFound(part.Id);
            await ExecuteDDLAsync(settings.DeletePartCacheRowSql(part.Id), cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (location.Attached)
        {
            try
            {
                await ExecuteDDLAsync(settings.DetachPartSql(part.PartValues.ToArray(), part.Id, location.HasDefault), cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == ObjectInUseSqlState)
            {
                // A previous DETACH CONCURRENTLY was interrupted and is still pending: no new detach
                // of that parent is allowed until it is finalised.
                LogFinalizeDetach(part.Id);
                await ExecuteDDLAsync(settings.FinalizeDetachPartSql(part.PartValues.ToArray(), part.Id), cancellationToken).ConfigureAwait(false);
            }
        }

        await ExecuteDDLAsync(settings.ArchivePartSql(part.Id, archiveSchemaName), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Moves the already archived copy of a window out of the canonical name, so the partition that
    /// is due again can take it. The copy keeps its data under <c>{name}{separator}prev$N</c>.
    /// </summary>
    /// <remarks>
    /// The table name is not the only schema-global object: its indexes are too, and
    /// <c>ALTER TABLE … RENAME</c> leaves them under their old names. They are renamed alongside,
    /// otherwise moving the new copy into the archive schema fails with <c>42P07 relation …_pkey
    /// already exists</c>.
    /// </remarks>
    private async Task RenameArchivedCopyAsync(
        ITableSettings settings,
        PartByRangeInfo part,
        string archiveQualified,
        string archiveSchemaName,
        CancellationToken cancellationToken)
    {
        string bare = BarePartName(part.Id);

        // Read before the rename: afterwards the old table name resolves to nothing.
        List<string> indexes = await ListTableIndexes(archiveQualified, cancellationToken).ConfigureAwait(false);

        string replacement = await FreeArchivedNameAsync(settings, archiveSchemaName, bare, cancellationToken).ConfigureAwait(false);

        await ExecuteDDLAsync(SqlTemplate.RenameTableSql(archiveQualified, replacement), cancellationToken).ConfigureAwait(false);

        foreach (string index in indexes)
        {
            string indexQualified = SqlTemplate.QualifiedName(archiveSchemaName, index);
            string indexReplacement = await FreeArchivedNameAsync(settings, archiveSchemaName, index, cancellationToken)
                .ConfigureAwait(false);

            await ExecuteDDLAsync(SqlTemplate.RenameIndexSql(indexQualified, indexReplacement), cancellationToken)
                .ConfigureAwait(false);
        }

        LogRenamedArchivedCopy(part.Id, SqlTemplate.QualifiedName(archiveSchemaName, replacement));
    }

    private async Task<List<string>> ListTableIndexes(string qualifiedName, CancellationToken cancellationToken)
    {
        return await PgRetryStrategy.ExecuteWithRetry(
            async t => await dataSource.ExecuteReaderListAsync(
                SqlTemplate.ListTableIndexesSql(),
                static reader => reader.GetString(0),
                [new NpgsqlParameter<string>("table", qualifiedName)],
                t).ConfigureAwait(false),
            next: CanRetryByError,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds a free <c>{name}{separator}prev$N</c> name in the archive schema.
    /// </summary>
    private async Task<string> FreeArchivedNameAsync(
        ITableSettings settings,
        string archiveSchemaName,
        string bareName,
        CancellationToken cancellationToken)
    {
        for (int i = 1; ; i++)
        {
            string suffix = $"{settings.SqlPartSeparator}prev${i.ToString(CultureInfo.InvariantCulture)}";
            string candidate = SqlTemplate.TrimIdentifier(
                bareName, SqlTemplate.MaxIdentifierBytes - Encoding.UTF8.GetByteCount(suffix)) + suffix;

            if (!await TableExistsAsync(SqlTemplate.QualifiedName(archiveSchemaName, candidate), cancellationToken)
                .ConfigureAwait(false))
            {
                return candidate;
            }
        }
    }

    private async Task<bool> TableExistsAsync(string qualifiedName, CancellationToken cancellationToken)
    {
        List<bool> rows = await PgRetryStrategy.ExecuteWithRetry(
            async t => await dataSource.ExecuteReaderListAsync(
                SqlTemplate.TableExistsSql(qualifiedName),
                static reader => reader.GetBoolean(0),
                t).ConfigureAwait(false),
            next: CanRetryByError,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 && rows[0];
    }

    /// <summary>
    /// Reads where a partition currently is (its source schema, the archive schema) and whether it is
    /// still attached to its parent.
    /// </summary>
    private async Task<PartLocation> GetPartLocationAsync(
        ITableSettings settings,
        PartByRangeInfo part,
        string archiveQualifiedName,
        CancellationToken cancellationToken)
    {
        // The leaf hangs off its immediate list parent (values only, no range suffix), which is the
        // root table itself for a range-only table.
        string parentQualified = settings.GetQualifiedTableName(part.PartValues.ToArray());

        string sql = SqlTemplate.PartStateSql(part.Id, archiveQualifiedName, parentQualified);

        List<PartLocation> rows = await PgRetryStrategy.ExecuteWithRetry(
            async t => await dataSource.ExecuteReaderListAsync(
                sql,
                static reader => new PartLocation(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3)),
                t).ConfigureAwait(false),
            next: CanRetryByError,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 ? rows[0] : default;
    }

    /// <summary>
    /// Extracts the bare table name from a qualified, quoted partition identifier
    /// (<c>"public"."events__y2026m06d26"</c> becomes <c>events__y2026m06d26</c>).
    /// </summary>
    private static string BarePartName(string qualifiedPartName)
        => SqlTemplate.TrySplitQualifiedName(qualifiedPartName, out string[] parts)
            ? parts[^1]
            : qualifiedPartName.Trim('"');

    /// <summary>
    /// Where an archive pass currently finds a partition.
    /// </summary>
    /// <param name="InSource">The table still exists in its original (source) schema.</param>
    /// <param name="InArchive">The table already exists in the archive schema.</param>
    /// <param name="Attached">The table is still attached to its parent.</param>
    /// <param name="HasDefault">The immediate parent has a default partition.</param>
    private readonly record struct PartLocation(bool InSource, bool InArchive, bool Attached, bool HasDefault);

    /// <summary>
    /// One intermediate list level of a root table, as read from the catalog.
    /// </summary>
    /// <param name="SchemaName">The schema the partition lives in.</param>
    /// <param name="BareName">The table name without the schema.</param>
    /// <param name="Depth">The nesting depth (1 for the outermost list level).</param>
    private readonly record struct ListPartition(string SchemaName, string BareName, int Depth);

}
