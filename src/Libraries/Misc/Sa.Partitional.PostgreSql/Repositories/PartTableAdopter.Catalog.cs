using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Globalization;
using System.Text;

namespace Sa.Partitional.PostgreSql.Repositories;

internal sealed partial class PartTableAdopter
{
    private async Task<TableState> ReadStateAsync(
        string qualifiedTable,
        string qualifiedCache,
        PgTransaction? tx,
        CancellationToken cancellationToken)
    {
        const string sql = """
SELECT COALESCE((SELECT relkind::text FROM pg_class WHERE oid = to_regclass(@table)), ''),
       (to_regclass(@cache) IS NOT NULL);
""";

        List<TableState> rows = await Query(tx, sql,
            static reader => new TableState(reader.GetString(0), reader.GetBoolean(1)),
            [
                new NpgsqlParameter<string>("table", qualifiedTable),
                new NpgsqlParameter<string>("cache", qualifiedCache),
            ],
            cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 ? rows[0] : default;
    }

    /// <summary>
    /// Verifies that an already partitioned root still exposes every declared column and that the
    /// range column matches the configured range key type.
    /// </summary>
    private async Task VerifyColumnsAsync(
        ITableSettings settings,
        string qualifiedTable,
        PgTransaction? tx,
        CancellationToken cancellationToken)
    {
        SourceColumns columns = await ReadColumnsAsync(tx, qualifiedTable, cancellationToken).ConfigureAwait(false);

        foreach (string field in settings.Fields)
        {
            string name = SqlFieldName.Extract(field).ToString();
            if (name.Length == 0) continue;

            if (!columns.Types.TryGetValue(name, out string? type))
            {
                throw new InvalidOperationException(
                    $"Table '{settings.FullName}' is adopted, but its column '{name}' does not exist.");
            }

            if (string.Equals(name, settings.PartByRangeFieldName, StringComparison.Ordinal)
                && !IsRangeTypeCompatible(settings.RangeKeyType, type))
            {
                throw new InvalidOperationException(
                    $"Table '{settings.FullName}' partitions by range on '{name}', but the column type is "
                    + $"'{type}', which does not match the configured range key '{settings.RangeKeyType}'.");
            }
        }
    }

    private async Task<(DateTimeOffset? Min, DateTimeOffset? Max)> ReadRangeBoundsAsync(
        PgTransaction tx,
        ITableSettings settings,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        string column = SqlTemplate.QuoteIdentifier(settings.PartByRangeFieldName);

        return settings.RangeKeyType == RangeKeyType.UnixSeconds
            ? await ReadUnixSecondsBoundsAsync(tx, column, qualifiedBackup, cancellationToken).ConfigureAwait(false)
            : await ReadTimestampBoundsAsync(tx, column, qualifiedBackup, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the min/max of a <see cref="RangeKeyType.UnixSeconds"/> range column.
    /// </summary>
    private async Task<(DateTimeOffset? Min, DateTimeOffset? Max)> ReadUnixSecondsBoundsAsync(
        PgTransaction tx,
        string column,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        List<(long?, long?)> rows = await Query(tx,
            $"SELECT min({column}), max({column}) FROM {qualifiedBackup};",
            static reader => (
                reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0),
                reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1)),
            [], cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 && rows[0].Item1 is long min && rows[0].Item2 is long max
            ? (DateTimeOffset.FromUnixTimeSeconds(min), DateTimeOffset.FromUnixTimeSeconds(max))
            : (null, null);
    }

    /// <summary>
    /// Reads the min/max of a <see cref="RangeKeyType.Timestamp"/> or
    /// <see cref="RangeKeyType.TimestampTz"/> range column.
    /// </summary>
    private async Task<(DateTimeOffset? Min, DateTimeOffset? Max)> ReadTimestampBoundsAsync(
        PgTransaction tx,
        string column,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        List<(DateTime?, DateTime?)> rows = await Query(tx,
            $"SELECT min({column}), max({column}) FROM {qualifiedBackup};",
            static reader => (
                reader.IsDBNull(0) ? (DateTime?)null : reader.GetDateTime(0),
                reader.IsDBNull(1) ? (DateTime?)null : reader.GetDateTime(1)),
            [], cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 && rows[0].Item1 is DateTime minTs && rows[0].Item2 is DateTime maxTs
            ? (ToUtc(minTs), ToUtc(maxTs))
            : (null, null);
    }

    /// <summary>
    /// Interprets the value of a timestamp/date column as UTC. A <c>timestamp without time zone</c>
    /// has no zone of its own, so the library treats it as UTC; a <c>timestamptz</c> already arrives
    /// in UTC from Npgsql, and a local-kind value (if a provider returns one) is converted.
    /// </summary>
    private static DateTimeOffset ToUtc(DateTime value)
    {
        DateTime utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        return new DateTimeOffset(utc);
    }

    /// <summary>
    /// Reads the distinct list-partition key combinations present in the data.
    /// </summary>
    private async Task<List<StrOrNum[]>> ReadListValues(
        PgTransaction tx,
        ITableSettings settings,
        string qualifiedBackup,
        CancellationToken cancellationToken)
    {
        string columns = string.Join(", ", settings.PartByListFieldNames.Select(SqlTemplate.QuoteIdentifier));

        List<StrOrNum[]> rows = await Query(tx,
            $"SELECT DISTINCT {columns} FROM {qualifiedBackup};",
            reader =>
            {
                StrOrNum[] values = new StrOrNum[settings.PartByListFieldNames.Count];

                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = ToPartValue(reader.GetValue(i), settings.FullName, settings.PartByListFieldNames[i]);
                }

                return values;
            },
            [], cancellationToken).ConfigureAwait(false);

        return rows
            .GroupBy(row => row, StrOrNumArrayComparer.Instance)
            .Select(group => group.First())
            .ToList();
    }

    private static StrOrNum ToPartValue(object value, string tableName, string columnName)
    {
        return value switch
        {
            string text => text,
            short small => small,
            int integer => integer,
            long big => big,
            decimal number when number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue
                => (long)number,
            _ => throw new InvalidOperationException(
                $"Table '{tableName}' has a list partition column '{columnName}' of an unsupported type "
                + $"({value.GetType().Name}). Supported are text, varchar, char(n), smallint, integer, "
                + "bigint and integral numeric."),
        };
    }

    /// <summary>
    /// Reads the column names (in table order) and their formatted types, plus whether the table has
    /// a <c>GENERATED ALWAYS AS IDENTITY</c> column.
    /// </summary>
    private async Task<SourceColumns> ReadColumnsAsync(
        PgTransaction? tx,
        string qualifiedTable,
        CancellationToken cancellationToken)
    {
        const string sql = """
SELECT a.attname,
       format_type(a.atttypid, a.atttypmod),
       a.attidentity::text
FROM pg_attribute a
WHERE a.attrelid = to_regclass(@table)
  AND a.attnum > 0
  AND NOT a.attisdropped
ORDER BY a.attnum;
""";

        List<(string Name, string Type, string Identity)> rows = await Query(tx, sql,
            static reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)),
            [new NpgsqlParameter<string>("table", qualifiedTable)],
            cancellationToken).ConfigureAwait(false);

        return new SourceColumns(
            [.. rows.Select(row => row.Name)],
            rows.ToDictionary(row => row.Name, row => row.Type, StringComparer.Ordinal),
            rows.Any(row => row.Identity == "a"));
    }

