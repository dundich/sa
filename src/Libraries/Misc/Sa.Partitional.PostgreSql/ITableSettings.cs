namespace Sa.Partitional.PostgreSql;

/// <summary>
/// Immutable configuration of a single partitioned PostgreSQL table.
/// Produced by <see cref="ITableBuilder.Build"/> and consumed by migration, repository, and cleanup services.
/// </summary>
public interface ITableSettings
{
    /// <summary>Partition keys in physical order.</summary>
    PartitionLayout Layout { get; }

    /// <summary>Override for the module policy, or null to inherit.</summary>
    PartitionRetention? Retention { get; }

    /// <summary>
    /// Gets the fully qualified table name including schema (e.g. <c>"public.events"</c>).
    /// </summary>
    string FullName { get; }

    /// <summary>
    /// Gets the PostgreSQL schema name (e.g. <c>"public"</c> or <c>"outbox"</c>).
    /// </summary>
    string DatabaseSchemaName { get; }

    /// <summary>
    /// Gets how the root table comes into existence: created by the library
    /// (<see cref="TableRootMode.Create"/>) or adopted from an existing plain table
    /// (<see cref="TableRootMode.Adopt"/>).
    /// </summary>
    TableRootMode RootMode { get; }

    /// <summary>
    /// Gets what happens to the original table after an adopted table is converted: it is kept as a
    /// backup (<see cref="ConversionBackupMode.Keep"/>, the default) or dropped inside the
    /// conversion transaction once the copied rows have been verified
    /// (<see cref="ConversionBackupMode.Drop"/>).
    /// </summary>
    /// <remarks>Ignored in <see cref="TableRootMode.Create"/>: there is no original table then.</remarks>
    ConversionBackupMode ConversionBackup { get; }

    /// <summary>
    /// Gets the raw table name without schema prefix (e.g. <c>"events"</c>).
    /// </summary>
    string DatabaseTableName { get; }

    /// <summary>
    /// Gets the column name used as the primary-key / row identifier.
    /// </summary>
    string IdFieldName { get; }

    /// <summary>
    /// Gets all column definitions declared for this table (primary key + custom fields).
    /// Read-only: the settings are an immutable snapshot, and the DDL is generated from exactly
    /// these strings.
    /// </summary>
    IReadOnlyList<string> Fields { get; }

    /// <summary>
    /// Gets the callback that supplies a replacement name when a generated partition name would
    /// exceed PostgreSQL's 63-byte identifier limit, or <c>null</c> when overflow is an error.
    /// </summary>
    Func<PartitionNameContext, string>? LongPartitionName { get; }

    /// <summary>
    /// Gets the migration support that supplies list-partition values at runtime.
    /// The built-in <see cref="ITableBuilder.Build"/> result never returns <c>null</c>: a table with
    /// no declared values simply answers an empty series, and a list-partitioned table with no values
    /// is then skipped by the migration (it has no leaf to create). A hand-written
    /// <see cref="ITableSettings"/> may still answer <c>null</c> despite the annotation; the migration
    /// and the cleanup both treat that as "no values for this table" instead of failing.
    /// </summary>
    IPartTableMigrationSupport Migration { get; }

    /// <summary>
    /// Gets the separator placed between the table name and each partition key value in a generated
    /// partition name (default: <c>__</c>). For example, root table <c>"events"</c> with the value
    /// <c>"RU"</c> becomes <c>"events__RU"</c>.
    /// </summary>
    string SqlPartSeparator { get; }

    /// <summary>
    /// Gets an optional callback that produces extra SQL to append after the root <c>CREATE TABLE</c> statement.
    /// </summary>
    Func<string>? PostRootSql { get; }

    /// <summary>
    /// Gets an optional callback that produces the <b>name</b> of the generated primary-key constraint.
    /// The <c>PRIMARY KEY</c> clause itself is composed by the library from the id column, the
    /// list-partition columns, and the range column; <c>null</c> means <c>pk_{table}</c>.
    /// </summary>
    Func<string>? ConstraintPkSql { get; }

    /// <summary>
    /// Gets the <c>fillfactor</c> storage parameter of the generated range partitions.
    /// Applied to the date-range children only; the root table and the intermediate list partitions
    /// are emitted without it. When <c>null</c> the clause is omitted and PostgreSQL uses its default (100).
    /// </summary>
    int? FillFactor { get; }


    /// <summary>
    /// Gets a value indicating whether optional <c>DEFAULT</c> partitions are created at every
    /// partitioning level. Each is named <c>{parent}{SqlPartSeparator}def$</c> and is emitted with
    /// <c>PARTITION OF {parent} DEFAULT</c>, so it captures rows whose list value (or, at the deepest
    /// level, whose date) does not match any of the explicitly created partitions.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    bool DefaultPartition { get; }
}
