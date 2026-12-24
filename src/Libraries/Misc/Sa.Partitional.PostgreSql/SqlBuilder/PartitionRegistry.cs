using System.Globalization;
using static Sa.Partitional.PostgreSql.SqlBuilder.SqlTemplate;

namespace Sa.Partitional.PostgreSql.SqlBuilder;

// A rebuildable maintenance index. Never use a registry row as authority for destructive DDL.
internal static class PartitionRegistry
{
    internal static string Registry(this ITableSettings t) => QualifiedName(t.DatabaseSchemaName, "__sa_partitions");

    internal static string Register(ITableSettings t, ReadOnlySpan<StrOrNum> path, DateTimeOffset? date, string name)
    {
        if (t.Layout.Range == null) return "";
        if (!date.HasValue) return path.IsEmpty ? Initialize(t, name) : "";
        var period = t.Layout.RequireRange().Period;
        var range = period.GetRange(date.Value);
        string id = QuoteLiteral(name);
        string root = QuoteLiteral(t.FullName);
        string relation = t.Registry();
        return string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO {relation} AS m (root,id,leaf_oid,part_values,part_by,from_date,to_date)
            VALUES ({root},{id},to_regclass({id}),{QuoteLiteral(StrOrNumsToFmtString(path.ToArray()))},
                {QuoteLiteral(period.Name)},{range.Start.ToUnixTimeSeconds()},{range.End.ToUnixTimeSeconds()})
            ON CONFLICT(root,id) DO UPDATE SET leaf_oid=excluded.leaf_oid,part_values=excluded.part_values,
                part_by=excluded.part_by,from_date=excluded.from_date,to_date=excluded.to_date
            WHERE (m.leaf_oid,m.part_values,m.part_by,m.from_date,m.to_date) IS DISTINCT FROM
                (excluded.leaf_oid,excluded.part_values,excluded.part_by,excluded.from_date,excluded.to_date);
            """);
    }

    private static string Initialize(ITableSettings t, string name)
    {
        string registry = t.Registry();
        string id = QuoteLiteral(name);
        string root = QuoteLiteral(t.FullName);
        // A root row marks completed discovery, including an empty pre-existing root.
        return $"""
            IF to_regclass({QuoteLiteral(registry)}) IS NULL THEN
              PERFORM pg_advisory_xact_lock(hashtextextended({QuoteLiteral(registry)},2));
              IF to_regclass({QuoteLiteral(registry)}) IS NULL THEN
                CREATE TABLE {registry} (
                  root text NOT NULL,id text NOT NULL,leaf_oid oid NOT NULL,part_values text,
                  part_by text,from_date bigint,to_date bigint,PRIMARY KEY(root,id));
                CREATE INDEX ON {registry}(root,from_date,id) INCLUDE(to_date) WHERE from_date IS NOT NULL;
              END IF;
            END IF;
            IF NOT EXISTS(SELECT FROM {registry} WHERE root={root} AND id={id} AND leaf_oid=to_regclass({id})) THEN
              PERFORM pg_advisory_xact_lock(hashtextextended({id},1));
              IF NOT EXISTS(SELECT FROM {registry} WHERE root={root} AND id={id} AND leaf_oid=to_regclass({id})) THEN
                DELETE FROM {registry} WHERE root={root};
                INSERT INTO {registry}(root,id,leaf_oid) VALUES({root},{id},to_regclass({id}));
                INSERT INTO {registry}(id,root,part_values,part_by,from_date,to_date,leaf_oid)
                SELECT * FROM {PartitionCatalog.Discover(t)} discovered;
              END IF;
            END IF;
            """;
    }

    internal static string Leaves(this ITableSettings t)
        => $"""
            (SELECT m.* FROM {t.Registry()} m
             WHERE m.from_date IS NOT NULL AND m.leaf_oid=to_regclass(m.id)
             AND EXISTS (SELECT FROM pg_class c JOIN pg_inherits i ON i.inhrelid=c.oid
               WHERE c.oid=m.leaf_oid AND NOT i.inhdetachpending AND c.relispartition
               AND starts_with(obj_description(c.oid,'pg_class'),
                 'sa1:'||c.oid::text||':'||i.inhparent::text||':'||encode(convert_to(c.relpartbound::text,'UTF8'),'hex')||':')))
            """;
}
