using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Text;
using static Sa.Partitional.PostgreSql.SqlBuilder.SqlTemplate;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartTableAdopter
{
    // 0.22 stored a cache per RANGE root. A name match alone never grants ownership.
    private const string LegacyCandidate = """
        SELECT EXISTS (
            SELECT FROM pg_class r JOIN pg_class m ON m.oid=to_regclass(@cache)
            WHERE r.oid=to_regclass(@root) AND r.relkind='p' AND NOT r.relispartition
              AND obj_description(r.oid,'pg_class') IS NULL
              AND m.relkind='r' AND NOT m.relispartition AND m.relowner=r.relowner
              AND NOT m.relrowsecurity AND m.relnamespace=r.relnamespace AND m.relnatts=7
              AND (SELECT array_agg(attname::text || ':' || atttypid::regtype::text ORDER BY attnum)
                   FROM pg_attribute WHERE attrelid=m.oid AND attnum>0 AND NOT attisdropped AND attnotnull)
                  = ARRAY['id:text','root:text','part_values:text','part_by:text',
                          'from_date:bigint','to_date:bigint','archived:boolean']
              AND EXISTS (SELECT FROM pg_constraint WHERE conrelid=m.oid AND contype='p' AND conkey=ARRAY[1]::smallint[])
              AND EXISTS (SELECT FROM pg_constraint WHERE conrelid=r.oid AND contype='p' AND conname=@pk
                  AND ARRAY(SELECT a.attname::text FROM unnest(conkey) WITH ORDINALITY k(num,pos)
                      JOIN pg_attribute a ON a.attrelid=r.oid AND a.attnum=k.num ORDER BY k.pos)=@keys))
        """;

    private async Task UpgradeLegacyAsync(ISqlTableBuilder builder, CancellationToken ct)
    {
        var t = builder.Settings;
        string root = t.GetQualifiedTableName([]);
        string cacheName = t.DatabaseTableName + t.SqlPartSeparator + "part$";
        if (Encoding.UTF8.GetByteCount(cacheName) > MaxIdentifierBytes) return;
        string cache = QualifiedName(t.DatabaseSchemaName, cacheName);
        var keys = t.Layout.ListColumns.ToList();
        if (!keys.Contains(t.IdFieldName)) keys.Insert(0, t.IdFieldName);
        keys.Add(t.Layout.RequireRange().Column);

        async Task<bool> IsCandidate(PgTransaction? tx, CancellationToken token)
            => (await Query(tx, LegacyCandidate, static r => r.GetBoolean(0),
                [new NpgsqlParameter<string>("root", root), new NpgsqlParameter<string>("cache", cache),
                 new NpgsqlParameter<string>("pk", t.Pk()), new NpgsqlParameter<string[]>("keys", [.. keys])], token)
                .ConfigureAwait(false)).Single();

        if (!await IsCandidate(null, ct).ConfigureAwait(false)) return;

        await using var tx = await dataSource.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(tx, $"""
            SELECT pg_advisory_xact_lock(hashtextextended({QuoteLiteral(root)},1));
            LOCK TABLE {root} IN SHARE UPDATE EXCLUSIVE MODE;
            LOCK TABLE {cache} IN SHARE MODE;
            SET LOCAL timezone='UTC';
            SET LOCAL datestyle='ISO, YMD';
            SET LOCAL standard_conforming_strings=on;
            """, [], ct).ConfigureAwait(false);
        // A concurrent upgrader may have completed while we waited.
        if (!await IsCandidate(tx, ct).ConfigureAwait(false)) return;

        await RejectPreviousOwnerAsync(tx, t, ct).ConfigureAwait(false);
        var expected = await LegacyPathsAsync(tx, t, cache, ct).ConfigureAwait(false);
        var comments = await LegacyCommentsAsync(tx, t, expected, ct).ConfigureAwait(false);
        // Root DDL also indexes historical branches absent from today's migration requests.
        await ExecuteAsync(tx, comments + builder.CreateRootSql(), [], ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task RejectPreviousOwnerAsync(PgTransaction tx, ITableSettings t, CancellationToken ct)
    {
        var exists = await Query(tx, $"SELECT to_regclass({QuoteLiteral(t.Registry())}) IS NOT NULL",
            static r => r.GetBoolean(0), [], ct).ConfigureAwait(false);
        if (!exists.Single()) return;
        var marked = await Query(tx, $"SELECT EXISTS(SELECT FROM {t.Registry()} WHERE root=@root)",
            static r => r.GetBoolean(0), [new NpgsqlParameter<string>("root", t.FullName)], ct).ConfigureAwait(false);
        if (marked.Single()) throw LegacyMismatch(t.FullName);
    }

    private sealed record LegacyNode(string? Parent, string? Bound, string? Alternate, string Data);

    private async Task<Dictionary<string, LegacyNode>> LegacyPathsAsync(PgTransaction tx, ITableSettings t,
        string cache, CancellationToken ct)
    {
        Dictionary<string, LegacyNode> nodes = new(StringComparer.Ordinal)
        {
            [t.GetQualifiedTableName([])] = new(null, null, null, PartitionCatalog.Data(t, [], null))
        };
        var rows = await Query(tx, $"SELECT id,root,part_values,part_by,from_date,to_date FROM ONLY {cache} WHERE NOT archived",
            static r => (Id: r.GetString(0), Root: r.GetString(1), Path: r.GetString(2), Period: r.GetString(3),
                Start: r.GetInt64(4), End: r.GetInt64(5)), [], ct).ConfigureAwait(false);
        var period = t.Layout.RequireRange().Period;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var path = ParseStrOrNums(row.Path);
            var range = period.GetRange(DateTimeOffset.FromUnixTimeSeconds(row.Start));
            if (row.Root != t.FullName || path.Length != t.Layout.ListColumns.Count || StrOrNumsToFmtString(path) != row.Path
                || row.Period != period.Name || row.Start != range.Start.ToUnixTimeSeconds() || row.End != range.End.ToUnixTimeSeconds()
                || row.Id != t.GetQualifiedTableName(range.Start, path))
            {
                throw LegacyMismatch(row.Id);
            }
            AddLegacyPath(t, path, range.Start, range.End, nodes);
        }
        return nodes;
    }

    private static void AddLegacyPath(ITableSettings t, StrOrNum[] path, DateTimeOffset start, DateTimeOffset end,
        Dictionary<string, LegacyNode> nodes)
    {
        string parent = t.GetQualifiedTableName([]);
        for (int i = 0; i < path.Length; i++)
        {
            var branch = path.AsSpan(0, i + 1);
            string name = t.GetQualifiedTableName(branch);
            string value = (string)path[i];
            string quoted = "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
            var node = new LegacyNode(parent, $"FOR VALUES IN ({quoted})",
                path[i].Match<string?>(static _ => null, _ => $"FOR VALUES IN ({value})"), PartitionCatalog.Data(t, branch, null));
            if (!nodes.TryAdd(name, node) && nodes[name] != node) throw LegacyMismatch(name);
            parent = name;
        }
        string lo = t.RangeBoundSql(start);
        string hi = t.RangeBoundSql(end);
        nodes.Add(t.GetQualifiedTableName(start, path), new(parent, $"FOR VALUES FROM ({lo}) TO ({hi})",
            t.Layout.RequireRange().KeyType == RangeKeyType.UnixSeconds ? $"FOR VALUES FROM ('{lo}') TO ('{hi}')" : null,
            PartitionCatalog.Data(t, path, start)));
    }

    private async Task<string> LegacyCommentsAsync(PgTransaction tx, ITableSettings t,
        Dictionary<string, LegacyNode> expected, CancellationToken ct)
    {
        var rows = await Query(tx, PartitionCatalog.LegacyNodes(t),
            static r => (Name: r.GetString(0), Parent: r.IsDBNull(1) ? null : r.GetString(1),
                Bound: r.IsDBNull(2) ? null : r.GetString(2), Prefix: r.GetString(3), Valid: r.GetBoolean(4)),
            [new NpgsqlParameter<string>("root", t.GetQualifiedTableName([]))], ct).ConfigureAwait(false);
        var sql = new StringBuilder();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            string name = QualifiedName(t.DatabaseSchemaName, row.Name);
            string? parent = row.Parent == null ? null : QualifiedName(t.DatabaseSchemaName, row.Parent);
            if (!row.Valid || !expected.Remove(name, out var node) || node.Parent != parent
                || (row.Bound != node.Bound && row.Bound != node.Alternate))
            {
                throw LegacyMismatch(name);
            }
            sql.Append("COMMENT ON TABLE ").Append(name).Append(" IS ").Append(QuoteLiteral(row.Prefix + node.Data)).AppendLine(";");
        }
        if (expected.Count != 0) throw LegacyMismatch(expected.Keys.First());
        return sql.ToString();
    }

    private static InvalidOperationException LegacyMismatch(string name)
        => new($"Cannot verify 0.22 partition '{name}' against the legacy cache and PostgreSQL catalogs.");
}
