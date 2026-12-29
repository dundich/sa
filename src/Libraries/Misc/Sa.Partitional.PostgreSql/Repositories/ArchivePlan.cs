using Npgsql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Globalization;
using System.Text;
using static Sa.Partitional.PostgreSql.SqlBuilder.SqlTemplate;

namespace Sa.Partitional.PostgreSql.Repositories;

// An advisory snapshot. Execution compares it again under both tree locks before running any DDL.
internal sealed class ArchivePlan(ITableSettings table, PartByRangeInfo part, string schema, ArchiveCollisionMode mode)
{
    private readonly record struct Relation(uint Oid, string Name, string Role);
    private readonly string[] _names = TreeNames(table, part);
    private readonly string _origin = Convert.ToHexString(Encoding.UTF8.GetBytes(
        QualifiedName(table.DatabaseSchemaName, table.DatabaseTableName))) + ":" +
        PartitionCatalog.Data(table, [.. part.PartValues], part.FromDate);
    private List<Relation> _snapshot = [];
    private string _renames = "";
    private string Target => QualifiedName(schema, _names[0]);

    private static string BarePartName(string qualifiedPartName)
        => SqlTemplate.TrySplitQualifiedName(qualifiedPartName, out string[] parts)
            ? parts[^1]
            : qualifiedPartName.Trim('"');

    private static string[] TreeNames(ITableSettings table, PartByRangeInfo part)
    {
        StrOrNum[] values = [.. part.PartValues];
        var names = new string[1 + (table.Layout.NestedHash ? table.Layout.HashModulus : 0)];
        names[0] = BarePartName(part.Id);
        for (int i = 1; i < names.Length; i++)
            names[i] = BarePartName(table.HashLeafName(values, part.FromDate, i - 1));
        return names;
    }