    /// <summary>
    /// Rejects a conversion that would leave incoming foreign keys or dependent views attached to
    /// the renamed backup table.
    /// </summary>
    private async Task EnsureNoDependentsAsync(
        PgTransaction tx,
        ITableSettings settings,
        string qualifiedTable,
        CancellationToken cancellationToken)
    {
        const string foreignKeysSql = """
SELECT conrelid::regclass::text || ' (' || conname || ')'
FROM pg_constraint
WHERE confrelid = to_regclass(@table)
  AND contype = 'f';
""";

        List<string> foreignKeys = await Query(tx, foreignKeysSql,
            static reader => reader.GetString(0),
            [new NpgsqlParameter<string>("table", qualifiedTable)],
            cancellationToken).ConfigureAwait(false);

        const string viewsSql = """
SELECT DISTINCT v.oid::regclass::text
FROM pg_depend d
JOIN pg_rewrite rw ON rw.oid = d.objid
JOIN pg_class v ON v.oid = rw.ev_class
WHERE d.refobjid = to_regclass(@table)
  AND d.classid = 'pg_rewrite'::regclass
  AND v.relkind IN ('v', 'm');
""";

        List<string> views = await Query(tx, viewsSql,
            static reader => reader.GetString(0),
            [new NpgsqlParameter<string>("table", qualifiedTable)],
            cancellationToken).ConfigureAwait(false);

        if (foreignKeys.Count == 0 && views.Count == 0) return;

        throw new InvalidOperationException(
            $"Table '{settings.FullName}' cannot be adopted because other objects depend on it. "
            + $"Incoming foreign keys: {Join([.. foreignKeys])}. Dependent views: {Join([.. views])}. "
            + "They would keep pointing at the backup table after the rename; drop or recreate them "
            + "around the conversion.");
    }

