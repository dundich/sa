using System.Globalization;
using System.Text;
using static Sa.Partitional.PostgreSql.SqlBuilder.SqlTemplate;

namespace Sa.Partitional.PostgreSql.SqlBuilder;

// Ownership travels with the relation. A copied comment cannot claim another OID.
// The raw bound fingerprint is compared on the same server, never parsed as SQL.
internal static class PartitionCatalog
{
    private static string Prefix(string c, string parent)
        => $"'sa1:'||{c}.oid::text||':'||({parent})::oid::text||':'||encode(convert_to(coalesce({c}.relpartbound::text,''),'UTF8'),'hex')||':'";

    private static string Key(ITableSettings t, int level, string c)
    {
        if (level == t.Layout.HashLevel && t.Layout.HashModulus > 0)
        {
            string columns = string.Join(",", t.Layout.HashColumns.Select(QuoteLiteral));
            return $"""
                {c}.relkind='p' AND EXISTS (SELECT FROM pg_partitioned_table k
                  WHERE k.partrelid={c}.oid AND k.partstrat='h' AND k.partexprs IS NULL
                  AND ARRAY(SELECT a.attname::text FROM unnest(k.partattrs) WITH ORDINALITY AS x(num,ord)
                    JOIN pg_attribute a ON a.attrelid=k.partrelid AND a.attnum=x.num
                    ORDER BY x.ord)=ARRAY[{columns}]::text[])
                """;
        }
        bool list = level < t.Layout.ListColumns.Count;
        if (!list && (t.Layout.Range == null || level > t.Layout.ListColumns.Count)) return $"{c}.relkind='r'";
        string fieldType = list ? "" : t.Layout.RequireRange().KeyType switch
        {
            RangeKeyType.UnixSeconds => "AND a.atttypid='bigint'::regtype",
            RangeKeyType.Date => "AND a.atttypid='date'::regtype",
            RangeKeyType.Timestamp => "AND a.atttypid='timestamp'::regtype",
            RangeKeyType.TimestampTz => "AND a.atttypid='timestamptz'::regtype",
            _ => "AND false"
        };
        string column = list ? t.Layout.ListColumns[level] : t.Layout.RequireRange().Column;
        return $"""
            {c}.relkind='p' AND EXISTS (SELECT FROM pg_partitioned_table k
              JOIN pg_attribute a ON a.attrelid=k.partrelid AND a.attnum=k.partattrs[0]
              WHERE k.partrelid={c}.oid AND k.partnatts=1 AND k.partstrat='{(list ? "l" : "r")}'
              AND a.attname={QuoteLiteral(column)} {fieldType})
            """;
    }

    internal static string Data(ITableSettings t, ReadOnlySpan<StrOrNum> values, DateTimeOffset? date)
    {
        string path = Convert.ToHexString(Encoding.UTF8.GetBytes(StrOrNumsToFmtString(values.ToArray())));
        if (t.Layout.RootHash)
            return string.Create(CultureInfo.InvariantCulture, $"hash:{t.Layout.HashModulus}:{path}");
        if (date == null)
        {
            if (values.IsEmpty && t.Layout.NestedHash)
            {
                string key = Convert.ToHexString(Encoding.UTF8.GetBytes(string.Join('\0', t.Layout.HashColumns)));
                return FormattableString.Invariant($"::::hash:{t.Layout.HashModulus}:{key}");
            }
            return ":::" + path;
        }
        var period = t.Layout.RequireRange().Period;
        var range = period.GetRange(date.Value);
        return string.Create(CultureInfo.InvariantCulture, $"{range.Start.ToUnixTimeSeconds()}:{range.End.ToUnixTimeSeconds()}:{period.Name}:{path}");
    }

    private readonly record struct Node(int Level, string Name, string Parent, string Data);

    private static Node Resolve(ITableSettings t, ReadOnlySpan<StrOrNum> values, DateTimeOffset? date, int? remainder)
    {
        int level = values.Length + (date.HasValue ? 1 : 0);
        string name = t.GetQualifiedTableName(date, values);
        if (remainder is int i)
        {
            string data = t.Layout.RootHash ? Data(t, [i], null) : FormattableString.Invariant($"hash:{t.Layout.HashModulus}:{i}");
            return new(level + 1, t.HashLeafName(values, date, i), $"to_regclass({QuoteLiteral(name)})", data);
        }
        string parent = level == 0 ? "0" : $"to_regclass({QuoteLiteral(t.GetQualifiedTableName(date.HasValue ? values : values[..^1]))})";
        return new(level, name, parent, Data(t, values, date));
    }

    internal static string Create(ITableSettings t, ReadOnlySpan<StrOrNum> values, DateTimeOffset? date, string ddl, int? remainder = null)
    {
        var node = Resolve(t, values, date, remainder);
        string name = node.Name;
        string stamp = $"{Prefix("c", node.Parent)}||{QuoteLiteral(node.Data)}";
        string check = CheckNode(t, node);
        string body = $"""
            DECLARE stamp text;
            BEGIN
              IF to_regclass({QuoteLiteral(name)}) IS NULL THEN
                PERFORM pg_advisory_xact_lock(hashtextextended({QuoteLiteral(t.GetQualifiedTableName(ReadOnlySpan<StrOrNum>.Empty))},1));
                IF to_regclass({QuoteLiteral(name)}) IS NULL THEN
                  {ddl}
                  SELECT {stamp} INTO stamp FROM pg_class c WHERE c.oid=to_regclass({QuoteLiteral(name)});
                  EXECUTE format('COMMENT ON TABLE %s IS %L',to_regclass({QuoteLiteral(name)}),stamp);
                END IF;
              END IF;
              IF NOT ({check}) THEN RAISE EXCEPTION 'Unmanaged or mismatched partition %', {QuoteLiteral(name)}; END IF;
              {(remainder == null ? PartitionRegistry.Register(t, values, date, name) : "")}
            END
            """;
        string tag = "$sa$";
        while (body.Contains(tag, StringComparison.Ordinal)) tag = tag.Insert(1, "x");
        return $"DO {tag}\n{body}\n{tag};\n";
    }

