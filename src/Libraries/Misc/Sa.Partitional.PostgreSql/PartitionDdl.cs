using Sa.Partitional.PostgreSql.Configuration.Builder;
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