    private static async Task<string> BackupNameAsync(
        PgTransaction tx,
        ITableSettings settings,
        CancellationToken cancellationToken)
    {
        string baseName = $"{settings.DatabaseTableName}{settings.SqlPartSeparator}backup$";
        string candidate = SqlTemplate.TrimIdentifier(baseName);

        for (int i = 1; ; i++)
        {
            string qualified = SqlTemplate.QualifiedName(settings.DatabaseSchemaName, candidate);

            bool exists = await ScalarBoolAsync(tx, "SELECT to_regclass(@name) IS NOT NULL;",
                [new NpgsqlParameter<string>("name", qualified)], cancellationToken).ConfigureAwait(false);

            if (!exists) return candidate;

            string suffix = $"_{i.ToString(CultureInfo.InvariantCulture)}";
            candidate = SqlTemplate.TrimIdentifier(
                baseName, SqlTemplate.MaxIdentifierBytes - Encoding.UTF8.GetByteCount(suffix)) + suffix;
        }
    }

    private static string CacheTableName(ITableSettings settings)
        => SqlTemplate.QualifiedName(
            settings.DatabaseSchemaName,
            $"{settings.DatabaseTableName}{settings.SqlPartSeparator}{settings.PartTablePostfix}");

    /// <summary>
    /// Reports whether a PostgreSQL column type can serve as the configured range key.
    /// </summary>
    private static bool IsRangeTypeCompatible(RangeKeyType keyType, string type)
    {
        string normalized = type.ToLowerInvariant();

        return keyType switch
        {
            RangeKeyType.UnixSeconds => normalized is "bigint" or "int8",

            RangeKeyType.TimestampTz =>
                normalized == "timestamptz"
                || (normalized.StartsWith("timestamp", StringComparison.Ordinal)
                    && normalized.Contains("with time zone", StringComparison.Ordinal)),

            RangeKeyType.Timestamp =>
                normalized.StartsWith("timestamp", StringComparison.Ordinal)
                && !normalized.Contains("with time zone", StringComparison.Ordinal),

            RangeKeyType.Date => normalized == "date",

            _ => false,
        };
    }

    private static string Join(string[] values) => values.Length == 0 ? "<none>" : string.Join(", ", values);

    private static async Task<int> ExecuteAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = tx.Connection.CreateCommand();
        command.Transaction = tx.Transaction;
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<T>> Query<T>(
        PgTransaction? tx,
        string sql,
        Func<NpgsqlDataReader, T> read,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        if (tx is null)
        {
            return await dataSource.ExecuteReaderListAsync(sql, read, parameters, cancellationToken).ConfigureAwait(false);
        }

        await using NpgsqlCommand command = tx.Connection.CreateCommand();
        command.Transaction = tx.Transaction;
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        List<T> rows = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private static async Task<long> ScalarLongAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<long?> ScalarLongNullableAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : (string)value;
    }

    private static async Task<bool> ScalarBoolAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        object? value = await ScalarAsync(tx, sql, parameters, cancellationToken).ConfigureAwait(false);
        return value is not null and not DBNull && (bool)value;
    }

    private static async Task<object?> ScalarAsync(
        PgTransaction tx,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = tx.Connection.CreateCommand();
        command.Transaction = tx.Transaction;
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct TableState(string? RelKind, bool CacheExists)
    {
        public bool Exists => !string.IsNullOrEmpty(RelKind);

        public bool IsPartitioned => RelKind == "p";

        public bool IsPlainTable => RelKind == "r";
    }

    private sealed record SourceColumns(
        string[] Names,
        Dictionary<string, string> Types,
        bool HasAlwaysIdentity);

}
