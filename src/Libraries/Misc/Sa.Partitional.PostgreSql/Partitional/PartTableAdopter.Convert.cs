using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartTableAdopter
{
    private async Task ConvertToPartitionedAsync(
        ISqlTableBuilder builder,
        string qualifiedTable,
        string qualifiedCache,
        CancellationToken cancellationToken)
    {
        ITableSettings settings = builder.Settings;

        await using PgTransaction tx = await dataSource.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await ExecuteAsync(tx, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0));",
            [new NpgsqlParameter<string>("key", settings.FullName)], cancellationToken).ConfigureAwait(false);

        // Re-read under the lock: another host may have converted the table while this one waited.
        TableState state = await ReadStateAsync(qualifiedTable, qualifiedCache, tx, cancellationToken).ConfigureAwait(false);

        if (state.IsPartitioned && state.CacheExists)
        {
            LogAlreadyAdopted(settings.FullName);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!state.IsPlainTable)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' changed while the adoption lock was being acquired "
                + $"(relkind = '{state.RelKind}'). Retry the migration.");
        }

        // Incoming foreign keys and dependent views follow the renamed table, so they would silently
        // keep pointing at the backup. Refusing the conversion is the only outcome that does not
        // split the application between two tables.
        await EnsureNoDependentsAsync(tx, settings, qualifiedTable, cancellationToken).ConfigureAwait(false);

        string backupBare = await BackupNameAsync(tx, settings, cancellationToken).ConfigureAwait(false);
        string qualifiedBackup = SqlTemplate.QualifiedName(settings.DatabaseSchemaName, backupBare);

        LogConverting(settings.FullName, qualifiedBackup);

        await ExecuteAsync(tx,
            $"ALTER TABLE {qualifiedTable} RENAME TO {SqlTemplate.QuoteIdentifier(backupBare)};",
            [], cancellationToken).ConfigureAwait(false);

        // The root DDL is the one normally emitted by Create mode: schema, root table, primary key,
        // optional DEFAULT partition and post-SQL hook.
        await ExecuteAsync(tx, builder.CreateRootSql(), [], cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(tx, builder.CreateCacheSql(), [], cancellationToken).ConfigureAwait(false);

        int partitions = await CreatePartitionsForExistingRowsAsync(
            tx, builder, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        await CopyRowsAsync(tx, settings, qualifiedTable, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        await ResetIdentityAsync(tx, settings, qualifiedTable, cancellationToken).ConfigureAwait(false);

        if (settings.ConversionBackup == ConversionBackupMode.Drop)
        {
            // Counts have already been verified at this point; dropping the original inside the same
            // transaction still rolls back with it if the commit fails.
            await ExecuteAsync(tx, $"DROP TABLE {qualifiedBackup};", [], cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (settings.ConversionBackup == ConversionBackupMode.Drop)
        {
            LogConvertedWithoutBackup(settings.FullName, partitions);
        }
        else
        {
            LogConverted(settings.FullName, partitions, qualifiedBackup);
        }
    }

    /// <summary>
    /// Creates the partitions that cover the rows currently held by the backup table. List levels are
    /// resolved from the data itself when the configuration does not declare migration values.
    /// </summary>
    private async Task<int> CreatePartitionsForExistingRowsAsync(
        PgTransaction tx,
        ISqlTableBuilder builder,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        ITableSettings settings = builder.Settings;

        if (settings.ListOnly)
        {
            var branches = await ReadListValues(tx, settings, qualifiedBackup, cancellationToken).ConfigureAwait(false);
            if (branches.Count > MaxPartitionsPerConversion) throw new InvalidOperationException("Too many LIST partitions.");
            foreach (var branch in branches)
                await ExecuteAsync(tx, builder.CreatePartSql(DateTimeOffset.UnixEpoch, branch), [], cancellationToken).ConfigureAwait(false);
            return branches.Count;
        }
        SourceColumns columns = await ReadColumnsAsync(tx, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        if (!columns.Types.TryGetValue(settings.PartByRangeFieldName, out string? rangeType)
            || !IsRangeTypeCompatible(settings.RangeKeyType, rangeType))
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' cannot be partitioned by range on "
                + $"'{settings.PartByRangeFieldName}': its type is '{rangeType ?? "<missing>"}', which "
                + $"does not match the configured range key '{settings.RangeKeyType}'.");
        }

        (DateTimeOffset? min, DateTimeOffset? max) = await ReadRangeBoundsAsync(tx, settings, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        // An empty table has no range to cover; the cache table created above is the adoption marker.
        if (min is null || max is null) return 0;

        List<StrOrNum[]> partValues = settings.PartByListFieldNames.Count == 0
            ? [[]]
            : await ReadListValues(tx, settings, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        if (partValues.Count == 0)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' is list-partitioned, but its rows produced no list values. "
                + "Nothing could be copied into the partitioned root.");
        }

        List<DateTimeOffset> dates = BuildDateRange(settings, min.Value, max.Value);

        // The guard above bounds the *range* dimension only; the list values multiply it. A table with
        // 100 list values over 1000 ranges would still ask for 100 000 tables inside one transaction.
        long planned = (long)partValues.Count * dates.Count;

        if (planned > MaxPartitionsPerConversion)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' would need {planned} partitions "
                + $"({partValues.Count} list value(s) x {dates.Count} range period(s)) to cover its "
                + $"rows, which is over the {MaxPartitionsPerConversion} limit. Reduce the data set, or "
                + "narrow the list-key combinations, before adopting the table.");
        }

        int created = 0;

        foreach (StrOrNum[] values in partValues)
        {
            foreach (DateTimeOffset date in dates)
            {
                // Root and cache table were created above; per-partition batches must not repeat them.
                string sql = builder.CreatePartSql(date, values);
                await ExecuteAsync(tx, sql, [], cancellationToken).ConfigureAwait(false);
                created++;
            }
        }

        return created;
    }

    private static List<DateTimeOffset> BuildDateRange(ITableSettings settings, DateTimeOffset min, DateTimeOffset max)
    {
        DateTimeOffset cursor = settings.PartBy.GetRange(min).Start;
        DateTimeOffset end = settings.PartBy.GetRange(max).End;

        List<DateTimeOffset> dates = [];

        while (cursor < end)
        {
            // Checked before the add, so the limit is the number of partitions actually created.
            if (dates.Count >= MaxPartitionsPerConversion)
            {
                throw new InvalidOperationException(
                    $"Table '{settings.FullName}' holds data covering more than {MaxPartitionsPerConversion} "
                    + "partitions. Check that the range partition column holds Unix seconds, not "
                    + "milliseconds, or reduce the data set before adopting the table.");
            }

            dates.Add(cursor);

            cursor = settings.PartBy.GetRange(cursor).End;
        }

        return dates;
    }

    /// <summary>
    /// Copies every row from the renamed original table into the partitioned root. The column list is
    /// explicit: an implicit <c>SELECT *</c> would silently rely on physical column order.
    /// </summary>
    private async Task CopyRowsAsync(
        PgTransaction tx,
        ITableSettings settings,
        string qualifiedTable,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        SourceColumns source = await ReadColumnsAsync(tx, qualifiedBackup, cancellationToken).ConfigureAwait(false);

        string[] target = settings.Fields
            .Select(field => SqlFieldName.Extract(field).ToString())
            .Where(name => name.Length > 0)
            .ToArray();

        if (target.Length == 0)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' has no declared columns to copy.");
        }

        string[] missing = target.Where(column => !source.Names.Contains(column, StringComparer.Ordinal)).ToArray();
        string[] extra = source.Names.Where(column => !target.Contains(column, StringComparer.Ordinal)).ToArray();

        if (missing.Length > 0 || extra.Length > 0)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' does not match its declared fields. "
                + $"Missing in the database: {Join(missing)}. Not declared: {Join(extra)}. "
                + "The column sets must match exactly, otherwise copying the rows would lose columns.");
        }

        string columns = string.Join(", ", target.Select(SqlTemplate.QuoteIdentifier));

        // OVERRIDING SYSTEM VALUE is only needed for GENERATED ALWAYS identity columns; emitting it
        // for a table without one is at best noise and is rejected by older servers.
        string overriding = source.HasAlwaysIdentity ? " OVERRIDING SYSTEM VALUE" : string.Empty;

        await ExecuteAsync(tx,
            $"INSERT INTO {qualifiedTable} ({columns}){overriding} SELECT {columns} FROM {qualifiedBackup};",
            [], cancellationToken).ConfigureAwait(false);

        long backupRows = await ScalarLongAsync(tx, $"SELECT count(*) FROM {qualifiedBackup};", [], cancellationToken).ConfigureAwait(false);
        long rootRows = await ScalarLongAsync(tx, $"SELECT count(*) FROM {qualifiedTable};", [], cancellationToken).ConfigureAwait(false);

        if (backupRows != rootRows)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' was not copied completely: {backupRows} row(s) in the "
                + $"original table, {rootRows} in the partitioned root. The transaction is rolled back.");
        }

        LogCopiedRows(settings.FullName, rootRows);
    }

    /// <summary>
    /// Moves the identity/serial sequence past the copied identifiers, so the next INSERT does not
    /// collide with existing rows.
    /// </summary>
    private static async Task ResetIdentityAsync(
        PgTransaction tx,
        ITableSettings settings,
        string qualifiedTable,
        CancellationToken cancellationToken)
    {
        string qualifiedName = SqlTemplate.QualifiedName(settings.DatabaseSchemaName, settings.DatabaseTableName);

        string? sequence = await ScalarStringAsync(tx,
            "SELECT pg_get_serial_sequence(@table, @column);",
            [
                new NpgsqlParameter<string>("table", qualifiedName),
                new NpgsqlParameter<string>("column", settings.IdFieldName),
            ],
            cancellationToken).ConfigureAwait(false);

        if (sequence is null) return;

        long? maxId = await ScalarLongNullableAsync(tx,
            $"SELECT max({SqlTemplate.QuoteIdentifier(settings.IdFieldName)}) FROM {qualifiedTable};",
            [], cancellationToken).ConfigureAwait(false);

        if (maxId is null) return;

        await ExecuteAsync(tx, "SELECT setval(@sequence::regclass, @value);",
            [
                new NpgsqlParameter<string>("sequence", sequence),
                new NpgsqlParameter<long>("value", maxId.Value),
            ],
            cancellationToken).ConfigureAwait(false);
    }

}
