using Npgsql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Globalization;
using System.Text;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartRepository
{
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
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveSchemaName);

        ITableSettings? tableSettings = sqlBuilder[tableName]?.Settings;

        if (tableSettings?.Layout.Range == null)
        {
            LogSkipToArchiveIfNoSettings(tableName);
            return 0;
        }

        EnsureArchiveSchemaIsSeparate(tableSettings, archiveSchemaName);
        if (tableSettings.Retention?.ArchiveSchema != archiveSchemaName) return 0;
        return await RetireAsync(tableSettings, toDate, collisionMode, cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureArchiveSchemaIsSeparate(ITableSettings settings, string archiveSchemaName)
    {
        if (!string.Equals(archiveSchemaName, settings.DatabaseSchemaName, StringComparison.Ordinal)) return;

        throw new ArgumentException(
            $"Archive schema '{archiveSchemaName}' is the schema of table '{settings.FullName}'. "
            + "The archive schema must differ from the source schema: the partition keeps its name, "
            + "so in the same schema it would be mistaken for an already archived copy.",
            nameof(archiveSchemaName));
    }

    private static string ArchiveTreeSql(ITableSettings table, PartByRangeInfo part, string schema)
    {
        string move = table.ArchivePartSql(part.Id, schema);
        if (!table.Layout.NestedHash) return move;

        // SET SCHEMA moves indexes but leaves attached partitions in their original schema.
        var sql = new StringBuilder(move);
        StrOrNum[] values = [.. part.PartValues];
        for (int i = 0; i < table.Layout.HashModulus; i++)
            sql.AppendLine().Append(table.ArchivePartSql(table.HashLeafName(values, part.FromDate, i), schema));
        return sql.ToString();
    }

    private static async Task<bool> ResolveCollisionAsync(NpgsqlCommand cmd, ITableSettings table, PartByRangeInfo part, ArchiveCollisionMode mode, CancellationToken ct)
    {
        string schema = table.Retention?.ArchiveSchema ?? throw new InvalidOperationException("Missing archive schema.");
        EnsureArchiveSchemaIsSeparate(table, schema);
        string bare = BarePartName(part.Id);
        string target = SqlTemplate.QualifiedName(schema, bare);
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("target", target);
        cmd.CommandText = "SELECT to_regclass(@target)::oid";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not uint oid) return true;
        if (mode != ArchiveCollisionMode.RenameExisting) return false;
        cmd.CommandText = $"LOCK TABLE {target} IN ACCESS EXCLUSIVE MODE";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        cmd.CommandText = $"SELECT oid FROM pg_class WHERE oid=to_regclass(@target) AND NOT relispartition AND relkind='{(table.Layout.NestedHash ? 'p' : 'r')}'";
        if (!oid.Equals(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))) return false;
        if (table.Layout.NestedHash && !await RenameBucketsAsync(cmd, table, schema, part, target, ct).ConfigureAwait(false)) return false;
        await RenameWithIndexesAsync(cmd, table, schema, bare, ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> RenameBucketsAsync(NpgsqlCommand cmd, ITableSettings table, string schema,
        PartByRangeInfo part, string target, CancellationToken ct)
    {
        StrOrNum[] values = [.. part.PartValues];
        for (int i = 0; i < table.Layout.HashModulus; i++)
        {
            string bare = BarePartName(table.HashLeafName(values, part.FromDate, i));
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("parent", target);
            cmd.Parameters.AddWithValue("child", SqlTemplate.QualifiedName(schema, bare));
            cmd.CommandText = """
                SELECT EXISTS(SELECT FROM pg_inherits i JOIN pg_class c ON c.oid=i.inhrelid
                  WHERE i.inhparent=to_regclass(@parent) AND i.inhrelid=to_regclass(@child)
                    AND c.relkind='r' AND c.relispartition AND NOT i.inhdetachpending
                    AND starts_with(obj_description(c.oid,'pg_class'),
                      'sa1:'||c.oid::text||':'||i.inhparent::text||':'||encode(convert_to(c.relpartbound::text,'UTF8'),'hex')||':hash:'))
                """;
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) return false;
            await RenameWithIndexesAsync(cmd, table, schema, bare, ct).ConfigureAwait(false);
        }
        return true;
    }

    private static async Task RenameWithIndexesAsync(NpgsqlCommand cmd, ITableSettings table, string schema, string bare, CancellationToken ct)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("target", SqlTemplate.QualifiedName(schema, bare));
        cmd.CommandText = "SELECT array_agg(relname::text) FROM pg_class WHERE oid IN (SELECT indexrelid FROM pg_index WHERE indrelid=to_regclass(@target))";
        var indexes = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string[] ?? [];
        await RenameAsync(cmd, table, schema, bare, true, ct).ConfigureAwait(false);
        foreach (var name in indexes)
            await RenameAsync(cmd, table, schema, name, false, ct).ConfigureAwait(false);
    }

    private static async Task RenameAsync(NpgsqlCommand cmd, ITableSettings table, string schema, string name, bool isTable, CancellationToken ct)
    {
        string original = SqlTemplate.QualifiedName(schema, name);
        for (int i = 1; ; i++)
        {
            string suffix = $"{table.SqlPartSeparator}prev${i.ToString(CultureInfo.InvariantCulture)}";
            string candidate = SqlTemplate.TrimIdentifier(name, SqlTemplate.MaxIdentifierBytes - Encoding.UTF8.GetByteCount(suffix)) + suffix;
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("name", SqlTemplate.QualifiedName(schema, candidate));
            cmd.CommandText = "SELECT to_regclass(@name)::oid";
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not DBNull) continue;
            cmd.CommandText = isTable ? SqlTemplate.RenameTableSql(original, candidate) : SqlTemplate.RenameIndexSql(original, candidate);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return;
        }
    }

    private static string BarePartName(string qualifiedPartName)
        => SqlTemplate.TrySplitQualifiedName(qualifiedPartName, out string[] parts)
            ? parts[^1]
            : qualifiedPartName.Trim('"');

    private readonly record struct ListPartition(string SchemaName, string BareName, int Depth, uint Oid, StrOrNum[] Path);

}