    private static string CheckNode(ITableSettings t, Node node)
    {
        var (level, name, parent, data) = node;
        string attached = level == 0 ? "NOT c.relispartition" : $"""
            c.relispartition AND pg_get_expr(c.relpartbound,c.oid)<>'DEFAULT' AND EXISTS
            (SELECT FROM pg_inherits WHERE inhrelid=c.oid AND inhparent={parent} AND NOT inhdetachpending)
            """;
        return $"""
            EXISTS(SELECT FROM pg_class c WHERE c.oid=to_regclass({QuoteLiteral(name)}) AND {attached}
              AND {Key(t, level, "c")} AND obj_description(c.oid,'pg_class')={Prefix("c", parent)}||{QuoteLiteral(data)})
            """;
    }

    internal static string Lookup(ITableSettings t, StrOrNum[] values, DateTimeOffset? date)
    {
        var conditions = new List<string>();
        for (int i = 0; i <= values.Length; i++) conditions.Add(CheckNode(t, Resolve(t, values.AsSpan(0, i), null, null)));
        if (date.HasValue) conditions.Add(CheckNode(t, Resolve(t, values, date, null)));
        if (values.Length + (date.HasValue ? 1 : 0) == t.Layout.HashLevel)
        {
            for (int i = 0; i < t.Layout.HashModulus; i++) conditions.Add(CheckNode(t, Resolve(t, values, date, i)));
        }
        return string.Join(" AND ", conditions);
    }

    internal static string CheckRetiringTree(ITableSettings t, StrOrNum[] values, DateTimeOffset date)
    {
        if (!t.Layout.NestedHash)
            return "c.relkind='r' AND NOT EXISTS (SELECT FROM pg_inherits WHERE inhparent=c.oid)";
        var conditions = new List<string>
        {
            Key(t, t.Layout.HashLevel, "c"),
            FormattableString.Invariant($"(SELECT count(*) FROM pg_inherits WHERE inhparent=c.oid)={t.Layout.HashModulus}")
        };
        for (int i = 0; i < t.Layout.HashModulus; i++) conditions.Add(CheckNode(t, Resolve(t, values, date, i)));
        return string.Join(" AND ", conditions);
    }

    // Compare every level with the same keys and fingerprints used by ordinary creation.
    internal static string LegacyNodes(ITableSettings t)
    {
        var levels = Enumerable.Range(0, t.Layout.ListColumns.Count + 2)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"WHEN {i} THEN {Key(t, i, "c")}"));
        return $"""
            SELECT c.relname, p.relname, pg_get_expr(c.relpartbound,c.oid),
                {Prefix("c", "coalesce(p.oid,0)")},
                c.relnamespace=r.relnamespace AND c.relowner=r.relowner
                AND obj_description(c.oid,'pg_class') IS NULL
                AND (CASE tree.level {string.Join(" ", levels)} ELSE false END)
                AND (CASE WHEN tree.level=0 THEN NOT c.relispartition ELSE c.relispartition AND EXISTS
                    (SELECT FROM pg_inherits WHERE inhrelid=c.oid AND inhparent=p.oid AND NOT inhdetachpending) END)
            FROM pg_partition_tree(to_regclass(@root)) tree
            JOIN pg_class c ON c.oid=tree.relid
            JOIN pg_class r ON r.oid=to_regclass(@root)
            LEFT JOIN pg_class p ON p.oid=tree.parentrelid
            WHERE pg_get_expr(c.relpartbound,c.oid) IS DISTINCT FROM 'DEFAULT'
            """;
    }

    internal static string Discover(ITableSettings t)
    {
        string root = QuoteLiteral(t.GetQualifiedTableName(ReadOnlySpan<StrOrNum>.Empty));
        var joins = new StringBuilder("pg_class r");
        string parent = "r";
        for (int i = 0; i <= t.Layout.ListColumns.Count; i++)
        {
            string child = i == t.Layout.ListColumns.Count ? "c" : $"p{i}";
            joins.Append(CultureInfo.InvariantCulture, $" JOIN pg_inherits i{i} ON i{i}.inhparent={parent}.oid AND NOT i{i}.inhdetachpending JOIN pg_class {child} ON {child}.oid=i{i}.inhrelid AND {child}.relnamespace=r.relnamespace AND starts_with(obj_description({child}.oid,'pg_class'),{Prefix(child, parent + ".oid")})");
            parent = child;
        }
        return $"""
            (SELECT '"'||replace(n.nspname,'"','""')||'"."'||replace(c.relname,'"','""')||'"' AS id,
                {QuoteLiteral(t.FullName)}::text AS root,convert_from(decode(d[8],'hex'),'UTF8') AS part_values,
                d[7] AS part_by,d[5]::bigint AS from_date,d[6]::bigint AS to_date,c.oid AS leaf_oid
             FROM {joins} JOIN pg_namespace n ON n.oid=c.relnamespace
             CROSS JOIN LATERAL string_to_array(obj_description(c.oid,'pg_class'),':') d
             WHERE r.oid=to_regclass({root}) AND c.relkind='{(t.Layout.NestedHash ? 'p' : 'r')}' AND d[5] ~ '^-?[0-9]+$'
               AND obj_description(r.oid,'pg_class')={Prefix("r", "0")}||{QuoteLiteral(Data(t, [], null))})
            """;
    }
}