    internal async Task<bool> PrepareAsync(NpgsqlCommand cmd, bool planning, CancellationToken ct)
    {
        _snapshot = await ReadAsync(cmd, ct).ConfigureAwait(false);
        if (_snapshot.Exists(r => r.Role == "blocked")) return false;
        if (planning || !_snapshot.Exists(r => r.Role == "table")) return true;

        // Reserve all incoming names too, including indexes introduced since the previous archive.
        _renames = await BuildRenamesAsync(cmd, ct).ConfigureAwait(false);
        cmd.Parameters.Clear();
        cmd.CommandText = $"LOCK TABLE {Target} IN ACCESS EXCLUSIVE MODE";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> MatchesAsync(NpgsqlCommand cmd, CancellationToken ct)
        => _snapshot.SequenceEqual(await ReadAsync(cmd, ct).ConfigureAwait(false));

    internal string MoveSql()
    {
        var sql = new StringBuilder(_renames);
        sql.AppendLine(table.EnsureArchiveSql(schema)).Append(table.DetachPartSql([.. part.PartValues], part.Id));
        foreach (var name in _names)
            sql.AppendLine(table.ArchivePartSql(QualifiedName(table.DatabaseSchemaName, name), schema));
        string marker = FormattableString.Invariant($"sa-archive1:{part.LeafOid}:{_origin}");
        return sql.Append(CultureInfo.InvariantCulture, $"COMMENT ON TABLE {Target} IS {QuoteLiteral(marker)};").ToString();
    }

    // Only the canonical archive with the matching OID stamp and complete bucket set may be displaced.
    // Include every index and owned sequence PostgreSQL carries along with SET SCHEMA.
    private async Task<List<Relation>> ReadAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("names", _names);
        cmd.Parameters.AddWithValue("source", table.DatabaseSchemaName);
        cmd.Parameters.AddWithValue("archive", schema);
        cmd.Parameters.AddWithValue("rename", mode == ArchiveCollisionMode.RenameExisting);
        cmd.Parameters.AddWithValue("origin", _origin);
        cmd.CommandText = """
            WITH names AS (SELECT * FROM unnest(@names::text[]) WITH ORDINALITY AS n(name,pos)),
            dest AS (SELECT oid FROM pg_namespace WHERE nspname=@archive),
            incoming AS (
              SELECT c.oid FROM names n JOIN pg_class c ON c.relname=n.name
              WHERE c.relnamespace=(SELECT oid FROM pg_namespace WHERE nspname=@source)
            ), moving AS (
              SELECT oid FROM incoming UNION ALL
              SELECT indexrelid FROM pg_index JOIN incoming ON indrelid=incoming.oid UNION ALL
              SELECT d.objid FROM pg_depend d JOIN incoming ON d.refobjid=incoming.oid
              JOIN pg_class s ON s.oid=d.objid AND s.relkind='S'
              WHERE d.classid='pg_class'::regclass AND d.refclassid='pg_class'::regclass
                AND d.refobjsubid>0 AND d.deptype IN ('a','i')
            ), previous AS (
              SELECT c.oid FROM pg_class c WHERE @rename AND c.relnamespace=(SELECT oid FROM dest)
                AND c.relname=(SELECT name FROM names WHERE pos=1) AND NOT c.relispartition
                AND c.relkind=CASE WHEN cardinality(@names)>1 THEN 'p' ELSE 'r' END::"char"
                AND obj_description(c.oid,'pg_class')='sa-archive1:'||c.oid::text||':'||@origin
                AND (SELECT count(*) FROM pg_inherits WHERE inhparent=c.oid)=cardinality(@names)-1
            ), old_tree AS (
              SELECT oid FROM previous UNION ALL
              SELECT c.oid FROM previous p JOIN pg_inherits i ON i.inhparent=p.oid
              JOIN pg_class c ON c.oid=i.inhrelid JOIN names n ON n.name=c.relname AND n.pos>1
              WHERE c.relnamespace=(SELECT oid FROM dest) AND c.relkind='r' AND c.relispartition
                AND NOT i.inhdetachpending AND obj_description(c.oid,'pg_class')=
                  'sa1:'||c.oid::text||':'||p.oid::text||':'||encode(convert_to(c.relpartbound::text,'UTF8'),'hex')
                  ||':hash:'||(cardinality(@names)-1)::text||':'||(n.pos-2)::text
            ), replaceable AS (
              SELECT oid,'table' AS role FROM old_tree WHERE (SELECT count(*) FROM old_tree)=cardinality(@names)
              UNION ALL SELECT indexrelid,'index' FROM pg_index JOIN old_tree ON indrelid=old_tree.oid
            )
            SELECT c.oid,c.relname::text,
              CASE WHEN EXISTS(SELECT FROM pg_class d WHERE d.relnamespace=(SELECT oid FROM dest)
                AND d.relname=c.relname AND d.oid NOT IN (SELECT oid FROM replaceable))
                THEN 'blocked' ELSE 'incoming' END AS role
            FROM moving m JOIN pg_class c ON c.oid=m.oid
            UNION ALL SELECT c.oid,c.relname::text,r.role FROM replaceable r JOIN pg_class c ON c.oid=r.oid
            ORDER BY 1,3
            """;
        List<Relation> result = [];
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(reader.GetFieldValue<uint>(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }

    private async Task<string> BuildRenamesAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        var reserved = _snapshot.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var pending = _snapshot.FindAll(r => r.Role != "incoming");
        var sql = new StringBuilder();
        // One lookup per generation for the entire tree, outside the live parent's lock.
        for (int i = 1; pending.Count != 0; i++)
        {
            string suffix = $"{table.SqlPartSeparator}prev${i.ToString(CultureInfo.InvariantCulture)}";
            int bytes = MaxIdentifierBytes - Encoding.UTF8.GetByteCount(suffix);
            string[] candidates = [.. pending.Select(r => TrimIdentifier(r.Name, bytes) + suffix)];
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("schema", schema);
            cmd.Parameters.AddWithValue("names", candidates);
            cmd.CommandText = """
                SELECT ARRAY(SELECT relname::text FROM pg_class
                  WHERE relnamespace=(SELECT oid FROM pg_namespace WHERE nspname=@schema) AND relname=ANY(@names))
                """;
            reserved.UnionWith((string[])(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
            for (int j = pending.Count - 1; j >= 0; j--)
            {
                if (!reserved.Add(candidates[j])) continue;
                string original = QualifiedName(schema, pending[j].Name);
                sql.Append(pending[j].Role == "table" ? RenameTableSql(original, candidates[j]) : RenameIndexSql(original, candidates[j]));
                pending.RemoveAt(j);
            }
        }
        return sql.ToString();
    }
}
