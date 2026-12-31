using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>Per-table partitioning for one PostgreSQL provider.</summary>
public sealed class PgOutboxPartitions
{
    /// <summary>Published messages. Optionally check delivery completeness.</summary>
    public PgOutboxPartition Message { get; } = new();
    /// <summary>Consumer tasks. Optionally retain active tasks.</summary>
    public PgOutboxPartition TaskQueue { get; } = new();
    /// <summary>Delivery history.</summary>
    public PgOutboxPartition Delivery { get; } = new();
    /// <summary>Errors.</summary>
    public PgOutboxPartition Error { get; } = new();

    /// <summary>Loss summaries partitioned by detection time.</summary>
    public PgOutboxPartition Lost { get; } = new();
    /// <summary>Override the loss table name. Defaults to the queue name followed by _lost.</summary>
    public string? LostTableName { get; set; }
    internal bool UseLost => Message.Losses || TaskQueue.Losses || Lost.Policy != null || Lost.Future != null;
    internal string LostName(PgOutboxTableSettings settings) => LostTableName ?? settings.TaskQueue.TableName + "_lost";

    internal bool ProtectMessages => Message.CheckDeliveries && Message.Policy != null;
    internal bool ProtectTasks => TaskQueue.CheckTasks && TaskQueue.Policy != null;

    internal void Validate()
    {
        foreach (var table in new[] { Message, TaskQueue, Delivery, Error, Lost }) table.Validate();
        if (Delivery.Losses || Error.Losses || Lost.Losses || Lost.CheckTasks || Lost.CheckDeliveries)
            throw new InvalidOperationException("Only Message and TaskQueue can track losses or require completion.");
        if (ProtectMessages && Message.Policy is { } messages && TaskQueue.Policy is { } tasks && tasks.After < messages.After)
            throw new InvalidOperationException("RequireCompletedDeliveries requires TaskQueue retention at least as long as Message retention.");
        if (LostTableName != null) PgOutboxPartitionNames.ValidateRoot(LostTableName, 0, Lost.Period);
        if (TaskQueue.CheckDeliveries || Message.CheckTasks || Delivery.CheckTasks || Delivery.CheckDeliveries || Error.CheckTasks || Error.CheckDeliveries)
            throw new InvalidOperationException("RequireCompletedDeliveries applies to Message and RequireCompletedTasks to TaskQueue.");
    }
}

/// <summary>Time layout and optional retention. Every table starts with daily partitions and unlimited storage.</summary>
public sealed class PgOutboxPartition
{
    internal PgPartBy Period { get; private set; } = PgPartBy.Day;
    internal int? Future { get; private set; }
    internal PartitionRetention? Policy { get; private set; }
    private bool _requiresSchema;
    internal Func<ReadOnlyMemory<StrOrNum>, bool>? Activity { get; private set; }
    internal (decimal Vacuum, decimal Analyze)? Vacuum { get; private set; }
    internal int? FillFactor { get; private set; }
    internal int ResolveFillFactor(int fallback) => FillFactor ?? fallback;

    /// <summary>Use the current period only for inactive LIST branches.</summary>
    public PgOutboxPartition ForActiveBranches(Func<ReadOnlyMemory<StrOrNum>, bool> isActive)
    {
        Activity = isActive ?? throw new ArgumentNullException(nameof(isActive));
        return this;
    }

    /// <summary>Override the fill factor of new leaves.</summary>
    public PgOutboxPartition WithFillFactor(int value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, 10);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);
        FillFactor = value;
        return this;
    }

    /// <summary>Override vacuum and analysis scale factors on new leaves.</summary>
    public PgOutboxPartition WithAutovacuum(decimal vacuumScaleFactor, decimal analyzeScaleFactor)
    {
        Vacuum = (vacuumScaleFactor, analyzeScaleFactor);
        return this;
    }

    /// <summary>Use UTC days.</summary>
    public PgOutboxPartition ByDay() => By(PgPartBy.Day);
    /// <summary>Use UTC months.</summary>
    public PgOutboxPartition ByMonth() => By(PgPartBy.Month);
    /// <summary>Use UTC years.</summary>
    public PgOutboxPartition ByYear() => By(PgPartBy.Year);

    private PgOutboxPartition By(PgPartBy period)
    {
        Period = period;
        return this;
    }

    /// <summary>Prepare this period and the next n periods.</summary>
    public PgOutboxPartition PreCreate(int futurePeriods)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(futurePeriods);
        Future = futurePeriods;
        return this;
    }

    /// <summary>Drop closed partitions after this age.</summary>
    public PgOutboxPartition DropAfter(TimeSpan age) => Retain(age, false);
    /// <summary>Move closed partitions after this age. Follow with ToSchema.</summary>
    public PgOutboxPartition ArchiveAfter(TimeSpan age) => Retain(age, true);

    private PgOutboxPartition Retain(TimeSpan age, bool archive)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
        if (Policy != null) throw new InvalidOperationException("Set one retention policy per table.");
        Policy = new(age, null);
        _requiresSchema = archive;
        return this;
    }

    /// <summary>Complete the archive policy.</summary>
    public PgOutboxPartition ToSchema(string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        if (!_requiresSchema || Policy is null) throw new InvalidOperationException("Call ArchiveAfter first.");
        Policy = Policy with { ArchiveSchema = schema };
        _requiresSchema = false;
        return this;
    }

    internal void Validate()
    {
        if (_requiresSchema) throw new InvalidOperationException("ArchiveAfter requires ToSchema.");
    }

    internal bool Losses { get; set; }

    /// <summary>Record aggregate losses when this Message or TaskQueue leaf leaves active storage.</summary>
    public PgOutboxPartition TrackLosses(bool enabled = true)
    {
        Losses = enabled;
        return this;
    }

    internal bool CheckTasks { get; set; }
    internal bool CheckDeliveries { get; set; }

    /// <summary>Retain message partitions until all deliveries are proven.</summary>
    public PgOutboxPartition RequireCompletedDeliveries()
    {
        CheckDeliveries = true;
        return this;
    }
    /// <summary>Keep partitions containing unfinished tasks.</summary>
    public PgOutboxPartition RequireCompletedTasks()
    {
        CheckTasks = true;
        return this;
    }
}
