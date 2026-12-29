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

    private readonly record struct ListPartition(string SchemaName, string BareName, int Depth, uint Oid, StrOrNum[] Path);

}
