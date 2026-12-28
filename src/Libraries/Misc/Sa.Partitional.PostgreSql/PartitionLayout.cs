namespace Sa.Partitional.PostgreSql;

/// <summary>Ordered LIST levels, optional RANGE and optional terminal HASH.</summary>
public sealed record PartitionLayout(IReadOnlyList<string> ListColumns, RangePartitionOptions? Range)
{
    /// <summary>Ordered HASH key columns, empty when HASH is absent.</summary>
    public IReadOnlyList<string> HashColumns { get; internal init; } = [];

    /// <summary>Number of HASH leaves per parent, zero when HASH is absent.</summary>
    public int HashModulus { get; internal init; }

    internal int HashLevel => ListColumns.Count + (Range == null ? 0 : 1);
    internal bool RootHash => HashModulus > 0 && HashLevel == 0;
    internal bool NestedHash => HashModulus > 0 && HashLevel > 0;

    internal RangePartitionOptions RequireRange() => Range ?? throw new InvalidOperationException("This operation requires RANGE.");
}

/// <summary>Time column, UTC period and SQL boundary representation.</summary>
public sealed record RangePartitionOptions(string Column, PgPartBy Period, RangeKeyType KeyType)
{
    /// <summary>Future periods beyond the current one. Null inherits the module window.</summary>
    public int? PreCreate { get; init; }

    internal Func<ReadOnlyMemory<StrOrNum>, bool>? ActiveBranch { get; init; }
    internal (decimal Vacuum, decimal Analyze)? VacuumOptions { get; init; }

    /// <summary>Optional check in the same transaction as the destructive DDL.</summary>
    public IPartitionCleanupGuard? Guard { get; init; }
}

/// <summary>Per-table retention. A null schema means drop.</summary>
public sealed record PartitionRetention(TimeSpan After, string? ArchiveSchema);

/// <summary>Extends a LIST branch with another level or a final RANGE.</summary>
public interface IListPartitionBuilder : ITableBuilder
{
    /// <summary>Add another LIST level.</summary>
    IListPartitionBuilder ThenByList(string column);

    /// <summary>Finish the branch with a time dimension.</summary>
    IRangePartitionBuilder ThenByRange(string column, PgPartBy period);
}

/// <summary>Options available after specifying a time partition.</summary>
public interface IRangePartitionBuilder : ITableBuilder
{
    /// <summary>Prepare future periods only for active LIST paths. Inactive branches still get the current period.</summary>
    IRangePartitionBuilder ForActiveBranches(Func<ReadOnlyMemory<StrOrNum>, bool> isActive);

    /// <summary>Override autovacuum thresholds on new leaves.</summary>
    IRangePartitionBuilder WithAutovacuum(decimal vacuumScaleFactor, decimal analyzeScaleFactor);

    /// <summary>Require a transaction-bound check before drop or archive.</summary>
    IRangePartitionBuilder GuardWith(IPartitionCleanupGuard guard);

    /// <summary>Create the current period plus the requested number of future periods.</summary>
    IRangePartitionBuilder PreCreate(int futurePeriods);

    /// <summary>Override detection for a domain or SQL alias.</summary>
    IRangePartitionBuilder WithRangeKey(RangeKeyType rangeKeyType);

    /// <summary>Override module retention for this table.</summary>
    IRangePartitionBuilder DropAfter(TimeSpan age);

    /// <summary>Override module retention and specify the target schema next.</summary>
    IArchivePartitionBuilder ArchiveAfter(TimeSpan age);
}

/// <summary>Required destination for a table archive policy.</summary>
public interface IArchivePartitionBuilder
{
    /// <summary>Move expired partitions to this separate schema.</summary>
    IRangePartitionBuilder ToSchema(string schema);
}

/// <summary>Explicit shortcuts for the supported UTC periods.</summary>
public static class PartitionPeriodExtensions
{
    /// <summary>Partition by UTC day.</summary>
    public static IRangePartitionBuilder PartitionByDay(this ITableBuilder table, string column)
        => table.PartitionByRange(column, PgPartBy.Day);

    /// <summary>Partition by UTC month.</summary>
    public static IRangePartitionBuilder PartitionByMonth(this ITableBuilder table, string column)
        => table.PartitionByRange(column, PgPartBy.Month);

    /// <summary>Partition by UTC year.</summary>
    public static IRangePartitionBuilder PartitionByYear(this ITableBuilder table, string column)
        => table.PartitionByRange(column, PgPartBy.Year);
}
