namespace Sa.Partitional.PostgreSql;

/// <summary>
/// One statement batch of a migration, or the failure of one table's migration.
/// </summary>
/// <param name="TableName">The root table the batch (or the failure) belongs to.</param>
/// <param name="Sql">The statement batch to execute, or <c>null</c> for a failure.</param>
/// <param name="Error">
/// The exception that ended this table's migration, or <c>null</c> for a batch.
/// </param>
/// <remarks>
/// A failure is reported per table so the caller can log it and still let the remaining tables of the
/// run create their partitions. The migration as a whole still fails — that is the documented
/// behaviour of the background job — but one broken table no longer starves every other one.
/// </remarks>
/// <param name="Leaf">Qualified name of the intended leaf.</param>
internal readonly record struct MigrateBatch(string TableName, string? Sql, Exception? Error, string? Leaf = null);

internal interface ISqlBuilder
{
    ISqlTableBuilder? this[string tableName] { get; }

    IReadOnlyCollection<ISqlTableBuilder> Tables { get; }

    IAsyncEnumerable<MigrateBatch> MigrateSql(DateTimeOffset[] dates, Func<string, Task<StrOrNum[][]>> resolve, MigrationWindow window = default);
    string SelectPartsFromDateSql(string tableName);

    string SelectPartsToDateSql(string tableName);
}

internal readonly record struct MigrationWindow(bool Configured, string? Table = null);

internal static class TableResolution
{
    internal static ISqlTableBuilder ResolveTable(this ISqlBuilder sql, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('.', StringComparison.Ordinal)) return sql[name] ?? throw new KeyNotFoundException(name);
        ISqlTableBuilder? result = null;
        foreach (var table in sql.Tables)
        {
            if (table.Settings.DatabaseTableName != name.Trim('"')) continue;
            if (result != null) throw new InvalidOperationException($"Ambiguous table '{name}'. Specify schema.table.");
            result = table;
        }
        return result ?? throw new KeyNotFoundException(name);
    }
}
