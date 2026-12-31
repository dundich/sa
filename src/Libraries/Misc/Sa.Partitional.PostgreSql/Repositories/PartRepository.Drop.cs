using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
    public Task<int> DropPartsToDateAsync(string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var table = sqlBuilder[tableName]?.Settings;
        return table?.Retention is not { ArchiveSchema: null } ? Task.FromResult(0)
            : RetireAsync(table, toDate, ArchiveCollisionMode.Fail, cancellationToken);
    }

    /// <summary>
    /// Drops list-level partitions of <paramref name="tableName"/> whose whole subtree is empty.
    /// </summary>
    /// <remarks>Read typed paths from ownership comments and recheck the complete path under lock.</remarks>
    public Task<int> PruneEmptyListPartsAsync(string tableName, CancellationToken cancellationToken = default)
        => PruneBranchesAsync(tableName, null, cancellationToken);

    public async Task<int> PruneBranchesAsync(string tableName, CleanupRun? run, CancellationToken cancellationToken)
    {
        ITableSettings? settings = sqlBuilder[tableName]?.Settings;

        // Only a list-partitioned table has intermediate partitions to prune.
        if (settings?.Layout.Range == null || settings.Layout.Range.Guard != null || _guards.Length != 0 || settings.Retention == null || settings.Layout.ListColumns.Count == 0) return 0;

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
                static reader => new ListPartition(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetFieldValue<uint>(3),
                    SqlTemplate.ParseStrOrNums(reader.GetString(4))),
                [new NpgsqlParameter<string>("root", qualifiedRoot)],
                t).ConfigureAwait(false),
            next: CanRetryByError,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        int pruned = 0;

        foreach (ListPartition part in parts)
        {
            if (run?.Finished == true) break;
            if (part.Path.Length != part.Depth || part.Depth > settings.Layout.ListColumns.Count
                || IsDeclared(part.Path.Select(v => v.ToString()).ToArray(), declared)
                || part.SchemaName != settings.DatabaseSchemaName || part.BareName != settings.GetResolvedPartTableName(part.Path.AsSpan()))
            {
                continue;
            }

            if (await TryDropEmptyPartAsync(settings, part, run != null, cancellationToken).ConfigureAwait(false))
            {
                pruned++;
                run?.Record(new(settings.FullName, part.BareName, 0, PartitionCleanupAction.Drop, "empty_branch"));
            }
        }

        if (pruned > 0)
        {
            LogPrunedListParts(tableName, pruned);
        }

        return pruned;
    }

    private static async Task<bool> HasRetirementAsync(PgTransaction tx, ITableSettings table, uint parent, CancellationToken ct)
    {
        string journal = Journal(table);
        string exists = $"SELECT to_regclass({SqlTemplate.QuoteLiteral(journal)}) IS NOT NULL";
        return await ScalarBoolInTransactionAsync(tx, exists, ct).ConfigureAwait(false)
            && await ScalarBoolInTransactionAsync(tx, $"SELECT EXISTS(SELECT FROM {journal} WHERE parent_oid={parent}::oid)", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops <paramref name="part"/> when its subtree holds no rows.
    /// </summary>
    /// <returns><see langword="true"/> when the partition was dropped by this call.</returns>
    private async Task<bool> TryDropEmptyPartAsync(ITableSettings settings, ListPartition part, bool onlyChildless, CancellationToken cancellationToken)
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
                async t => await TryDropEmptyPartCoreAsync(settings, qualified, part, onlyChildless, t).ConfigureAwait(false),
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
    private async Task<bool> TryDropEmptyPartCoreAsync(ITableSettings settings, string qualifiedName, ListPartition part, bool onlyChildless, CancellationToken cancellationToken)
    {
        try
        {
            await using PgTransaction tx = await dataSource.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string lockSql = onlyChildless
                ? $"LOCK TABLE ONLY {qualifiedName} IN ACCESS EXCLUSIVE MODE NOWAIT;"
                : $"LOCK TABLE {qualifiedName} IN ACCESS EXCLUSIVE MODE;";
            await ExecuteInTransactionAsync(tx, lockSql, cancellationToken).ConfigureAwait(false);

            // Automatic cleanup must never drop an unexpired, blocked or over-budget range via its parent.
            // A partitioned parent stores no rows of its own. Manual pruning also accepts empty subtrees.
            string occupied = onlyChildless
                ? $"SELECT EXISTS (SELECT FROM pg_inherits WHERE inhparent={part.Oid}::oid)"
                : SqlTemplate.TableHasRowsSql(qualifiedName);
            if (await ScalarBoolInTransactionAsync(tx, occupied, cancellationToken).ConfigureAwait(false))
            {
                // Disposing the transaction rolls back the no-op unit of work and releases the lock.
                return false;
            }

            // A detached leaf no longer appears in pg_inherits, but recovery still needs
            // this parent's original OID. Do not prune it during a delay or after a crash.
            if (Concurrent(settings) && await HasRetirementAsync(tx, settings, part.Oid, cancellationToken).ConfigureAwait(false))
                return false;

            if (!await ScalarBoolInTransactionAsync(tx, $"""
                SELECT {PartitionCatalog.Lookup(settings, part.Path, null)}
                  AND to_regclass({SqlTemplate.QuoteLiteral(qualifiedName)})={part.Oid}::oid
                  AND bool_and(coalesce(starts_with(obj_description(c.oid,'pg_class'),
                  'sa1:'||c.oid::text||':'||i.inhparent::text||':'||encode(convert_to(c.relpartbound::text,'UTF8'),'hex')||':'),false)
                  AND NOT i.inhdetachpending AND pg_get_expr(c.relpartbound,c.oid)<>'DEFAULT')
                FROM pg_partition_tree({SqlTemplate.QuoteLiteral(qualifiedName)}) t
                JOIN pg_class c ON c.oid=t.relid JOIN pg_inherits i ON i.inhrelid=c.oid
                """, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
            await ExecuteInTransactionAsync(
                tx, $"""
                DELETE FROM {settings.Registry()} WHERE root={SqlTemplate.QuoteLiteral(settings.FullName)}
                  AND leaf_oid IN (SELECT relid FROM pg_partition_tree({SqlTemplate.QuoteLiteral(qualifiedName)}));
                {SqlTemplate.DropTableSql(qualifiedName)}
                """, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            Invalidate(settings.FullName);

            return true;
        }
        catch (PostgresException ex) when (onlyChildless && ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            // Automatic pruning can revisit a busy tenant on the next pass.
            return false;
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
