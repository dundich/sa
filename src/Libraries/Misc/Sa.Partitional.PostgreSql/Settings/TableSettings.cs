using System.Diagnostics;

namespace Sa.Partitional.PostgreSql.Settings;

[DebuggerDisplay("settings root = {DatabaseTableName}")]
internal sealed record TableSettings(
    string DatabaseSchemaName,
    string DatabaseTableName,
    string FullName,

    string IdFieldName,
    IReadOnlyList<string> Fields,

    PartitionLayout Layout,
    PartitionRetention? Retention,
    IPartTableMigrationSupport Migration,

    Func<PartitionNameContext, string>? LongPartitionName,

    TableRootMode RootMode,
    ConversionBackupMode ConversionBackup,
    string SqlPartSeparator,

    Func<string>? PostRootSql,
    Func<string>? ConstraintPkSql,
    int? FillFactor,

    bool DefaultPartition
)
: ITableSettings;
