using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.Cleaning;
using Sa.Partitional.PostgreSql.Configuration.Builder;
using Sa.Partitional.PostgreSql.Repositories;
using Sa.Partitional.PostgreSql.SqlBuilder;

namespace Sa.Partitional.PostgreSql;

/// <summary>DDL for a single RANGE or HASH table when the caller owns the PostgreSQL transaction.
/// Field definitions and callbacks must come from trusted application code.</summary>
public sealed class PartitionDdl
{
    private readonly ITableSettings _settings;
    private readonly SqlTableBuilder _sql;

    /// <summary>Configure a new root without LIST branches or adoption.</summary>
    public PartitionDdl(string schema, string table, Action<ITableBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new TableBuilder(schema, table);
        configure(builder);
        _settings = builder.Build();
        if (_settings.Layout.ListColumns.Count != 0 || _settings.DefaultPartition)
            throw new NotSupportedException("Standalone DDL requires RANGE or HASH without DEFAULT.");
        _sql = new SqlTableBuilder(_settings);
    }

    /// <summary>Create or verify the root and all fixed HASH leaves.</summary>
    public string CreateRootSql() => _sql.PartBy == null ? _sql.CreateSql(null) : _sql.CreateRootSql();

    /// <summary>Create or verify one UTC range under an existing root.</summary>
    public string CreateRangeSql(DateTimeOffset date)
        => (_settings.Layout.NestedHash ? PartitionCatalog.Create(_settings, [], null, "RAISE EXCEPTION 'Missing range root';") : "")
            + _sql.CreatePartSql(date, []);

    /// <summary>Query start times in Unix seconds of completed ranges. Bind bigint @cutoff and integer @limit.</summary>
    public string CompletedRangesSql()
    {
        _ = _settings.Layout.RequireRange();
        return $"""
            SELECT from_date FROM {_settings.Leaves()} p
            WHERE root={SqlTemplate.QuoteLiteral(_settings.FullName)} AND to_date <= @cutoff
            ORDER BY from_date LIMIT @limit
            """;
    }

    /// <summary>Detach and drop completed standalone ranges, resuming interrupted retirements.
    /// Uses dedicated sessions outside caller transactions. The caller supplies the UTC retention cutoff.
    /// A null delay uses the cleanup default of five seconds. The limit counts committed drops.</summary>
    public Task<PartitionCleanupResult> DetachCompletedRangesAsync(IPgDataSource database, DateTimeOffset cutoff,
        int limit, TimeSpan? dropDelay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (_settings.Layout.RequireRange().Guard != null || _settings.Retention != null)
            throw new NotSupportedException("Use the partition manager for guarded ranges or configured retention policies.");
        var settings = new PartitionCleanupSettings
        {
            RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently,
            MaxPartitionsPerRun = limit
        };
        if (dropDelay.HasValue) settings.DropDelay = dropDelay.Value;
        settings.ValidateModes();
        return DetachCompletedCoreAsync(database, cutoff, settings, cancellationToken);
    }

    private async Task<PartitionCleanupResult> DetachCompletedCoreAsync(IPgDataSource database, DateTimeOffset cutoff,
        PartitionCleanupSettings settings, CancellationToken ct)
    {
        var run = new CleanupRun(settings, false);
        try
        {
            await foreach (var part in PartRepository.ReadCandidatesAsync(database, _settings, cutoff, true, ct).ConfigureAwait(false))
            {
                var item = await RetireAsync(database, part, run, settings.DropDelay, ct).ConfigureAwait(false);
                run.Record(item);
                if (run.Finished || item.Reason == "retirement_busy") break;
            }
            ct.ThrowIfCancellationRequested();
            return run.Report;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) run.Failed++;
            ex.Data[nameof(PartitionCleanupResult)] = run.Report;
            throw;
        }
    }

    private async Task<PartitionCleanupItem> RetireAsync(IPgDataSource database, PartByRangeInfo part,
        CleanupRun run, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            return await PartRepository.RetireRangeAsync(database, _settings, part, run, delay, null, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (!ct.IsCancellationRequested && ex.SqlState is "55P03" or "40P01" or "42P01")
        {
            return new(_settings.FullName, part.Id, null, PartitionCleanupAction.Blocked, ex.SqlState);
        }
    }

    /// <summary>Drop a range only after locking and verifying its root, parent link, OID and bound.
    /// Reject an incomplete period even if its registry entry contains an incorrect end time.</summary>
    public string DropRangeSql(DateTimeOffset date, DateTimeOffset cutoff)
    {
        var range = _settings.Layout.RequireRange().Period.GetRange(date);
        ArgumentOutOfRangeException.ThrowIfLessThan(cutoff, range.End);
        string root = _settings.GetQualifiedTableName(ReadOnlySpan<StrOrNum>.Empty);
        string leaf = _settings.GetQualifiedTableName(date, Array.Empty<StrOrNum>());
        string body = $"""
            BEGIN
                LOCK TABLE ONLY {root} IN ACCESS EXCLUSIVE MODE;
                IF to_regclass({SqlTemplate.QuoteLiteral(leaf)}) IS NOT NULL THEN
                    LOCK TABLE {leaf} IN ACCESS EXCLUSIVE MODE;
                    IF NOT ({PartitionCatalog.Lookup(_settings, [], date)}) THEN
                        RAISE EXCEPTION 'Unmanaged or mismatched range';
                    END IF;
                    DROP TABLE {leaf};
                END IF;
                DELETE FROM {_settings.Registry()} WHERE root={SqlTemplate.QuoteLiteral(_settings.FullName)}
                    AND id={SqlTemplate.QuoteLiteral(leaf)};
            END
            """;
        string tag = "$sa$";
        while (body.Contains(tag, StringComparison.Ordinal)) tag = tag.Insert(1, "x");
        return $"DO {tag}\n{body}\n{tag};";
    }
}
