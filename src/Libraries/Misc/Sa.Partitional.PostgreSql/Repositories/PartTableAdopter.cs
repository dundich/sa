using Microsoft.Extensions.Logging;
using Sa.Data.PostgreSql;
using Sa.Partitional.PostgreSql.SqlBuilder;
using System.Collections.Concurrent;

namespace Sa.Partitional.PostgreSql.Repositories;

/// <summary>
/// Converts an existing plain table into a partitioned one the first time the library meets it.
/// </summary>
internal interface IPartTableAdopter
{
    /// <summary>
    /// Ensures that <paramref name="tableName"/> is a partitioned table managed by this library.
    /// Also upgrades pre-registry RANGE trees before their first use.
    /// </summary>
    Task EnsureAdoptedAsync(string tableName, CancellationToken cancellationToken);
}

/// <summary>
/// Adopts existing plain tables: renames the original table to a backup, creates the partitioned
/// root declared by its settings, creates the partitions needed by the existing rows and copies them
/// across — all inside one transaction, so a failed run leaves the original table untouched.
/// </summary>
/// <remarks>
/// <para>
/// Only tables without partitions are supported. The state is resolved in three steps: a missing
/// table is an error, a partitioned table is accepted only when the library's cache table is present
/// (that is what marks it as already adopted — otherwise it is somebody else's partitioned table),
/// and a plain table is converted.
/// </para>
/// <para>
/// The conversion runs under a transaction-scoped advisory lock, so two hosts starting at the same
/// time cannot convert the same table twice; the losers wait and then observe the partitioned root.
/// </para>
/// </remarks>
internal sealed partial class PartTableAdopter(
    IPgDataSource dataSource,
    ISqlBuilder sqlBuilder,
    ILogger<PartTableAdopter> logger) : IPartTableAdopter
{
    /// <summary>Upper bound on partitions created for a single adopted table.</summary>
    /// <remarks>
    /// A range column holding very old values (or a mistake such as Unix milliseconds) would
    /// otherwise ask for hundreds of thousands of tables and turn a startup migration into an
    /// accidental denial of service. The limit is deliberately generous for real tables and fail-fast
    /// for a wrong key.
    /// </remarks>
    private const int MaxPartitionsPerConversion = 1000;

    /// <summary>Tables already converted by this process, keyed by full name.</summary>
    private readonly ConcurrentDictionary<string, bool> _adopted = new(StringComparer.Ordinal);

    /// <summary>One gate per table so concurrent callers share a single conversion.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async Task EnsureAdoptedAsync(string tableName, CancellationToken cancellationToken)
    {
        ISqlTableBuilder? builder = sqlBuilder[tableName];

        if (builder is null || (builder.PartBy == null && builder.Settings.RootMode != TableRootMode.Adopt)) return;

        string key = builder.FullName;
        if (_adopted.ContainsKey(key)) return;

        SemaphoreSlim gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_adopted.ContainsKey(key)) return;

            if (builder.PartBy != null)
                await UpgradeLegacyAsync(builder, cancellationToken).ConfigureAwait(false);
            if (builder.Settings.RootMode == TableRootMode.Adopt)
            {
                await AdoptAsync(builder, cancellationToken).ConfigureAwait(false);
            }
            _adopted[key] = true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task AdoptAsync(ISqlTableBuilder builder, CancellationToken cancellationToken)
    {
        ITableSettings settings = builder.Settings;
        string qualifiedTable = SqlTemplate.QualifiedName(settings.DatabaseSchemaName, settings.DatabaseTableName);

        TableState state = await ReadStateAsync(qualifiedTable, null, cancellationToken).ConfigureAwait(false);

        if (!state.Exists)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' is declared with AdoptTable, but it does not exist. "
                + "AdoptTable takes over an existing plain table; use AddTable when the library should "
                + "create it.");
        }

        if (state.IsPartitioned)
        {
            if (!state.CacheExists)
            {
                throw new InvalidOperationException(
                    $"Table '{settings.FullName}' is already partitioned, but it was not created by this "
                    + "library: its ownership marker is missing. AdoptTable supports only tables without "
                    + "partitions; partition ownership cannot be shared.");
            }

            await VerifyColumnsAsync(settings, qualifiedTable, null, cancellationToken).ConfigureAwait(false);
            LogAlreadyAdopted(settings.FullName);
            return;
        }

        if (!state.IsPlainTable)
        {
            throw new InvalidOperationException(
                $"Table '{settings.FullName}' exists but is not an ordinary table (relkind = '{state.RelKind}'). "
                + "AdoptTable supports ordinary, non-partitioned tables only.");
        }

        await ConvertToPartitionedAsync(builder, qualifiedTable, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 701,
        Level = LogLevel.Information,
        Message = "Table {TableName} is already adopted; skipping conversion.")]
    partial void LogAlreadyAdopted(string tableName);

    [LoggerMessage(
        EventId = 702,
        Level = LogLevel.Information,
        Message = "Converting table {TableName} into a partitioned table; the original is kept as {BackupTable}.")]
    partial void LogConverting(string tableName, string backupTable);

    [LoggerMessage(
        EventId = 703,
        Level = LogLevel.Information,
        Message = "Table {TableName} converted: {Partitions} partition(s) created, rows copied, backup {BackupTable} kept.")]
    partial void LogConverted(string tableName, int partitions, string backupTable);

    [LoggerMessage(
        EventId = 705,
        Level = LogLevel.Information,
        Message = "Table {TableName} converted: {Partitions} partition(s) created, rows copied, original table dropped.")]
    partial void LogConvertedWithoutBackup(string tableName, int partitions);

    [LoggerMessage(
        EventId = 704,
        Level = LogLevel.Information,
        Message = "Table {TableName}: {Rows} row(s) copied into the partitioned root.")]
    partial void LogCopiedRows(string tableName, long rows);
}
