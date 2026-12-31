namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>Storage sampling across replicas. Event instruments are local in all modes.</summary>
public enum MetricsCollectionMode
{
    /// <summary>Every instance samples independently.</summary>
    PerInstance,
    /// <summary>Hold a dedicated PostgreSQL advisory lock while subscribed.</summary>
    SingleInstance,
    /// <summary>No background database reads.</summary>
    Disabled
}

/// <summary>Starting configuration for a provider.</summary>
public enum MetricsProfile
{
    /// <summary>Local events only.</summary>
    Minimal,
    /// <summary>Aggregate diagnostics without exact message counts.</summary>
    Production,
    /// <summary>Detailed per-tenant statistics.</summary>
    Diagnostics
}

/// <summary>Dimensions emitted on outbox instruments.</summary>
public sealed class MetricTags
{
    /// <summary>Include the logical provider.</summary>
    public bool Provider { get; set; } = true;
    /// <summary>Include the delivery group.</summary>
    public bool ConsumerGroup { get; set; } = true;
    /// <summary>Include the logical part.</summary>
    public bool Part { get; set; } = true;
    /// <summary>Include delivery outcome.</summary>
    public bool Outcome { get; set; } = true;
    /// <summary>Include the operation.</summary>
    public bool Operation { get; set; } = true;
    /// <summary>Explicit opt-in to a tenant dimension.</summary>
    public bool TenantId { get; set; }
}

/// <summary>Local measurement switch.</summary>
public class MetricGroup
{
    /// <summary>Enable instruments in this group.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Settings for an asynchronous database sample.</summary>
public class SampledMetrics : MetricGroup
{
    /// <summary>Minimum interval between samples.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Null inherits Tags.TenantId.</summary>
    public bool? IncludeTenantId { get; set; }
}

/// <summary>Optional statistics on loader offsets.</summary>
public sealed class CursorMetrics : SampledMetrics
{
    /// <summary>Count loadable messages.</summary>
    public bool IncludeMessageCount { get; set; }
    /// <summary>Break down active tasks by state.</summary>
    public bool IncludeTaskCount { get; set; }
    /// <summary>Measure ages of pending items.</summary>
    public bool IncludeLagAge { get; set; }
}

/// <summary>Per-provider measurement switches and sampling costs.</summary>
public sealed class PgOutboxMetrics
{
    /// <summary>Meter for PostgreSQL retirement checks.</summary>
    public const string RetentionMeterName = "Sa.Outbox.PostgreSql.Retention";

    /// <summary>Tag switches.</summary>
    public MetricTags Tags { get; } = new();
    /// <summary>Alias of Tags.TenantId.</summary>
    public bool IncludeTenantId { get => Tags.TenantId; set => Tags.TenantId = value; }
    /// <summary>PostgreSQL sampling coordination.</summary>
    public MetricsCollectionMode CollectionMode { get; set; }
    /// <summary>Publication and storage operations.</summary>
    public MetricGroup Publication { get; } = new();
    /// <summary>Delivery operations.</summary>
    public MetricGroup Delivery { get; } = new();
    /// <summary>PostgreSQL operations.</summary>
    public MetricGroup Database { get; } = new();
    /// <summary>Rentable backlog.</summary>
    public SampledMetrics Backlog { get; } = new() { RefreshInterval = TimeSpan.FromMinutes(1) };
    /// <summary>Loader and task diagnostics.</summary>
    public CursorMetrics Cursors { get; } = new();
    /// <summary>Partition inventory, off by default.</summary>
    public SampledMetrics Partitions { get; } = new() { Enabled = false, RefreshInterval = TimeSpan.FromMinutes(15) };

    internal void Apply(MetricsProfile profile)
    {
        if (!Enum.IsDefined(profile)) throw new ArgumentOutOfRangeException(nameof(profile));
        bool detailed = profile == MetricsProfile.Diagnostics;
        bool sample = profile != MetricsProfile.Minimal;
        Tags.TenantId = detailed;
        Backlog.Enabled = Cursors.Enabled = Partitions.Enabled = sample;
        Backlog.RefreshInterval = TimeSpan.FromSeconds(detailed ? 30 : 60);
        Cursors.RefreshInterval = TimeSpan.FromMinutes(sample ? 5 : 1);
        Partitions.RefreshInterval = TimeSpan.FromMinutes(detailed ? 5 : 15);
        Cursors.IncludeMessageCount = detailed;
        Cursors.IncludeTaskCount = Cursors.IncludeLagAge = sample;
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(CollectionMode)) throw new InvalidOperationException("Unknown metrics collection mode.");
        foreach (var group in new[] { Backlog, Cursors, Partitions })
            if (group.RefreshInterval <= TimeSpan.Zero) throw new InvalidOperationException("Metric refresh intervals must be positive.");
    }
}
