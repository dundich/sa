using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Runtime.ExceptionServices;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
    public async Task<int> DropPartsToDateAsync(
        string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
    {
        int droppedCount = 0;
        Exception? firstError = null;
        List<PartByRangeInfo> list = await GetPartsToDateAsync(tableName, toDate, cancellationToken).ConfigureAwait(false);

        LogStartingToDrop(tableName, toDate);

        foreach (PartByRangeInfo part in list)
        {
            ITableSettings? settings = sqlBuilder[part.RootTableName]?.Settings;

            if (settings != null)
            {
                string sql = settings.DropPartSql(part.Id);
                try
                {
                    await ExecuteDDLAsync(sql, cancellationToken).ConfigureAwait(false);
                    droppedCount++;
                    LogSuccessfullyDropped(part.Id, part.RootTableName);
                }
                catch (PostgresException pgErr) when (UndefinedTable(pgErr))
                {
                    LogSkipToDrop(pgErr, part.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Dropping is idempotent (DROP TABLE IF EXISTS + a DELETE ... WHERE id =), so a
                    // cancelled cleanup can simply stop and let the next run continue. Swallowing the
                    // cancellation here instead would keep the loop spinning over every remaining
                    // partition, failing each one, and then report a completed scan.
                    throw;
                }
                catch (Exception ex)
                {
                    // One bad partition must not starve the rest, but the run as a whole still
                    // fails: swallowing every drop error made a cleanup with a broken DDL look
                    // like a successful, empty run. Mirrors MigrateAsync.
                    LogFailedToDrop(ex, part.Id);
                    firstError ??= ex;
                }
            }
            else
            {
                LogSkipToDropIfNoSettings(part.RootTableName, part.Id);
            }
        }

        FinishedDropping(droppedCount);

        if (firstError is not null)
        {
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        return droppedCount;
    }

    /// <summary>
    /// Drops list-level partitions of <paramref name="tableName"/> whose whole subtree is empty.
    /// </summary>
    /// <remarks>
    /// The value path is parsed back from the partition name (<c>{root}{sep}{v1}{sep}{v2}…</c>). A name
    /// produced by <see cref="ITableBuilder.WithLongPartitionName"/> no longer carries the values, so it
    /// cannot be matched by value: a name whose segment count does not match its nesting depth is left
    /// alone, and the one shape that survives that check (a one-level branch renamed to a single
    /// segment) is compared against the names the migration declares, with the callback applied. A
    /// renamed branch the migration declares is therefore never pruned; one it does not declare is
    /// pruned like any other unknown value whose whole subtree is empty.
    /// </remarks>
    public async Task<int> PruneEmptyListPartsAsync(string tableName, CancellationToken cancellationToken = default)
    {
        ITableSettings? settings = sqlBuilder[tableName]?.Settings;

        // Only a list-partitioned table has intermediate partitions to prune.
        if (settings is null || settings.PartByListFieldNames.Count == 0) return 0;

        string qualifiedRoot = SqlTemplate.QualifiedName(settings.DatabaseSchemaName, settings.DatabaseTableName);

        // Resolved once, and only for this table: a branch the migration creates must never be pruned,
        // otherwise the cleanup and the next migration tick would fight over it. A hand-written
        // ITableSettings may answer null, which reads as "no declared values" (see ITableSettings).
        StrOrNum[][] declaredValues = settings.Migration is { } migration
            ? await migration.GetPartsAsync(cancellationToken).ConfigureAwait(false)
            : [];

        List<string[]> declared = [.. declaredValues.Select(branch => branch.Select(value => value.ToString()).ToArray())];

        List<ListPartition> parts = await PgRetryStrategy.ExecuteWithRetry(
            async t => await dataSource.ExecuteReaderListAsync(
                SqlTemplate.ListListPartitionsSql(),
                static reader => new ListPartition(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)),
                [new NpgsqlParameter<string>("root", qualifiedRoot)],
                t).ConfigureAwait(false),
            next: CanRetryByError,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string namePrefix = settings.DatabaseTableName + settings.SqlPartSeparator;
        int pruned = 0;

        foreach (ListPartition part in parts)
        {
            if (!IsPruneCandidate(settings, part, namePrefix, declared, declaredValues)) continue;

            if (await TryDropEmptyPartAsync(settings, part, cancellationToken).ConfigureAwait(false)) pruned++;
        }

        if (pruned > 0)
        {
            LogPrunedListParts(tableName, pruned);
        }

        return pruned;
    }

    /// <summary>
    /// Reports whether a listed list-level partition is an unknown branch that the cleanup may drop:
    /// its name has the library's regular shape and neither the migration's declared values nor the
    /// overflow callback recognize it.
    /// </summary>
    private static bool IsPruneCandidate(
        ITableSettings settings,
        ListPartition part,
        string namePrefix,
        List<string[]> declared,
        StrOrNum[][] declaredValues)
    {
        if (!part.BareName.StartsWith(namePrefix, StringComparison.Ordinal)) return false;

        string[] path = part.BareName[namePrefix.Length..].Split(settings.SqlPartSeparator);

        // A depth that does not match the number of name segments means the name is not the
        // library's regular form (e.g. a WithLongPartitionName replacement): leave it alone.
        if (path.Length != part.Depth) return false;

        if (IsDeclared(path, declared)) return false;

        // The depth check does not catch a WithLongPartitionName replacement of a *one-level*
        // list: that renamed parent also has a single name segment, so it looks exactly like a
        // regular parent for an unknown value. Compare the name against the ones the migration
        // declares (overflow callback applied), so a renamed declared branch is not dropped just
        // for the next tick to recreate it.
        if (settings.LongPartitionName is not null
            && IsRenamedDeclared(settings, part.BareName, declaredValues))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Drops <paramref name="part"/> when its subtree holds no rows.
    /// </summary>
    /// <returns><see langword="true"/> when the partition was dropped by this call.</returns>
    private async Task<bool> TryDropEmptyPartAsync(ITableSettings settings, ListPartition part, CancellationToken cancellationToken)
    {
        string qualified = SqlTemplate.QualifiedName(part.SchemaName, part.BareName);

        // Serialize with the rest of the module's DDL: the transaction bypasses ExecuteDDLAsync
        // (it owns one connection and commits the check and the drop together), so it has to take
        // the same gate explicitly or migration/archive/retention can interleave with it.
        await _migrationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A fresh transaction per attempt: a retry after a transport failure must not reuse the
            // lock or the snapshot of the failed attempt.
            return await PgRetryStrategy.ExecuteWithRetry(
                async t => await TryDropEmptyPartCoreAsync(settings, qualified, t).ConfigureAwait(false),
                next: CanRetryByError,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _migrationSemaphore.Release();
        }
    }

    /// <summary>
    /// Checks that the partition's subtree is empty and drops it, under one lock.
    /// </summary>
    /// <remarks>
    /// The emptiness check and the <c>DROP</c> share a transaction that starts with an
    /// <c>ACCESS EXCLUSIVE</c> lock on the partition. The lock covers the subtree of a partitioned
    /// parent and blocks every insert that routes through it, so a row committed between the two
    /// statements can no longer be missed by the check (a committed row is visible after the lock is
    /// granted) and deleted together with the table. Without it, a row that arrived in that window
    /// was silently lost.
    /// </remarks>
    private async Task<bool> TryDropEmptyPartCoreAsync(ITableSettings settings, string qualifiedName, CancellationToken cancellationToken)
    {
        try
        {
            await using PgTransaction tx = await dataSource.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await ExecuteInTransactionAsync(
                tx, $"LOCK TABLE {qualifiedName} IN ACCESS EXCLUSIVE MODE;", cancellationToken).ConfigureAwait(false);

            // Runs under the lock, so an insert either committed before it (and is seen here) or is
            // still waiting for the lock (and therefore waits for the DROP as well).
            if (await ScalarBoolInTransactionAsync(
                tx, SqlTemplate.TableHasRowsSql(qualifiedName), cancellationToken).ConfigureAwait(false))
            {
                // Disposing the transaction rolls back the no-op unit of work and releases the lock.
                return false;
            }

            await ExecuteInTransactionAsync(
                tx, settings.DeleteSubtreeMetadataSql(qualifiedName), cancellationToken).ConfigureAwait(false);
            await ExecuteInTransactionAsync(
                tx, SqlTemplate.DropTableSql(qualifiedName), cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _revision);

            return true;
        }
        catch (PostgresException pgErr) when (UndefinedTable(pgErr))
        {
            // Dropped between the listing and the lock (by hand or by another run).
            return false;
        }
    }

    /// <summary>
    /// Reports whether <paramref name="path"/> is a prefix of any branch the table's migration
    /// declares, i.e. whether the branch would be re-created by the next migration tick.
    /// </summary>
    private static bool IsDeclared(string[] path, List<string[]> declared)
    {
        foreach (string[] branch in declared)
        {
            if (branch.Length < path.Length) continue;

            bool match = true;

            for (int i = 0; i < path.Length; i++)
            {
                if (!string.Equals(branch[i], path[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match) return true;
        }

        return false;
    }

    /// <summary>
    /// Reports whether <paramref name="bareName"/> is the name the migration declares for one of its
    /// branches — or for a list-level prefix of one — after the overflow callback was applied.
    /// </summary>
    /// <remarks>
    /// Only a table with <see cref="ITableBuilder.WithLongPartitionName"/> needs this: with the
    /// callback, a partition name no longer carries its values, so <see cref="IsDeclared"/> cannot
    /// recognize it. A one-level list is the case the depth check misses; deeper renamed parents are
    /// already skipped by it.
    /// </remarks>
    private static bool IsRenamedDeclared(ITableSettings settings, string bareName, StrOrNum[][] declaredValues)
    {
        foreach (StrOrNum[] branch in declaredValues)
        {
            for (int depth = 1; depth <= branch.Length; depth++)
            {
                string declaredName = settings.GetResolvedPartTableName(branch.AsSpan(0, depth));

                if (string.Equals(declaredName, bareName, StringComparison.Ordinal)) return true;
            }
        }

        return false;
    }

    private static async Task ExecuteInTransactionAsync(
        PgTransaction tx, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = tx.Connection.CreateCommand();
        command.Transaction = tx.Transaction;
        command.CommandText = sql;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ScalarBoolInTransactionAsync(
        PgTransaction tx, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = tx.Connection.CreateCommand();
        command.Transaction = tx.Transaction;
        command.CommandText = sql;

        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is true;
    }

}
